using System.CommandLine;
using System.Net.Http.Json;
using System.Text.Json;
using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Cli.Commands.Provider;
using BotNexus.Cli.Diagnostics;
using BotNexus.Gateway.Configuration;
using Spectre.Console;
using BotNexus.Cli.Services;

namespace BotNexus.Cli.Commands;

/// <summary>
/// <c>botnexus provider</c>: the provider-neutral commands (setup, list, add, remove, test) plus
/// whatever the provider packages contribute. Provider-specific behaviour - setup flows,
/// <c>add</c> forms, auth display, restart notices and subcommands such as
/// <c>provider copilot</c> - comes from the packages through the contracts in
/// <c>BotNexus.Agent.Providers.Core.Cli</c>, so this command names no provider.
/// </summary>
internal sealed class ProviderCommand
{
    private readonly ProviderSetupWizard _setup;
    private readonly ProviderActivationReceipt _activationReceipt;
    private readonly IReadOnlyList<IProviderCliContributor> _commands;
    private readonly IReadOnlyList<IProviderAddContributor> _addForms;
    private readonly IReadOnlyList<IProviderAuthDisplayContributor> _authDisplays;
    private readonly IPlatformConfigAccessor _configuration;
    private readonly CliConfigMutation _configMutation;

    public ProviderCommand(
        ProviderSetupWizard setup,
        ProviderActivationReceipt activationReceipt,
        IEnumerable<IProviderCliContributor> commands,
        IEnumerable<IProviderAddContributor> addForms,
        IEnumerable<IProviderAuthDisplayContributor> authDisplays,
        IPlatformConfigAccessor configuration,
        CliConfigMutation configMutation)
    {
        _configMutation = configMutation;
        _setup = setup;
        _activationReceipt = activationReceipt;
        _commands = commands.OrderBy(c => c.Order).ToArray();
        _addForms = addForms.OrderBy(f => f.ProviderType, StringComparer.Ordinal).ToArray();
        _authDisplays = authDisplays.ToArray();
        _configuration = configuration;
    }

    public Command Build(Option<bool> verboseOption, Option<string?> targetOption)
    {
        var command = new Command("provider", "Configure and authenticate LLM providers.");
        var knownProviders = string.Join(" | ", _setup.ProviderKeys);

        var setupCommand = new Command("setup", "Interactively add and authenticate a new provider.");
        var setupProviderOption = new Option<string?>("--provider", () => null,
            $"Pre-select the provider to configure ({knownProviders}). Skips the interactive provider-selection prompt and runs the rest of the setup flow (API-key prompt or OAuth device-code flow). Useful for scripting and integration tests.");
        setupCommand.Add(setupProviderOption);
        setupCommand.SetHandler(async context =>
        {
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var home = CliPaths.ResolveTarget(context.ParseResult.GetValueForOption(targetOption));
            var preselected = context.ParseResult.GetValueForOption(setupProviderOption);
            context.ExitCode = await ExecuteSetupAsync(home, verbose, preselected, CancellationToken.None);
        });

        var listCommand = new Command("list", "List configured providers.");
        listCommand.SetHandler(async context =>
        {
            var home = CliPaths.ResolveTarget(context.ParseResult.GetValueForOption(targetOption));
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            context.ExitCode = await ExecuteListAsync(home, verbose, CancellationToken.None);
        });

        command.AddCommand(setupCommand);
        command.AddCommand(listCommand);
        command.AddCommand(BuildAddCommand(verboseOption, targetOption));
        command.AddCommand(BuildRemoveCommand(verboseOption, targetOption));
        command.AddCommand(BuildTestCommand());

        var context = new ProviderCliContext(verboseOption, targetOption, _setup);
        foreach (var contributor in _commands)
            command.AddCommand(contributor.BuildCommand(context));

        // Default to setup when no subcommand given
        var defaultProviderOption = new Option<string?>("--provider", () => null,
            $"Pre-select the provider to configure ({knownProviders}). Skips the interactive provider-selection prompt.") { IsHidden = true };
        command.Add(defaultProviderOption);
        command.SetHandler(async context =>
        {
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var home = CliPaths.ResolveTarget(context.ParseResult.GetValueForOption(targetOption));
            var preselected = context.ParseResult.GetValueForOption(defaultProviderOption);
            context.ExitCode = preselected is null
                ? await ExecuteDefaultAsync(home, verbose, CancellationToken.None)
                : await ExecuteSetupAsync(home, verbose, preselected, CancellationToken.None);
        });

        return command;
    }

