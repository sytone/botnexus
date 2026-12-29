using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Agent.Providers.Core.Models;
using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Configuration;
using Spectre.Console;

namespace BotNexus.Cli.Commands.Provider;

/// <summary>
/// Runs <c>botnexus provider setup</c> over the provider packages' setup contributors: pick (or
/// accept) a provider, let its package collect credentials and settings, offer a default model
/// from the composed catalogue, then patch the instance through the canonical writer and only
/// afterwards let the package commit anything it staged (a sign-in, for example). Provider
/// packages also launch it directly (<c>provider copilot login</c>) so the save ordering has one
/// owner.
/// </summary>
internal sealed class ProviderSetupWizard : IProviderSetupLauncher
{
    private const string PendingInstanceKey = "botnexus-wizard-pending-instance";

    private readonly IReadOnlyList<IProviderSetupContributor> _setups;
    private readonly ModelCatalogComposer _composer;
    private readonly ProviderActivationReceipt _activationReceipt;
    private readonly IProviderCliDisplay _display;
    private readonly ProviderSetupLock _saveLock;
    private readonly CliConfigMutation _configMutation;

    public ProviderSetupWizard(
        IEnumerable<IProviderSetupContributor> setups,
        ModelCatalogComposer composer,
        ProviderActivationReceipt activationReceipt,
        IProviderCliDisplay display,
        ProviderSetupLock saveLock,
        CliConfigMutation configMutation)
    {
        _configMutation = configMutation;
        _setups = setups.OrderBy(s => s.Order).ThenBy(s => s.ProviderKey, StringComparer.Ordinal).ToArray();
        _composer = composer;
        _activationReceipt = activationReceipt;
        _display = display;
        _saveLock = saveLock;
    }

    /// <summary>The provider keys the wizard can set up, in presentation order.</summary>
    public IReadOnlyList<string> ProviderKeys => _setups.Select(s => s.ProviderKey).ToArray();

    private IAnsiConsole Console => _display.Console;

    /// <summary>
    /// Runs the interactive setup. With <paramref name="preselectedProvider"/> the provider prompt
    /// is skipped; an unknown provider fails before anything is asked.
    /// </summary>
    public async Task<int> RunAsync(string home, bool verbose, string? preselectedProvider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (preselectedProvider is not null)
        {
            var setup = _setups.FirstOrDefault(s => string.Equals(s.ProviderKey, preselectedProvider, StringComparison.OrdinalIgnoreCase));
            if (setup is null)
            {
                Console.MarkupLine($"[red]Unknown provider '{_display.Safe(preselectedProvider)}'. Known providers: {string.Join(", ", ProviderKeys)}.[/]");
                Console.MarkupLine("[dim]For any other provider, use [green]botnexus provider add[/].[/]");
                return 1;
            }

            return await RunPreselectedAsync(setup, setup.ProviderKey, providerType: null, home, verbose, cancellationToken);
        }

        var chosen = Console.Prompt(
            new SelectionPrompt<IProviderSetupContributor>()
                .Title("Which provider do you want to configure?")
                .AddChoices(_setups)
                .UseConverter(s => s.DisplayName));
        AnnounceConfiguring(chosen.ProviderKey);
        var owner = await EntryOwner.CaptureAsync(_configMutation, home, chosen.ProviderKey, cancellationToken);
        var session = await chosen.BeginAsync(new ProviderSetupRequest(chosen.ProviderKey, home), cancellationToken);
        return session is null
            ? 1
            : await CompleteAsync(session, chosen.ProviderKey, providerType: null, home, owner, verbose, cancellationToken);
    }

    /// <inheritdoc />
    public Task<int> RunAsync(ProviderSetupLaunch launch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(launch);
        cancellationToken.ThrowIfCancellationRequested();
        return RunPreselectedAsync(launch.Setup, launch.Instance, launch.ProviderType, launch.Home, launch.Verbose, cancellationToken);
    }

    /// <summary>
    /// Lists the default-model choices for a provider instance the wizard has not saved yet. The
    /// choices come from the instance's own provider even when its name matches another provider's
    /// canonical key (for example a Copilot instance named <c>openai</c>), and fall back to the
    /// canonical catalogue for providers that publish no per-instance catalogue.
    /// </summary>
    internal static IReadOnlyList<LlmModel> ModelChoicesForNewInstance(
        ModelCatalogComposer composer, string providerName, string? providerType)
    {
        // Composing the instance under a key no catalogue owns keeps another provider's canonical
        // built-ins out of its choices; the wizard only reads model ids and names from it.
        var registry = new ModelRegistry();
        composer.RegisterCatalogs(new ModelCatalogContext(
            registry,
            [new ConfiguredProviderInstance(PendingInstanceKey, providerType, Enabled: true, Host: null, BaseUrl: null)],
            NoEndpointOverrides.Instance));

        var instanceModels = registry.GetModels(PendingInstanceKey);
        return instanceModels.Count > 0 ? instanceModels : registry.GetModels(providerName);
    }

