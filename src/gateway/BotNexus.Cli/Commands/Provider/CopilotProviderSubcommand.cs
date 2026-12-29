using System.CommandLine;
using System.Diagnostics;
using System.Net.Http.Headers;
using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Copilot.Completions;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Copilot.Responses;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;
using Microsoft.Extensions.Logging.Abstractions;
using Spectre.Console;

namespace BotNexus.Cli.Commands.Provider;

/// <summary>
/// Builds the <c>botnexus provider copilot</c> subcommand group:
/// <c>login</c>, <c>whoami</c>, <c>models</c>, <c>quota</c>, <c>test</c>.
/// These commands give operators a fast diagnostic surface for the GitHub
/// Copilot integration without round-tripping through the gateway — useful for
/// debugging auth, listing entitled models, checking the current quota, and
/// confirming the carved-out providers can reach the upstream endpoints.
/// </summary>
internal static class CopilotProviderSubcommand
{
    /// <summary>
    /// Constructs the <c>copilot</c> command tree. <paramref name="setupAlias"/>
    /// is invoked by <c>copilot login</c> so the device-code flow stays
    /// authoritative in <see cref="ProviderCommand.ExecuteSetupAsync(string,string,bool,string?,CancellationToken)"/>
    /// — this subcommand contributes diagnostics, not new auth code paths.
    /// </summary>
    public static Command Build(Option<bool> verboseOption, Option<string?> targetOption, Func<string, string, bool, string, string?, CancellationToken, Task<int>> setupAlias)
    {
        var copilot = new Command("copilot", "GitHub Copilot diagnostics and auth helpers.");

        copilot.AddCommand(BuildLogin(verboseOption, targetOption, setupAlias));
        copilot.AddCommand(BuildWhoami(targetOption));
        copilot.AddCommand(BuildModels(targetOption));
        copilot.AddCommand(BuildQuota(targetOption));
        copilot.AddCommand(BuildTest(targetOption));

        return copilot;
    }

    private static Command BuildLogin(
        Option<bool> verboseOption,
        Option<string?> targetOption,
        Func<string, string, bool, string, string?, CancellationToken, Task<int>> setupAlias)
    {
        var instanceOption = CreateInstanceOption();
        var hostOption = new Option<string?>(
            "--host",
            "GitHub host to sign in to: github.com (default) or SUBDOMAIN.ghe.com for GitHub Enterprise Cloud with data residency. Omit on relogin to reuse the instance's saved host.");
        var cmd = new Command("login", "Authenticate a GitHub Copilot provider instance via device code flow.");
        cmd.AddOption(instanceOption);
        cmd.AddOption(hostOption);
        cmd.SetHandler(async context =>
        {
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var target = context.ParseResult.GetValueForOption(targetOption);
            var instance = ResolveInstance(context.ParseResult.GetValueForOption(instanceOption));
            var home = CliPaths.ResolveTarget(target);
            var configPath = Path.Combine(home, "config.json");
            var host = context.ParseResult.GetValueForOption(hostOption);
            context.ExitCode = await setupAlias(configPath, home, verbose, instance, host, CancellationToken.None);
        });
        return cmd;
    }

    private static Command BuildWhoami(Option<string?> targetOption)
    {
        var instanceOption = CreateInstanceOption();
        var cmd = new Command("whoami", "Show the authenticated Copilot user, plan, endpoint, and token expiry.");
        cmd.AddOption(instanceOption);
        cmd.SetHandler(async context =>
        {
            var target = context.ParseResult.GetValueForOption(targetOption);
            var instance = ResolveInstance(context.ParseResult.GetValueForOption(instanceOption));
            context.ExitCode = await ExecuteWhoamiAsync(CliPaths.ResolveTarget(target), instance, CopilotCliTransport.Default, CancellationToken.None);
        });
        return cmd;
    }

    private static Command BuildModels(Option<string?> targetOption)
    {
        var instanceOption = CreateInstanceOption();
        var cmd = new Command("models", "List the GitHub Copilot models the authenticated user is entitled to invoke.");
        cmd.AddOption(instanceOption);
        cmd.SetHandler(async context =>
        {
            var target = context.ParseResult.GetValueForOption(targetOption);
            var instance = ResolveInstance(context.ParseResult.GetValueForOption(instanceOption));
            context.ExitCode = await ExecuteModelsAsync(CliPaths.ResolveTarget(target), instance, CopilotCliTransport.Default, CancellationToken.None);
        });
        return cmd;
    }