    private Command BuildAddCommand(Option<bool> verboseOption, Option<string?> targetOption)
    {
        var cmd = new Command("add", "Add or update a provider non-interactively. Useful for scripts and CI.");
        var nameOpt = new Option<string>("--name", "Provider name (e.g. 'openai', 'integration-mock').") { IsRequired = true };
        var typeHelp = string.Join(" ", new[] { "Built-in provider type." }.Concat(_addForms.Select(f => f.TypeHelp)));
        var typeOpt = new Option<string?>("--type", () => null, typeHelp);
        var apiOpt = new Option<string?>("--api", () => null, "API contract handled by this provider (e.g. 'openai-completions', 'openai-responses', 'anthropic-messages', 'integration-mock'). Defaults to 'openai-completions'.");
        var apiKeyOpt = new Option<string?>("--api-key", () => null, "API key value, or 'auth:<name>' to reference an auth.json OAuth entry.");
        var baseUrlOpt = new Option<string?>("--base-url", () => null, "Base URL for OpenAI-compatible endpoints, or catalog path for 'integration-mock'.");
        var defaultModelOpt = new Option<string?>("--default-model", () => null, "Default model id for this provider.");
        var modelsOpt = new Option<string[]>("--model", () => Array.Empty<string>(), "Allowed model id (repeatable). Omit to allow all models registered for this provider.")
        {
            AllowMultipleArgumentsPerToken = true
        };
        var disabledOpt = new Option<bool>("--disabled", () => false, "Mark the provider as disabled. Disabled providers are hidden from the API.");
        var forms = _addForms.Select(f => (f.ProviderType, Form: f.CreateForm())).ToArray();

        cmd.AddOption(nameOpt);
        cmd.AddOption(typeOpt);
        cmd.AddOption(apiOpt);
        cmd.AddOption(apiKeyOpt);
        foreach (var option in forms.SelectMany(f => f.Form.Options))
            cmd.AddOption(option);
        cmd.AddOption(baseUrlOpt);
        cmd.AddOption(defaultModelOpt);
        cmd.AddOption(modelsOpt);
        cmd.AddOption(disabledOpt);

        cmd.SetHandler(async context =>
        {
            var parse = context.ParseResult;
            var verbose = parse.GetValueForOption(verboseOption);
            var home = CliPaths.ResolveTarget(parse.GetValueForOption(targetOption));
            var name = parse.GetValueForOption(nameOpt) ?? string.Empty;
            var type = parse.GetValueForOption(typeOpt);
            var apiKey = parse.GetValueForOption(apiKeyOpt);
            var baseUrl = parse.GetValueForOption(baseUrlOpt);
            var defaultModel = parse.GetValueForOption(defaultModelOpt);
            var models = parse.GetValueForOption(modelsOpt) ?? Array.Empty<string>();
            var enabled = !parse.GetValueForOption(disabledOpt);

            var (formType, form) = forms.FirstOrDefault(f => string.Equals(f.ProviderType, type, StringComparison.OrdinalIgnoreCase));
            context.ExitCode = form is not null
                ? await ExecuteAddFormAsync(
                    home, formType, form, new ProviderAddRequest(name, apiKey, baseUrl, defaultModel, models, enabled), parse,
                    verbose, CancellationToken.None)
                : await ExecuteAddAsync(
                    home, name, parse.GetValueForOption(apiOpt), apiKey, baseUrl, defaultModel, models,
                    enabled, verbose, CancellationToken.None);
        });

        return cmd;
    }

