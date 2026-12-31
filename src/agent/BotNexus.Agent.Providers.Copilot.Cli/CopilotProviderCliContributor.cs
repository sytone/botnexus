using System.CommandLine;
using BotNexus.Agent.Providers.Core.Cli;

namespace BotNexus.Agent.Providers.Copilot.Cli;

/// <summary>
/// Contributes <c>botnexus provider copilot</c>: <c>login</c> (the device-code sign-in, run through
/// the host's setup launcher so the wizard's save ordering stays authoritative) plus the
/// <c>whoami</c>, <c>models</c>, <c>quota</c> and <c>test</c> diagnostics.
/// </summary>
public sealed class CopilotProviderCliContributor : IProviderCliContributor
{
    private const string DefaultPrompt = "Respond with the single word: ok.";

    private readonly CopilotProviderSetup _setup;
    private readonly CopilotDiagnostics _diagnostics;
    private readonly IProviderCliHome _home;
    private readonly IProviderConfigurationReader _configuration;

    /// <summary>
    /// Creates the contributor from the host's CLI ports; the diagnostics talk to GitHub over the
    /// production no-redirect transport.
    /// </summary>
    public CopilotProviderCliContributor(
        IOAuthCredentialStore store,
        IProviderConfigurationReader configuration,
        IProviderCliDisplay display,
        IProviderCliHome home)
        : this(
            new CopilotProviderSetup(store, configuration, display),
            new CopilotDiagnostics(display, store, configuration, CopilotCliTransport.Default),
            configuration,
            home)
    {
    }

    internal CopilotProviderCliContributor(
        CopilotProviderSetup setup,
        CopilotDiagnostics diagnostics,
        IProviderConfigurationReader configuration,
        IProviderCliHome home)
    {
        _setup = setup;
        _diagnostics = diagnostics;
        _configuration = configuration;
        _home = home;
    }

    /// <inheritdoc />
    public int Order => 10;

    /// <inheritdoc />
    public Command BuildCommand(ProviderCliContext context)
    {
        var copilot = new Command("copilot", "GitHub Copilot diagnostics and auth helpers.");

        copilot.AddCommand(BuildLogin(context));
        copilot.AddCommand(BuildDiagnostic(
            context,
            "whoami",
            "Show the authenticated Copilot user, plan, endpoint, and token expiry.",
            (home, instance, ct) => _diagnostics.ExecuteWhoamiAsync(home, instance, ct)));
        copilot.AddCommand(BuildDiagnostic(
            context,
            "models",
            "List the GitHub Copilot models the authenticated user is entitled to invoke.",
            (home, instance, ct) => _diagnostics.ExecuteModelsAsync(home, instance, ct)));
        copilot.AddCommand(BuildDiagnostic(
            context,
            "quota",
            "Show the current Copilot quota snapshots (chat, completions, premium interactions).",
            (home, instance, ct) => _diagnostics.ExecuteQuotaAsync(home, instance, ct)));
        copilot.AddCommand(BuildTest(context));

        return copilot;
    }

    private Command BuildLogin(ProviderCliContext context)
    {
        var instanceOption = CreateInstanceOption();
        var hostOption = new Option<string?>(
            "--host",
            "GitHub host to sign in to: github.com (default) or SUBDOMAIN.ghe.com for GitHub Enterprise Cloud with data residency. Omit on relogin to reuse the instance's saved host.");
        var cmd = new Command("login", "Authenticate a GitHub Copilot provider instance via device code flow.");
        cmd.AddOption(instanceOption);
        cmd.AddOption(hostOption);
        cmd.SetHandler(async invocation =>
        {
            var parse = invocation.ParseResult;
            var home = _home.Resolve(parse.GetValueForOption(context.TargetOption));
            var launch = new ProviderSetupLaunch(
                _setup.ForHost(parse.GetValueForOption(hostOption)),
                await ResolveInstanceAsync(home, parse.GetValueForOption(instanceOption)),
                CopilotProviderInstance.DefaultKey,
                home,
                parse.GetValueForOption(context.VerboseOption));
            invocation.ExitCode = await context.Setup.RunAsync(launch, CancellationToken.None);
        });
        return cmd;
    }

    private Command BuildDiagnostic(
        ProviderCliContext context,
        string name,
        string description,
        Func<string, string, CancellationToken, Task<int>> execute)
    {
        var instanceOption = CreateInstanceOption();
        var cmd = new Command(name, description);
        cmd.AddOption(instanceOption);
        cmd.SetHandler(async invocation =>
        {
            var parse = invocation.ParseResult;
            var home = _home.Resolve(parse.GetValueForOption(context.TargetOption));
            var instance = await ResolveInstanceAsync(home, parse.GetValueForOption(instanceOption));
            invocation.ExitCode = await execute(home, instance, CancellationToken.None);
        });
        return cmd;
    }

    private Command BuildTest(ProviderCliContext context)
    {
        var instanceOption = CreateInstanceOption();
        var modelOption = new Option<string?>("--model", "Copilot model id to round-trip. Defaults to the first invokable model returned by discovery.");
        var promptOption = new Option<string>("--prompt", () => DefaultPrompt, "Prompt to send.");
        var cmd = new Command("test", "Round-trip a single request through the carved-out Copilot provider to confirm end-to-end connectivity.");
        cmd.AddOption(instanceOption);
        cmd.AddOption(modelOption);
        cmd.AddOption(promptOption);
        cmd.SetHandler(async invocation =>
        {
            var parse = invocation.ParseResult;
            var home = _home.Resolve(parse.GetValueForOption(context.TargetOption));
            var instance = await ResolveInstanceAsync(home, parse.GetValueForOption(instanceOption));
            var modelId = parse.GetValueForOption(modelOption);
            var prompt = parse.GetValueForOption(promptOption) ?? DefaultPrompt;
            invocation.ExitCode = await _diagnostics.ExecuteTestAsync(home, instance, modelId, prompt, CancellationToken.None);
        });
        return cmd;
    }

    private static Option<string> CreateInstanceOption()
        => new("--instance", () => CopilotProviderInstance.DefaultKey, "Configured GitHub Copilot provider-instance name.");

    private Task<string> ResolveInstanceAsync(string home, string? instance)
        => CopilotProviderInstance.NormalizeAsync(_configuration, home, instance ?? CopilotProviderInstance.DefaultKey, CancellationToken.None);
}

/// <summary>
/// GitHub Copilot's catalogue and model discovery are wired when the gateway starts, so a newly
/// configured Copilot instance needs a restart before it serves models.
/// </summary>
public sealed class CopilotActivationNotice : IProviderActivationNotice
{
    /// <inheritdoc />
    public string ProviderType => CopilotProviderInstance.DefaultKey;

    /// <inheritdoc />
    public string RestartReason => "GitHub Copilot catalogue and discovery setup";
}
