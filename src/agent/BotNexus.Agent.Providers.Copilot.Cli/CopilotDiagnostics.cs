using System.Diagnostics;
using System.Net.Http.Headers;
using BotNexus.Agent.Providers.Copilot.Completions;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Copilot.Responses;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;
using Microsoft.Extensions.Logging.Abstractions;
using Spectre.Console;

namespace BotNexus.Agent.Providers.Copilot.Cli;

/// <summary>
/// The <c>botnexus provider copilot</c> diagnostics: <c>whoami</c>, <c>models</c>, <c>quota</c>
/// and <c>test</c>. They give operators a fast view of the GitHub Copilot integration without
/// round-tripping through the gateway - useful for debugging auth, listing entitled models,
/// checking the current quota, and confirming the carved-out providers reach the upstream
/// endpoints.
/// </summary>
internal sealed class CopilotDiagnostics
{
    private readonly IProviderCliDisplay _display;
    private readonly CopilotCliTransport _transport;
    private readonly CopilotCredentialResolver _credentials;

    internal CopilotDiagnostics(
        IProviderCliDisplay display,
        IOAuthCredentialStore store,
        IProviderConfigurationReader configuration,
        CopilotCliTransport transport)
    {
        _display = display;
        _transport = transport;
        _credentials = new CopilotCredentialResolver(store, configuration, transport.Refresh);
    }

    private IAnsiConsole Console => _display.Console;

    // #4789: a host mismatch or an untrusted stored endpoint is an operator-actionable binding
    // failure, not a crash. Both are raised before any token leaves the process, so reporting the
    // message (which names no token) and exiting 1 keeps every diagnostic command fail-closed.
    private async Task<CopilotResolvedAuth?> LoadAuthAsync(string home, string instance, CancellationToken ct)
    {
        CopilotResolvedAuth? auth;
        try
        {
            auth = await _credentials.LoadAsync(home, instance, ct);
        }
        catch (InvalidOperationException ex)
        {
            Console.MarkupLine($"[red]{_display.Safe(ex.Message)}[/]");
            return null;
        }

        if (auth is null)
            Console.MarkupLine("[red]Not logged in.[/] Run [green]botnexus provider copilot login[/].");
        return auth;
    }

    internal async Task<int> ExecuteWhoamiAsync(string home, string instance, CancellationToken ct)
    {
        var auth = await LoadAuthAsync(home, instance, ct);
        if (auth is null)
            return 1;

        using var http = _transport.CreateHttpClient(TimeSpan.FromSeconds(30));
        var client = new CopilotDiscoveryClient(http);
        CopilotUserInfo info;
        try
        {
            info = await client.GetUserAsync(auth.GitHubToken, auth.Authority, ct);
        }
        catch (Exception ex)
        {
            Console.MarkupLine($"[red]Failed to fetch Copilot user info:[/] {_display.Safe(ex.Message)}");
            return 2;
        }

        var table = new Table().Border(TableBorder.Rounded).AddColumn("Field").AddColumn("Value");
        table.AddRow("Provider instance", _display.Safe(instance));
        table.AddRow("GitHub host", _display.Safe(auth.Authority.Value));
        table.AddRow("Login", _display.Safe(info.Login ?? "—"));
        table.AddRow("Plan", _display.Safe(info.CopilotPlan ?? "—"));
        table.AddRow("SKU", _display.Safe(info.AccessTypeSku ?? "—"));
        table.AddRow("Assigned", _display.Safe(info.AssignedDate ?? "—"));
        table.AddRow("Chat enabled", info.ChatEnabled ? "[green]yes[/]" : "[red]no[/]");
        table.AddRow("CLI enabled", info.CliEnabled ? "[green]yes[/]" : "[red]no[/]");
        table.AddRow("Organizations", _display.Safe(string.Join(", ", info.OrganizationLoginList ?? new List<string>())));
        table.AddRow("API endpoint", _display.Safe(info.Endpoints?.Api ?? "—"));
        table.AddRow("Cached endpoint", _display.Safe(auth.ApiEndpoint ?? "—"));

        var expiry = auth.ExpiresAtUnixMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(auth.ExpiresAtUnixMs).ToString("yyyy-MM-ddTHH:mm:ssK")
            : "—";
        table.AddRow("Session token expiry", _display.Safe(expiry));

        Console.Write(table);
        return 0;
    }