    private static Command BuildQuota(Option<string?> targetOption)
    {
        var instanceOption = CreateInstanceOption();
        var cmd = new Command("quota", "Show the current Copilot quota snapshots (chat, completions, premium interactions).");
        cmd.AddOption(instanceOption);
        cmd.SetHandler(async context =>
        {
            var target = context.ParseResult.GetValueForOption(targetOption);
            var instance = ResolveInstance(context.ParseResult.GetValueForOption(instanceOption));
            context.ExitCode = await ExecuteQuotaAsync(CliPaths.ResolveTarget(target), instance, CopilotCliTransport.Default, CancellationToken.None);
        });
        return cmd;
    }

    private static Command BuildTest(Option<string?> targetOption)
    {
        var instanceOption = CreateInstanceOption();
        var modelOption = new Option<string?>("--model", "Copilot model id to round-trip. Defaults to the first invokable model returned by discovery.");
        var promptOption = new Option<string>("--prompt", () => "Respond with the single word: ok.", "Prompt to send.");
        var cmd = new Command("test", "Round-trip a single request through the carved-out Copilot provider to confirm end-to-end connectivity.");
        cmd.AddOption(instanceOption);
        cmd.AddOption(modelOption);
        cmd.AddOption(promptOption);
        cmd.SetHandler(async context =>
        {
            var target = context.ParseResult.GetValueForOption(targetOption);
            var instance = ResolveInstance(context.ParseResult.GetValueForOption(instanceOption));
            var modelId = context.ParseResult.GetValueForOption(modelOption);
            var prompt = context.ParseResult.GetValueForOption(promptOption) ?? "Respond with the single word: ok.";
            context.ExitCode = await ExecuteTestAsync(CliPaths.ResolveTarget(target), instance, modelId, prompt, CopilotCliTransport.Default, CancellationToken.None);
        });
        return cmd;
    }

    // #4789: a host mismatch or an untrusted stored endpoint is an operator-actionable binding
    // failure, not a crash. Both are raised before any token leaves the process, so reporting the
    // message (which names no token) and exiting 1 keeps every diagnostic command fail-closed.
    private static async Task<CopilotResolvedAuth?> LoadAuthAsync(string home, string instance, CopilotCliTransport transport, CancellationToken ct)
    {
        CopilotResolvedAuth? auth;
        try
        {
            auth = await CopilotAuthLoader.LoadAsync(home, instance, transport.Refresh, ct);
        }
        catch (InvalidOperationException ex)
        {
            AnsiConsole.MarkupLine($"[red]{CliText.SafeDisplay(ex.Message)}[/]");
            return null;
        }

        if (auth is null)
            AnsiConsole.MarkupLine("[red]Not logged in.[/] Run [green]botnexus provider copilot login[/].");
        return auth;
    }

    internal static async Task<int> ExecuteWhoamiAsync(string home, string instance, CopilotCliTransport transport, CancellationToken ct)
    {
        var auth = await LoadAuthAsync(home, instance, transport, ct);
        if (auth is null)
            return 1;

        using var http = transport.CreateHttpClient(TimeSpan.FromSeconds(30));
        var client = new CopilotDiscoveryClient(http);
        CopilotUserInfo info;
        try
        {
            info = await client.GetUserAsync(auth.GitHubToken, auth.Authority, ct);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Failed to fetch Copilot user info:[/] {CliText.SafeDisplay(ex.Message)}");
            return 2;
        }

        var table = new Table().Border(TableBorder.Rounded).AddColumn("Field").AddColumn("Value");
        table.AddRow("Provider instance", CliText.SafeDisplay(instance));
        table.AddRow("GitHub host", CliText.SafeDisplay(auth.Authority.Value));
        table.AddRow("Login", CliText.SafeDisplay(info.Login ?? "—"));
        table.AddRow("Plan", CliText.SafeDisplay(info.CopilotPlan ?? "—"));
        table.AddRow("SKU", CliText.SafeDisplay(info.AccessTypeSku ?? "—"));
        table.AddRow("Assigned", CliText.SafeDisplay(info.AssignedDate ?? "—"));
        table.AddRow("Chat enabled", info.ChatEnabled ? "[green]yes[/]" : "[red]no[/]");
        table.AddRow("CLI enabled", info.CliEnabled ? "[green]yes[/]" : "[red]no[/]");
        table.AddRow("Organizations", CliText.SafeDisplay(string.Join(", ", info.OrganizationLoginList ?? new List<string>())));
        table.AddRow("API endpoint", CliText.SafeDisplay(info.Endpoints?.Api ?? "—"));
        table.AddRow("Cached endpoint", CliText.SafeDisplay(auth.ApiEndpoint ?? "—"));

        var expiry = auth.ExpiresAtUnixMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(auth.ExpiresAtUnixMs).ToString("yyyy-MM-ddTHH:mm:ssK")
            : "—";
        table.AddRow("Session token expiry", CliText.SafeDisplay(expiry));

        AnsiConsole.Write(table);
        return 0;
    }