    private static Command BuildTestCommand()
    {
        var cmd = new Command("test", "Validate a provider through the running gateway's live registry and credential path.");
        var nameOpt = new Option<string>("--name", "Provider instance name to validate.") { IsRequired = true };
        var urlOpt = new Option<string>("--url", () => GatewayClientFactory.DefaultUrl, "Gateway base URL.");
        var tokenOpt = new Option<string?>("--token", "Gateway API credential. Required when --url is not the local gateway.");

        cmd.AddOption(nameOpt);
        cmd.AddOption(urlOpt);
        cmd.AddOption(tokenOpt);
        cmd.SetHandler(async context =>
        {
            var name = context.ParseResult.GetValueForOption(nameOpt) ?? string.Empty;
            var url = context.ParseResult.GetValueForOption(urlOpt) ?? GatewayClientFactory.DefaultUrl;
            var token = context.ParseResult.GetValueForOption(tokenOpt);
            context.ExitCode = await ExecuteTestAsync(url, name, context.GetCancellationToken(), token);
        });

        return cmd;
    }

    private Command BuildRemoveCommand(Option<bool> verboseOption, Option<string?> targetOption)
    {
        var cmd = new Command("remove", "Remove a provider non-interactively.");
        var nameOpt = new Option<string>("--name", "Provider name to remove.") { IsRequired = true };

        cmd.AddOption(nameOpt);

        cmd.SetHandler(async context =>
        {
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var home = CliPaths.ResolveTarget(context.ParseResult.GetValueForOption(targetOption));
            var name = context.ParseResult.GetValueForOption(nameOpt) ?? string.Empty;

            context.ExitCode = await ExecuteRemoveAsync(home, name, verbose, CancellationToken.None);
        });

        return cmd;
    }

    internal async Task<int> ExecuteAddAsync(
        string home,
        string name,
        string? api,
        string? apiKey,
        string? baseUrl,
        string? defaultModel,
        IReadOnlyCollection<string> models,
        bool enabled,
        bool verbose,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            AnsiConsole.MarkupLine("[red]--name is required.[/]");
            return 1;
        }

        var existed = (await _configMutation.ReadFromHomeAsync(home, cancellationToken))
            .FindEntryKey(ProvidersPath, name) is not null;

        // PATCH semantics: only the flags the caller actually supplied are written. Fields the CLI
        // does not model - reasoning, context capability, and anything a future schema adds - are
        // never mentioned and therefore survive verbatim (#2057).
        var patch = new ConfigValueMap()
            .Set("enabled", enabled)
            .SetIfNotNull("apiKey", apiKey)
            .SetIfNotNull("baseUrl", baseUrl)
            .SetIfNotNull("defaultModel", defaultModel)
            .SetIfNotNull("api", api);

        if (models.Count > 0)
            patch.Set("models", models.ToArray());

        var exitCode = await _configMutation.ApplyToHomeAsync(
            home,
            document =>
            {
                if (!enabled)
                {
                    var dependentAgents = GetDependentAgents(document, name);
                    if (dependentAgents.Count > 0)
                        return FormatAssignedProviderError(name, dependentAgents, "disabling");
                }

                return document.TryPatchEntry(ProvidersPath, name, patch, out var error) ? null : error;
            },
            "before-provider-update",
            cancellationToken,
            // #2816: removing the last provider legitimately empties `providers`, so this command
            // names the one section it owns. It still cannot touch `channels`.
            namedSections: [ProvidersPath]);
        if (exitCode != 0)
            return exitCode;