    internal async Task<int> ExecuteModelsAsync(string home, string instance, CancellationToken ct)
    {
        var auth = await LoadAuthAsync(home, instance, ct);
        if (auth is null)
            return 1;

        if (string.IsNullOrWhiteSpace(auth.ApiEndpoint))
        {
            Console.MarkupLine("[red]No Copilot API endpoint cached.[/] Run [green]botnexus provider copilot whoami[/] first.");
            return 1;
        }

        using var http = _transport.CreateHttpClient(TimeSpan.FromSeconds(30));
        var client = new CopilotDiscoveryClient(http);
        CopilotModelsResponse models;
        try
        {
            models = await client.GetModelsAsync(auth.ApiEndpoint, auth.CopilotSessionToken, auth.Authority, ct);
        }
        catch (Exception ex)
        {
            Console.MarkupLine($"[red]Failed to list Copilot models:[/] {_display.Safe(ex.Message)}");
            return 2;
        }

        var entries = models.Data ?? new List<CopilotModelInfo>();
        var effectiveModels = CopilotModelDiscoveryProvider.ProjectModels(models, auth.ApiEndpoint, instance, auth.Authority);
        if (entries.Count == 0)
        {
            Console.MarkupLine("[yellow]No models returned.[/]");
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
                _display.Safe(m.Id ?? "—"),
                _display.Safe(m.Vendor ?? "—"),
                _display.Safe(m.Capabilities?.Family ?? "—"),
                Bool(m.Capabilities?.Supports?.Streaming),
                Bool(m.Capabilities?.Supports?.ToolCalls),
                Bool(m.Capabilities?.Supports?.Vision),
                FormatPremium(m.Billing?.IsPremium),
                FormatMultiplier(m.Billing?.Multiplier),
                FormatInvocation(m));
        }