    // A preselected provider is validated before the banner, so a setup that refuses to begin
    // (an invalid saved host, for example) fails before anything else is printed.
    private async Task<int> RunPreselectedAsync(
        IProviderSetup setup,
        string providerName,
        string? providerType,
        string home,
        bool verbose,
        CancellationToken cancellationToken)
    {
        var owner = await EntryOwner.CaptureAsync(_configMutation, home, providerName, cancellationToken);
        var session = await setup.BeginAsync(new ProviderSetupRequest(providerName, home), cancellationToken);
        if (session is null)
            return 1;

        AnnounceConfiguring(providerName);
        return await CompleteAsync(session, providerName, providerType, home, owner, verbose, cancellationToken);
    }

    private void AnnounceConfiguring(string providerName)
        => Console.MarkupLine($"\nConfiguring [green]{_display.Safe(providerName)}[/]...\n");

    // Puts back the entry this setup replaced, or removes the one it created. Skipped when the entry
    // no longer matches what this setup wrote, so a concurrent edit is never overwritten. Runs
    // uncancellable because a cancelled setup is exactly the case that must not leave the write.
    // A failed undo is reported rather than thrown, so the caller can still surface the commit failure.
    private async Task TryRestoreEntryAsync(string home, string providerName, string? previousEntry, string? writtenEntry)
    {
        int exit;
        try
        {
            exit = await _configMutation.ApplyToHomeAsync(
                home,
                document =>
                {
                    if (!SameEntry(document.DescribeEntry(ProviderConfigSection.Name, providerName), writtenEntry))
                        return null;
                    if (previousEntry is null)
                        return document.TryRemoveEntry(ProviderConfigSection.Name, providerName, out var removeError) ? null : removeError;
                    return document.TrySetEntryFrom(ProviderConfigSection.Name, providerName, JsonNode.Parse(previousEntry), out var restoreError)
                        ? null
                        : restoreError;
                },
                "before-provider-rollback",
                CancellationToken.None,
                namedSections: [ProviderConfigSection.Name]);
        }
        catch (Exception)
        {
            exit = 1;
        }

        if (exit != 0)
            Console.MarkupLine(
                $"[yellow]Warning:[/] the provider [green]{_display.Safe(providerName)}[/] entry could not be restored and may " +
                "reference a sign-in that was not saved. Run [green]botnexus provider setup[/] for it again.");
    }

    // The writer persists entries with its own property order, so entries are compared as JSON values.
    private static bool SameEntry(string? left, string? right)
        => left is null || right is null
            ? left == right
            : JsonNode.DeepEquals(JsonNode.Parse(left), JsonNode.Parse(right));

    private async Task<int> CompleteAsync(
        IProviderSetupSession session,
        string providerName,
        string? providerType,
        string home,
        EntryOwner owner,
        bool verbose,
        CancellationToken cancellationToken)
    {
        // Spectre prompts are synchronous and ignore the token, so a cancelled setup must stop
        // before each interactive step rather than wait for an operator who has already left.
        cancellationToken.ThrowIfCancellationRequested();
        var result = await session.ConfigureAsync(cancellationToken);
        if (result is null)
            return 1;

        cancellationToken.ThrowIfCancellationRequested();
        var defaultModel = result.OfferCatalogueModels
            ? PickCatalogueModel(providerName, providerType) ?? result.DefaultModel
            : result.DefaultModel;

        var patch = new ConfigValueMap()
            .Set("enabled", true)
            .Set("apiKey", result.ApiKey);
        if (providerType is not null)
            patch.Set("type", providerType);
        if (result.BaseUrl is not null)
            patch.Set("baseUrl", result.BaseUrl);
        if (result.Api is not null)
            patch.Set("api", result.Api);
        if (defaultModel is not null)
            patch.Set("defaultModel", defaultModel);
        foreach (var (name, value) in result.AdditionalSettings)
            patch.Set(name, ProviderSettingsProjection.ToConfigValue(value));

        // The write, the commit and any rollback form one critical section per home, so a
        // concurrent setup can neither roll back this one's success nor interleave auth.json writes.
        using (var held = await _saveLock.TryAcquireAsync(home, cancellationToken))
        {
            if (held is null)
            {
                Console.MarkupLine(
                    "[red]Error:[/] another provider setup is saving to this BotNexus home. Nothing was written. Retry the command.");
                return 1;
            }

            var saved = await SaveAsync(session, providerName, home, owner, patch, cancellationToken);
            // The canonical writer has already reported the failure; nothing was committed.
            if (saved != 0)
                return saved;

            if (result.CommitReceipt is { } receipt)
                Console.MarkupLine($"[green]✓[/] {_display.Safe(receipt)}");
            Console.MarkupLine($"[green]✓[/] Provider [green]{_display.Safe(providerName)}[/] configured successfully.");
            saved.PrintReceipt();
        }

        _activationReceipt.Print(providerType ?? providerName);

        if (verbose)
        {
            var entry = (await _configMutation.ReadFromHomeAsync(home, cancellationToken))
                .DescribeRedactedEntry(ProviderConfigSection.Name, providerName);
            Console.MarkupLine($"\n[dim]{_display.Safe(entry ?? "{}")}[/]");
        }

        return 0;
    }