    internal static async Task<int> ExecuteModelsAsync(string home, string instance, CopilotCliTransport transport, CancellationToken ct)
    {
        var auth = await LoadAuthAsync(home, instance, transport, ct);
        if (auth is null)
            return 1;

        if (string.IsNullOrWhiteSpace(auth.ApiEndpoint))
        {
            AnsiConsole.MarkupLine("[red]No Copilot API endpoint cached.[/] Run [green]botnexus provider copilot whoami[/] first.");
            return 1;
        }

        using var http = transport.CreateHttpClient(TimeSpan.FromSeconds(30));
        var client = new CopilotDiscoveryClient(http);
        CopilotModelsResponse models;
        try
        {
            models = await client.GetModelsAsync(auth.ApiEndpoint, auth.CopilotSessionToken, auth.Authority, ct);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Failed to list Copilot models:[/] {CliText.SafeDisplay(ex.Message)}");
            return 2;
        }

        var entries = models.Data ?? new List<CopilotModelInfo>();
        var effectiveModels = CopilotModelDiscoveryProvider.ProjectModels(models, auth.ApiEndpoint, instance, auth.Authority);
        if (entries.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]No models returned.[/]");
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("Id")
            .AddColumn("Vendor")
            .AddColumn("Family")
            .AddColumn("Streaming")
            .AddColumn("Tools")
            .AddColumn("Vision")
            .AddColumn("Premium")
            .AddColumn("Multiplier")
            .AddColumn("Invocation");

        foreach (var m in entries
                     .OrderBy(m => m.Vendor)
                     .ThenBy(m => m.Id))
        {
            table.AddRow(
                CliText.SafeDisplay(m.Id ?? "—"),
                CliText.SafeDisplay(m.Vendor ?? "—"),
                CliText.SafeDisplay(m.Capabilities?.Family ?? "—"),
                Bool(m.Capabilities?.Supports?.Streaming),
                Bool(m.Capabilities?.Supports?.ToolCalls),
                Bool(m.Capabilities?.Supports?.Vision),
                FormatPremium(m.Billing?.IsPremium),
                FormatMultiplier(m.Billing?.Multiplier),
                FormatInvocation(m));
        }

        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine($"[dim]{effectiveModels.Count} models for {CliText.SafeDisplay(instance)} from {CliText.SafeDisplay(auth.ApiEndpoint)}[/]");
        return 0;
    }

    internal static async Task<int> ExecuteQuotaAsync(string home, string instance, CopilotCliTransport transport, CancellationToken ct)
    {
        var auth = await LoadAuthAsync(home, instance, transport, ct);
        if (auth is null)
            return 1;

        using var http = transport.CreateHttpClient(TimeSpan.FromSeconds(30));
        var client = new CopilotDiscoveryClient(http);
        CopilotUserInfo info;
        try
        {
            info = await client.GetUserAsync(auth.GitHubToken, auth.Authority, ct);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Failed to fetch Copilot quota:[/] {CliText.SafeDisplay(ex.Message)}");
            return 2;
        }

        var snapshots = info.QuotaSnapshots ?? new Dictionary<string, CopilotQuotaSnapshot>();
        if (snapshots.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]No quota snapshots reported.[/]");
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("Quota")
            .AddColumn("Remaining %")
            .AddColumn("Remaining")
            .AddColumn("Entitlement")
            .AddColumn("Overage")
            .AddColumn("Unlimited");

        foreach (var (key, snap) in snapshots.OrderBy(kv => kv.Key))
        {
            var pct = snap.PercentRemaining;
            var colour = pct switch
            {
                >= 50 => "green",
                >= 20 => "yellow",
                _ => "red"
            };
            table.AddRow(
                CliText.SafeDisplay(key),
                $"[{colour}]{pct:0.0}%[/]",
                snap.QuotaRemaining.ToString("0.##"),
                snap.Entitlement.ToString("0.##"),
                $"{snap.OverageCount:0.##}{(snap.OveragePermitted ? " (permitted)" : "")}",
                snap.Unlimited ? "[green]yes[/]" : "no");
        }

        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine($"[dim]Provider instance: {CliText.SafeDisplay(instance)} | quota resets: {CliText.SafeDisplay(info.QuotaResetDate ?? "—")}[/]");
        return 0;
    }