        Console.Write(table);
        Console.MarkupLine($"[dim]{effectiveModels.Count} models for {_display.Safe(instance)} from {_display.Safe(auth.ApiEndpoint)}[/]");
        return 0;
    }

    internal async Task<int> ExecuteQuotaAsync(string home, string instance, CancellationToken ct)
    {
        var auth = await LoadAuthAsync(home, instance, ct);
        if (auth is null)
            return 1;

        using var http = _transport.CreateHttpClient(TimeSpan.FromSeconds(30));
        var client = new CopilotDiscoveryClient(http);
        CopilotUserInfo info;
        try
        {
            info = await client.GetUserAsync(auth.GitHubToken, auth.Authority, ct);
        }
        catch (Exception ex)
        {
            Console.MarkupLine($"[red]Failed to fetch Copilot quota:[/] {_display.Safe(ex.Message)}");
            return 2;
        }

        var snapshots = info.QuotaSnapshots ?? new Dictionary<string, CopilotQuotaSnapshot>();
        if (snapshots.Count == 0)
        {
            Console.MarkupLine("[yellow]No quota snapshots reported.[/]");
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
                _display.Safe(key),
                $"[{colour}]{pct:0.0}%[/]",
                snap.QuotaRemaining.ToString("0.##"),
                snap.Entitlement.ToString("0.##"),
                $"{snap.OverageCount:0.##}{(snap.OveragePermitted ? " (permitted)" : "")}",
                snap.Unlimited ? "[green]yes[/]" : "no");
        }

        Console.Write(table);
        Console.MarkupLine($"[dim]Provider instance: {_display.Safe(instance)} | quota resets: {_display.Safe(info.QuotaResetDate ?? "—")}[/]");
        return 0;
    }

    internal async Task<int> ExecuteTestAsync(string home, string instance, string? modelId, string prompt, CancellationToken ct)
    {
        var auth = await LoadAuthAsync(home, instance, ct);
        if (auth is null)
            return 1;

        if (string.IsNullOrWhiteSpace(auth.ApiEndpoint))
        {
            Console.MarkupLine("[red]No Copilot API endpoint cached.[/] Run [green]botnexus provider copilot whoami[/] first.");
            return 1;
        }

        CopilotModelsResponse discovered;
        try
        {
            using var discoveryHttp = _transport.CreateHttpClient(TimeSpan.FromSeconds(30));
            discovered = await new CopilotDiscoveryClient(discoveryHttp)
                .GetModelsAsync(auth.ApiEndpoint, auth.CopilotSessionToken, auth.Authority, ct);
        }
        catch (Exception ex)
        {
            Console.MarkupLine($"[red]Failed to discover the effective Copilot model catalogue:[/] {_display.Safe(ex.Message)}");
            return 2;
        }

        modelId = string.IsNullOrWhiteSpace(modelId)
            ? ResolveDefaultInvokableModelId(discovered, auth.ApiEndpoint, instance, auth.Authority)
            : modelId;
        if (string.IsNullOrWhiteSpace(modelId))
        {
            Console.MarkupLine("[red]Copilot discovery returned no invokable models.[/] Run [green]botnexus provider copilot models[/] to inspect the catalogue.");
            return 1;
        }

        var model = ResolveEffectiveModel(discovered, auth.ApiEndpoint, modelId, instance, auth.Authority);
        if (model is null)
        {
            var discoveredEntry = discovered.Data?.FirstOrDefault(entry =>
                string.Equals(entry.Id, modelId, StringComparison.Ordinal));
            if (discoveredEntry?.SupportedEndpoints is { Count: > 0 })
            {
                Console.MarkupLine(
                    $"[red]Copilot advertises model '{_display.Safe(modelId)}' only on unsupported endpoint contract(s):[/] " +
                    _display.Safe(string.Join(", ", discoveredEntry.SupportedEndpoints)));
            }
            else
            {
                Console.MarkupLine($"[red]Copilot discovery did not return an invokable model named:[/] {_display.Safe(modelId)}");
            }
            Console.MarkupLine("Run [green]botnexus provider copilot models[/] to inspect the same effective catalogue.");
            return 1;
        }

        var context = new Context(
            SystemContext: null,
            Messages: new Message[]
            {
                new UserMessage(prompt, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            });

        using var http = _transport.CreateHttpClient(TimeSpan.FromMinutes(2));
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
                Console.MarkupLine($"[red]Model '{_display.Safe(modelId)}' is not registered against a Copilot API ({_display.Safe(model.Api)}).[/]");
                return 1;
        }

        Console.MarkupLine($"[dim]→ {_display.Safe(instance)} | {_display.Safe(model.Api)} | {_display.Safe(model.Id)} | {_display.Safe(model.BaseUrl)}[/]");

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
                        Console.MarkupLine($"[red]Stream error:[/] {_display.Safe(err.Error.ErrorMessage ?? "unknown")}");
                        return 2;
                    case DoneEvent:
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Console.MarkupLine($"[red]Provider call failed:[/] {_display.Safe(ex.Message)}");
            return 2;
        }

        sw.Stop();
        var text = string.Concat(collected).Trim();
        Console.MarkupLine($"[green]✓[/] Round-trip succeeded in {sw.ElapsedMilliseconds} ms (first token: {(firstTokenMs?.ToString() ?? "—")} ms).");
        if (!string.IsNullOrWhiteSpace(text))
        {
            Console.MarkupLine($"[dim]Reply:[/] {_display.Safe(text)}");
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
            CopilotModelCatalog.RegisterInstance(registry, providerInstance, providerKey =>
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

    internal string FormatInvocation(CopilotModelInfo model)
    {
        var api = CopilotModelDiscoveryProvider.ResolveApiFormat(
            model.Id ?? string.Empty,
            model.Capabilities?.Family ?? string.Empty,
            model.Vendor ?? string.Empty,
            model.SupportedEndpoints);
        return api is null
            ? $"[red]unsupported: {_display.Safe(string.Join(", ", model.SupportedEndpoints ?? []))}[/]"
            : _display.Safe(api);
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