    // Patches the entry, then lets the session commit what it staged. Must run under the save lock.
    private async Task<CliConfigMutationResult> SaveAsync(
        IProviderSetupSession session,
        string providerName,
        string home,
        EntryOwner owner,
        ConfigValueMap patch,
        CancellationToken cancellationToken)
    {
        string? previousEntry = null;
        string? writtenEntry = null;
        var exit = await _configMutation.ApplyToHomeAsync(
            home,
            document =>
            {
                previousEntry = document.DescribeEntry(ProviderConfigSection.Name, providerName);
                // The provider checked who owns the entry when it began; a sign-in can take minutes,
                // so an entry created, removed or retyped since then is never overwritten.
                if (EntryOwner.Of(previousEntry) != owner)
                    return $"provider '{providerName}' was changed by another writer during setup. Nothing was written; run the setup again.";
                if (!document.TryPatchEntry(ProviderConfigSection.Name, providerName, patch, out var error))
                    return error;
                writtenEntry = document.DescribeEntry(ProviderConfigSection.Name, providerName);
                return null;
            },
            "before-provider-update",
            cancellationToken,
            namedSections: [ProviderConfigSection.Name]);
        if (exit != 0)
            return exit;

        try
        {
            await session.CommitAsync(cancellationToken);
        }
        catch
        {
            // The entry may now reference state the session failed to persist (an `auth:` key
            // whose credential was never saved), so the write is undone before the failure surfaces.
            // The undo is best-effort: its own failure is reported, never allowed to replace the
            // commit failure the operator needs to see.
            await TryRestoreEntryAsync(home, providerName, previousEntry, writtenEntry);
            throw;
        }

        return exit;
    }
    private string? PickCatalogueModel(string providerName, string? providerType)
    {
        var availableModels = ModelChoicesForNewInstance(_composer, providerName, providerType);
        if (availableModels.Count == 0)
            return null;

        var defaultModel = Console.Prompt(
            new SelectionPrompt<string>()
                .Title("Select a default model:")
                .PageSize(15)
                .AddChoices(availableModels.Select(m => m.Id))
                .UseConverter(id =>
                {
                    var model = availableModels.FirstOrDefault(m => m.Id == id);
                    return _display.Safe(model is not null
                        ? $"{model.Id} — {model.Name}"
                        : id);
                }));

        Console.MarkupLine($"Default model: [green]{_display.Safe(defaultModel)}[/]\n");
        return defaultModel;
    }

    // Whether the entry existed and the provider type it declared when the provider's setup began.
    private sealed record EntryOwner(bool Exists, string? Type)
    {
        public static async Task<EntryOwner> CaptureAsync(
            CliConfigMutation configMutation, string home, string providerName, CancellationToken cancellationToken)
            => Of((await configMutation.ReadFromHomeAsync(home, cancellationToken))
                .DescribeEntry(ProviderConfigSection.Name, providerName));

        public static EntryOwner Of(string? entry)
            => entry is null
                ? new EntryOwner(false, null)
                : new EntryOwner(true, JsonNode.Parse(entry)?["type"] is JsonValue type && type.TryGetValue<string>(out var value) ? value : null);
    }

    // The wizard offers the public built-ins for an instance that is not saved yet, so there is no
    // configured endpoint override to apply.
    private sealed class NoEndpointOverrides : IProviderEndpointResolver
    {
        public static readonly NoEndpointOverrides Instance = new();

        public string? GetApiEndpoint(string providerInstance) => null;
    }
}

/// <summary>Converts provider-package settings to the canonical writer's value shape.</summary>
internal static class ProviderSettingsProjection
{
    /// <summary>Returns <paramref name="value"/> with nested settings converted to <see cref="ConfigValueMap"/>.</summary>
    public static object? ToConfigValue(object? value)
    {
        if (value is not ProviderSettings nested)
            return value;

        var map = new ConfigValueMap();
        foreach (var (name, inner) in nested)
            map.Set(name, ToConfigValue(inner));
        return map;
    }

    /// <summary>Converts a complete settings set to a patch for the canonical writer.</summary>
    public static ConfigValueMap ToConfigValueMap(ProviderSettings settings)
    {
        var map = new ConfigValueMap();
        foreach (var (name, value) in settings)
            map.Set(name, ToConfigValue(value));
        return map;
    }
}