    internal static async Task<int> ExecuteTestAsync(string home, string instance, string? modelId, string prompt, CopilotCliTransport transport, CancellationToken ct)
    {
        var auth = await LoadAuthAsync(home, instance, transport, ct);
        if (auth is null)
            return 1;

        if (string.IsNullOrWhiteSpace(auth.ApiEndpoint))
        {
            AnsiConsole.MarkupLine("[red]No Copilot API endpoint cached.[/] Run [green]botnexus provider copilot whoami[/] first.");
            return 1;
        }

        CopilotModelsResponse discovered;
        try
        {
            using var discoveryHttp = transport.CreateHttpClient(TimeSpan.FromSeconds(30));
            discovered = await new CopilotDiscoveryClient(discoveryHttp)
                .GetModelsAsync(auth.ApiEndpoint, auth.CopilotSessionToken, auth.Authority, ct);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Failed to discover the effective Copilot model catalogue:[/] {CliText.SafeDisplay(ex.Message)}");
            return 2;
        }

        modelId = string.IsNullOrWhiteSpace(modelId)
            ? ResolveDefaultInvokableModelId(discovered, auth.ApiEndpoint, instance, auth.Authority)
            : modelId;
        if (string.IsNullOrWhiteSpace(modelId))
        {
            AnsiConsole.MarkupLine("[red]Copilot discovery returned no invokable models.[/] Run [green]botnexus provider copilot models[/] to inspect the catalogue.");
            return 1;
        }

        var model = ResolveEffectiveModel(discovered, auth.ApiEndpoint, modelId, instance, auth.Authority);
        if (model is null)
        {
            var discoveredEntry = discovered.Data?.FirstOrDefault(entry =>
                string.Equals(entry.Id, modelId, StringComparison.Ordinal));
            if (discoveredEntry?.SupportedEndpoints is { Count: > 0 })
            {
                AnsiConsole.MarkupLine(
                    $"[red]Copilot advertises model '{CliText.SafeDisplay(modelId)}' only on unsupported endpoint contract(s):[/] " +
                    CliText.SafeDisplay(string.Join(", ", discoveredEntry.SupportedEndpoints)));
            }
            else
            {
                AnsiConsole.MarkupLine($"[red]Copilot discovery did not return an invokable model named:[/] {CliText.SafeDisplay(modelId)}");
            }
            AnsiConsole.MarkupLine("Run [green]botnexus provider copilot models[/] to inspect the same effective catalogue.");
            return 1;
        }

        var context = new Context(
            SystemContext: null,
            Messages: new Message[]
            {
                new UserMessage(prompt, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            });

        using var http = transport.CreateHttpClient(TimeSpan.FromMinutes(2));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        IApiProvider provider;
        StreamOptions options;
        switch (model.Api)
        {
            case CopilotMessagesProvider.ApiId:
                provider = new CopilotMessagesProvider(http);
                options = new CopilotMessagesOptions { ApiKey = auth.CopilotSessionToken, CancellationToken = ct };
                break;
            case "github-copilot-responses":
                provider = new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance);
                options = new CopilotResponsesOptions { ApiKey = auth.CopilotSessionToken, CancellationToken = ct };
                break;
            case "github-copilot-completions":
                provider = new CopilotCompletionsProvider(http, NullLogger<CopilotCompletionsProvider>.Instance);
                options = new CopilotCompletionsOptions { ApiKey = auth.CopilotSessionToken, CancellationToken = ct };
                break;
            default:
                AnsiConsole.MarkupLine($"[red]Model '{CliText.SafeDisplay(modelId)}' is not registered against a Copilot API ({CliText.SafeDisplay(model.Api)}).[/]");
                return 1;
        }

        AnsiConsole.MarkupLine($"[dim]→ {CliText.SafeDisplay(instance)} | {CliText.SafeDisplay(model.Api)} | {CliText.SafeDisplay(model.Id)} | {CliText.SafeDisplay(model.BaseUrl)}[/]");

        var sw = Stopwatch.StartNew();
        long? firstTokenMs = null;
        var collected = new List<string>();
        try
        {
            var stream = provider.Stream(model, context, options);
            await foreach (var evt in stream.WithCancellation(ct))
            {
                switch (evt)
                {
                    case TextDeltaEvent delta:
                        firstTokenMs ??= sw.ElapsedMilliseconds;
                        collected.Add(delta.Delta);
                        break;
                    case ErrorEvent err:
                        AnsiConsole.MarkupLine($"[red]Stream error:[/] {CliText.SafeDisplay(err.Error.ErrorMessage ?? "unknown")}");
                        return 2;
                    case DoneEvent:
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Provider call failed:[/] {CliText.SafeDisplay(ex.Message)}");
            return 2;
        }

        sw.Stop();
        var text = string.Concat(collected).Trim();
        AnsiConsole.MarkupLine($"[green]✓[/] Round-trip succeeded in {sw.ElapsedMilliseconds} ms (first token: {(firstTokenMs?.ToString() ?? "—")} ms).");
        if (!string.IsNullOrWhiteSpace(text))
        {
            AnsiConsole.MarkupLine($"[dim]Reply:[/] {CliText.SafeDisplay(text)}");
        }
        return 0;
    }

    internal static LlmModel? ResolveEffectiveModel(
        CopilotModelsResponse discovered,
        string apiEndpoint,
        string modelId,
        string providerInstance = "github-copilot",
        CopilotAuthority? authority = null)
    {
        var effectiveAuthority = authority ?? CopilotAuthority.GitHub;
        var registry = new ModelRegistry();
        // #4789: the built-in catalogue describes github.com; a GHE.com instance resolves only
        // models its own tenant advertised.
        if (effectiveAuthority.IsGitHubDotCom)
        {
            new BuiltInModels().RegisterCopilotInstance(registry, providerInstance, providerKey =>
                string.Equals(providerKey, providerInstance, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(apiEndpoint)
                    ? apiEndpoint
                    : null);
        }

        foreach (var discoveredModel in CopilotModelDiscoveryProvider.ProjectModels(discovered, apiEndpoint, providerInstance, effectiveAuthority))
            registry.Register(providerInstance, discoveredModel);

        return registry.GetModel(providerInstance, modelId);
    }

    internal static string FormatPremium(bool? value) => value switch
    {
        true => "[green]yes[/]",
        false => "no",
        null => "[dim]unknown[/]"
    };

    internal static string FormatMultiplier(double? value) => value is null
        ? "[dim]unknown[/]"
        : $"{value.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}×";

    private static Option<string> CreateInstanceOption()
        => new("--instance", () => "github-copilot", "Configured GitHub Copilot provider-instance name.");

    private static string ResolveInstance(string? instance)
        => CopilotAuthLoader.NormalizeProviderInstance(instance ?? "github-copilot");

    internal static string FormatInvocation(CopilotModelInfo model)
    {
        var api = CopilotModelDiscoveryProvider.ResolveApiFormat(
            model.Id ?? string.Empty,
            model.Capabilities?.Family ?? string.Empty,
            model.Vendor ?? string.Empty,
            model.SupportedEndpoints);
        return api is null
            ? $"[red]unsupported: {CliText.SafeDisplay(string.Join(", ", model.SupportedEndpoints ?? []))}[/]"
            : CliText.SafeDisplay(api);
    }

    private static string Bool(bool? value) => value switch
    {
        true => "[green]yes[/]",
        false => "no",
        _ => "[dim]—[/]"
    };

    private static string? ResolveDefaultInvokableModelId(
        CopilotModelsResponse discovered, string apiEndpoint, string providerKey, CopilotAuthority authority)
    {
        return CopilotModelDiscoveryProvider.ProjectModels(discovered, apiEndpoint, providerKey, authority)
            .Select(model => model.Id)
            .FirstOrDefault();
    }
}

/// <summary>
/// The network seams the Copilot diagnostic commands use: an HTTP client factory and the token
/// refresh. Production uses real sockets; tests substitute an in-memory handler so the whole
/// load → refresh → whoami/quota/models/test chain can be checked for cross-host requests (#4789).
/// </summary>
/// <param name="CreateHttpClient">Creates a client with the supplied timeout.</param>
/// <param name="Refresh">Exchanges the GitHub token for a Copilot session on the credential's authority.</param>
internal sealed record CopilotCliTransport(
    Func<TimeSpan, HttpClient> CreateHttpClient,
    Func<OAuthCredentials, CancellationToken, Task<OAuthCredentials>> Refresh)
{
    /// <summary>
    /// The production transport. Redirects are never followed, so a 3xx from a tenant endpoint
    /// cannot carry the bearer token to another authority.
    /// </summary>
    public static CopilotCliTransport Default { get; } = new(
        timeout => new HttpClient(CopilotOAuth.CreateNoRedirectHandler()) { Timeout = timeout },
        CopilotOAuth.RefreshAsync);
}