        AnsiConsole.MarkupLine(existed
            ? $"[green]✓[/] Provider [green]{name}[/] updated."
            : $"[green]✓[/] Provider [green]{name}[/] added.");
        exitCode.PrintReceipt();
        var effectiveDocument = await _configMutation.ReadFromHomeAsync(home, cancellationToken);
        var effectiveKey = effectiveDocument.FindEntryKey(ProvidersPath, name);
        string? effectiveType = null;
        if (effectiveKey is not null)
            effectiveDocument.TryGetString($"providers.{effectiveKey}.type", out effectiveType);
        // An entry without an explicit type is resolved by its name, as the gateway does.
        _activationReceipt.Print(string.IsNullOrWhiteSpace(effectiveType) ? name : effectiveType);

        if (verbose)
        {
            var saved = effectiveDocument.DescribeRedactedEntry(ProvidersPath, name);
            AnsiConsole.MarkupLine($"\n[dim]{CliText.SafeDisplay(saved ?? "{}")}[/]");
        }

        return 0;
    }

    /// <summary>
    /// Writes a provider whose package owns the complete entry shape for its type (for example
    /// Microsoft Foundry): the package validates the request and returns the full patch, and the
    /// host persists it and prints the receipts.
    /// </summary>
    internal async Task<int> ExecuteAddFormAsync(
        string home,
        string providerType,
        IProviderAddForm form,
        ProviderAddRequest request,
        System.CommandLine.Parsing.ParseResult parseResult,
        bool verbose,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return WriteValidationError("--name is required.");

        var binding = form.Bind(request, parseResult);
        if (binding.Error is not null || binding.Settings is null)
            return WriteValidationError(binding.Error ?? "The provider settings are invalid.");

        var patch = ProviderSettingsProjection.ToConfigValueMap(binding.Settings);
        var existed = (await _configMutation.ReadFromHomeAsync(home, cancellationToken))
            .FindEntryKey(ProvidersPath, request.Name) is not null;
        var exitCode = await _configMutation.ApplyToHomeAsync(
            home,
            document => document.TryPatchEntry(ProvidersPath, request.Name, patch, out var error) ? null : error,
            "before-provider-update",
            cancellationToken,
            namedSections: [ProvidersPath]);
        if (exitCode != 0)
            return exitCode;

        var label = CliText.SafeDisplay(binding.Label);
        var name = CliText.SafeDisplay(request.Name);
        AnsiConsole.MarkupLine(existed
            ? $"[green]✓[/] {label} [green]{name}[/] updated."
            : $"[green]✓[/] {label} [green]{name}[/] added.");
        exitCode.PrintReceipt();
        _activationReceipt.Print(providerType);
        return 0;
    }

    private static int WriteValidationError(string error)
    {
        AnsiConsole.MarkupLine($"[red]{CliText.SafeDisplay(error)}[/]");
        return 1;
    }
    internal static async Task<int> ExecuteTestAsync(
        string baseUrl,
        string name,
        CancellationToken cancellationToken,
        string? token = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            AnsiConsole.MarkupLine("[red]--name is required.[/]");
            return 1;
        }

        var resolution = GatewayClientFactory.Resolve(
            baseUrl,
            TimeSpan.FromSeconds(15),
            token,
            GatewayClientFactory.DefaultCredentialSource());
        if (resolution.Client is null)
        {
            AnsiConsole.MarkupLine("[red]{0}[/]", CliText.SafeDisplay(resolution.RefusalMessage!));
            return 1;
        }

        using var client = resolution.Client;
        try
        {
            using var response = await client.GetAsync(
                $"/api/providers/{Uri.EscapeDataString(name)}/health",
                cancellationToken).ConfigureAwait(false);
            ProviderHealthReceipt? health = null;
            try
            {
                health = await response.Content.ReadFromJsonAsync<ProviderHealthReceipt>(
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException) when (!response.IsSuccessStatusCode)
            {
                // Error responses may use the gateway's ordinary string/problem-details shape.
                // Status is still authoritative; never mistake that body mismatch for readiness.
            }

            if (response.IsSuccessStatusCode && health is { Status: "healthy" })
            {
                AnsiConsole.MarkupLine(
                    "[green]✓[/] Provider [green]{0}[/] is active and validated by the running gateway.",
                    CliText.SafeDisplay(name));
                AnsiConsole.MarkupLine("  Models: {0}", health.Models);
                AnsiConsole.MarkupLine("  Credentials: [green]resolved[/]");
                return 0;
            }

            AnsiConsole.MarkupLine(
                "[red]Provider {0} is not ready in the running gateway.[/]",
                CliText.SafeDisplay(name));
            if (!string.IsNullOrWhiteSpace(health?.Error))
                AnsiConsole.MarkupLine("  {0}", CliText.SafeDisplay(health.Error));
            else if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                AnsiConsole.MarkupLine("  The provider is absent from the live model registry; wait for configuration reload or inspect the running gateway configuration.");
            else
                AnsiConsole.MarkupLine("  Gateway health check returned HTTP {0}.", (int)response.StatusCode);
            return 1;
        }
        catch (HttpRequestException ex)
        {
            AnsiConsole.MarkupLine(
                "[red]Cannot reach gateway at {0}:[/] {1}",
                CliText.SafeDisplay(GatewayDiagnosticsProjection.ProjectUrl(baseUrl)),
                CliText.SafeDisplay(GatewayDiagnosticsProjection.ProjectMessage(ex.Message)));
            return 1;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            AnsiConsole.MarkupLine("[red]Provider validation timed out.[/]");
            return 1;
        }
        catch (JsonException)
        {
            AnsiConsole.MarkupLine("[red]The running gateway returned an invalid provider health response.[/]");
            return 1;
        }
    }

    private sealed record ProviderHealthReceipt(string Status, int Models, bool HasCredentials, string? Error);

    /// <summary>Raw-document paths used by provider dependency checks and mutations.</summary>
    private const string ProvidersPath = ProviderConfigSection.Name;
    private const string AgentsPath = "agents";

    private static IReadOnlyList<string> GetDependentAgents(ConfigDocument document, string providerName) =>
        document.GetEntryKeys(AgentsPath)
            .Where(agentName =>
            {
                var agentJson = document.DescribeEntry(AgentsPath, agentName);
                if (agentJson is null)
                    return false;

                using var agent = JsonDocument.Parse(agentJson);
                return agent.RootElement.TryGetProperty("provider", out var provider)
                       && provider.ValueKind == JsonValueKind.String
                       && string.Equals(provider.GetString(), providerName, StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(agentName => agentName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string FormatAssignedProviderError(
        string providerName,
        IReadOnlyCollection<string> dependentAgents,
        string operation)
    {
        var agentList = string.Join(", ", dependentAgents.Select(CliText.SafeDisplay));
        return $"Provider '{CliText.SafeDisplay(providerName)}' is assigned to {dependentAgents.Count} agent(s): {agentList}. Reassign those agents before {operation} the provider.";
    }

    internal async Task<int> ExecuteRemoveAsync(string home, string name, bool verbose, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            AnsiConsole.MarkupLine("[red]--name is required.[/]");
            return 1;
        }

        var document = await _configMutation.ReadFromHomeAsync(home, cancellationToken);
        if (document.FindEntryKey(ProvidersPath, name) is null)
        {
            AnsiConsole.MarkupLine($"[yellow]No provider named '{CliText.SafeDisplay(name)}' to remove.[/]");
            return 0;
        }

        var exitCode = await _configMutation.ApplyToHomeAsync(
            home,
            candidate =>
            {
                var dependentAgents = GetDependentAgents(candidate, name);
                if (dependentAgents.Count > 0)
                    return FormatAssignedProviderError(name, dependentAgents, "removing");

                return candidate.TryRemoveEntry(ProvidersPath, name, out var error) ? null : error;
            },
            "before-provider-update",
            cancellationToken,
            // #2816: removing the last provider legitimately empties `providers`, so this command
            // names the one section it owns. It still cannot touch `channels`.
            namedSections: [ProvidersPath]);
        if (exitCode != 0)
            return exitCode;

        AnsiConsole.MarkupLine($"[green]✓[/] Provider [green]{CliText.SafeDisplay(name)}[/] removed.");
        exitCode.PrintReceipt();
        if (verbose)
        {
            var remaining = (await _configMutation.ReadFromHomeAsync(home, cancellationToken))
                .CountEntries(ProvidersPath);
            AnsiConsole.MarkupLine($"[dim]Remaining providers: {remaining}[/]");
        }

        return 0;
    }

    internal async Task<int> ExecuteSetupAsync(string home, bool verbose, string? preselectedProvider, CancellationToken cancellationToken)
        => await _setup.RunAsync(home, verbose, preselectedProvider, cancellationToken);

    internal async Task<int> ExecuteDefaultAsync(string home, bool verbose, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryReadConfig(home, out var config))
            return 1;

        if (!(config.Providers?.Values.Any(p => p.Enabled) ?? false))
        {
            AnsiConsole.MarkupLine("[yellow]No providers configured.[/]");
            AnsiConsole.MarkupLine("Starting provider setup wizard...\n");
            return await ExecuteSetupAsync(home, verbose, preselectedProvider: null, cancellationToken);
        }

        return RenderList(config);
    }

    internal Task<int> ExecuteListAsync(string home, bool verbose, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(TryReadConfig(home, out var config) ? RenderList(config) : 1);
    }

    private int RenderList(PlatformConfig config)
    {
        if (config.Providers is null || config.Providers.Count == 0)
        {
            AnsiConsole.MarkupLine("[yellow]No providers configured.[/] Run [green]botnexus provider setup[/] to add one.");
            return 0;
        }

        var table = new Table()
            .AddColumn("Provider")
            .AddColumn("Enabled")
            .AddColumn("Auth")
            .AddColumn("Default Model")
            .AddColumn("Base URL");

        foreach (var (name, provider) in config.Providers)
        {
            var authDisplay = GetAuthDisplay(provider);
            table.AddRow(
                name,
                provider.Enabled ? "[green]Yes[/]" : "[red]No[/]",
                authDisplay,
                provider.ResolveChatDefaultModel() ?? "[dim]—[/]",
                provider.BaseUrl ?? "[dim]default[/]");
        }

        AnsiConsole.Write(table);
        return 0;
    }

    // The accessor composes the SQLite store with the optional JSON projection, so a home without
    // the projection still yields its stored providers. An unreadable authority is reported rather
    // than read as empty: "No providers configured" would launch the setup wizard over real config.
    private bool TryReadConfig(string home, out PlatformConfig config)
    {
        try
        {
            config = _configuration.GetFromHome(home);
            return true;
        }
        catch (PlatformConfigUnreadableException ex)
        {
            AnsiConsole.MarkupLine($"[red]Could not read the provider configuration:[/] {CliText.SafeDisplay(ex.Message)}");
            config = new PlatformConfig();
            return false;
        }
    }

    private string GetAuthDisplay(ProviderConfig provider)
    {
        var contributor = _authDisplays.FirstOrDefault(d => string.Equals(d.ProviderType, provider.Type, StringComparison.OrdinalIgnoreCase));
        if (contributor is not null)
            return contributor.Describe(new ProviderAuthSnapshot(provider.ApiKey, provider.Authentication?.Type));

        var apiKey = provider.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
            return "[dim]none[/]";
        if (apiKey.StartsWith("auth:", StringComparison.OrdinalIgnoreCase))
            return "[cyan]OAuth[/]";
        if (apiKey.Length > 8)
            return $"[green]{CliText.SafeDisplay(apiKey[..4])}...{CliText.SafeDisplay(apiKey[^4..])}[/]";
        return "[green]configured[/]";
    }
}