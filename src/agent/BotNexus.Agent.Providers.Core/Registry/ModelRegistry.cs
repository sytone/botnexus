using BotNexus.Agent.Providers.Core.Diagnostics;
using BotNexus.Agent.Providers.Core.Models;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// Model registry. Port of pi-mono's models.ts registry.
/// Thread-safe via immutable catalogue snapshots swapped under a short registration lock.
/// </summary>
public sealed class ModelRegistry
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, Dictionary<string, LlmModel>> _baseRegistrations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<ModelRegistration>> _ownedRegistrations = new(StringComparer.Ordinal);

    // The provider precedence FindModel walks: each key enters when its first base model registers
    // or when it is reserved, whichever comes first. Owned (config-defined) registrations do not
    // enter it, so a provider known only through them ranks after every ordered provider.
    private readonly List<string> _providerOrder = [];
    private readonly HashSet<string> _orderedProviders = new(StringComparer.OrdinalIgnoreCase);
    private volatile IReadOnlyDictionary<string, IReadOnlyDictionary<string, LlmModel>> _registry =
        new Dictionary<string, IReadOnlyDictionary<string, LlmModel>>(StringComparer.OrdinalIgnoreCase);

    // Provider-key aliases claimed by provider packages (see ReplaceProviderAliases). Swapped as an
    // immutable snapshot under _sync so lookups stay lock-free.
    private volatile IReadOnlyDictionary<string, string> _providerAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    // Selectable context-window tiers for models that advertise the extended-context
    // capability. 200K is the standard ceiling; 1M is the Anthropic-direct extended tier
    // (gated behind the context-1m beta header on the Anthropic messages path).
    private const int StandardContextWindow = 200_000;
    private const int ExtendedContextWindow = 1_000_000;

    /// <summary>
    /// The exact warning template emitted when a re-registration narrows a model's declared input
    /// modalities. Public so tests assert this specific diagnostic rather than "a warning happened".
    /// </summary>
    public const string NarrowingWarningTemplate =
        "Model {ModelId} (provider {Provider}) was re-registered with narrower input modalities: " +
        "[{PreviousModalities}] -> [{NewModalities}]. Modalities lost: [{LostModalities}]. " +
        "Content of the lost modality will be discarded before the request is sent.";

    /// <summary>
    /// Registers (or replaces) a model for a provider.
    /// <para>
    /// Re-registration is normal - composition roots register built-ins, then config-declared and
    /// discovered models over the top. What is <em>not</em> normal is a re-registration that
    /// silently removes an input modality the previous entry declared: that is how a vision model
    /// turns into a text-only model at runtime and starts discarding images with nothing anywhere
    /// to explain it (#2485). The narrowing is still honoured - the later registration wins, as it
    /// always has - but it is now reported as a warning naming both modality sets.
    /// </para>
    /// </summary>
    /// <param name="provider">The provider.</param>
    /// <param name="model">The model.</param>
    public void Register(string provider, LlmModel model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(model);

        lock (_sync)
        {
            if (GetModelCore(provider, model.Id) is { } previous)
                WarnIfModalitiesNarrowed(provider, previous, model);

            if (!_baseRegistrations.TryGetValue(provider, out var models))
            {
                models = new Dictionary<string, LlmModel>(StringComparer.Ordinal);
                _baseRegistrations[provider] = models;
                EnterProviderOrder(provider);
            }

            models[model.Id] = model;
            _registry = BuildSnapshot();
        }
    }

    /// <summary>
    /// Atomically replaces every model registration owned by one runtime source. Registrations
    /// from other owners and the base catalogue remain intact; removing an override reveals the
    /// underlying registration rather than deleting it.
    /// </summary>
    public void ReplaceOwnedRegistrations(string owner, IReadOnlyList<ModelRegistration> registrations)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentNullException.ThrowIfNull(registrations);

        lock (_sync)
        {
            var candidate = registrations.ToArray();
            foreach (var registration in candidate)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(registration.Provider);
                ArgumentNullException.ThrowIfNull(registration.Model);
                if (GetModelCore(registration.Provider, registration.Model.Id) is { } previous)
                    WarnIfModalitiesNarrowed(registration.Provider, previous, registration.Model);
            }

            _ownedRegistrations[owner] = candidate;
            _registry = BuildSnapshot();
        }
    }

    /// <summary>
    /// Forgets the base catalogue registered for <paramref name="provider"/> so it can be registered
    /// afresh. Catalogue composition uses it when an instance's configuration changed while it was
    /// composed: the instance's models from the earlier revision (for example a github.com catalogue
    /// for an instance moved to an enterprise tenant) must not outlive that revision. Owned
    /// registrations and the provider's precedence are kept.
    /// </summary>
    /// <param name="provider">The provider key whose base registrations to remove.</param>
    public void RemoveBaseRegistrations(string provider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);

        lock (_sync)
        {
            if (_baseRegistrations.Remove(provider))
                _registry = BuildSnapshot();
        }
    }

    /// <summary>
    /// Fixes the precedence of a provider key that has no models yet but will receive them later,
    /// so it ranks where it is reserved rather than where its first model happens to arrive.
    /// Catalogue composition reserves each discovery-only provider at its contributor's precedence
    /// (#5295): a GHE.com Copilot tenant has no static catalogue, and without the reservation its
    /// discovered models would rank after every static catalogue. Reserving a key that is already
    /// ranked changes nothing, and a reserved key without models is not listed.
    /// </summary>
    /// <param name="provider">The provider key to rank now.</param>
    public void ReserveProvider(string provider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);

        lock (_sync)
        {
            if (EnterProviderOrder(provider))
                _registry = BuildSnapshot();
        }
    }

    private bool EnterProviderOrder(string provider)
    {
        if (!_orderedProviders.Add(provider))
            return false;

        _providerOrder.Add(provider);
        return true;
    }

    /// <summary>
    /// Emits the narrowing warning when <paramref name="replacement"/> declares strictly fewer input
    /// modalities than <paramref name="previous"/>. A widening or an unchanged set is silent.
    /// </summary>
    private static void WarnIfModalitiesNarrowed(string provider, LlmModel previous, LlmModel replacement)
    {
        var lost = previous.Input
            .Where(m => !replacement.Input.Contains(m, StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (lost.Count == 0)
            return;

        ProviderDiagnostics.CreateLogger(nameof(ModelRegistry)).LogWarning(
            NarrowingWarningTemplate,
            replacement.Id,
            provider,
            string.Join(",", previous.Input),
            string.Join(",", replacement.Input),
            string.Join(",", lost));
    }

    /// <summary>
    /// Replaces every provider-key alias with <paramref name="aliases"/> (alias → canonical provider
    /// key), so operators may write a shorter or legacy name in configuration. Provider packages
    /// declare their aliases as a function of configuration and the host replaces the whole set on
    /// every catalogue build and configuration reload, so an alias that stops applying is removed and
    /// one that starts applying is added; the registry itself names no provider.
    /// </summary>
    /// <param name="aliases">The aliases, matched case-insensitively.</param>
    public void ReplaceProviderAliases(IReadOnlyDictionary<string, string> aliases)
    {
        ArgumentNullException.ThrowIfNull(aliases);
        var replacement = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, canonicalProvider) in aliases)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(alias);
            ArgumentException.ThrowIfNullOrWhiteSpace(canonicalProvider);
            replacement[alias] = canonicalProvider;
        }

        lock (_sync)
            _providerAliases = replacement;
    }

    /// <summary>
    /// Maps a provider key through the aliases declared with <see cref="ReplaceProviderAliases"/>.
    /// Callers that compare provider keys for identity canonicalise both sides through this, so an
    /// alias and its target are treated as the same provider instance.
    /// </summary>
    /// <param name="provider">A provider key or alias.</param>
    /// <returns>The canonical provider key, or <paramref name="provider"/> when it is not an alias.</returns>
    public string ResolveProviderKey(string provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return _providerAliases.TryGetValue(provider, out var canonical) ? canonical : provider;
    }

    /// <summary>
    /// Every key that names the same provider instance as <paramref name="provider"/>: its canonical
    /// key followed by each alias of it. A host uses this to find every configuration declaration
    /// that can back an instance, since an operator may declare it under any of these names.
    /// </summary>
    /// <param name="provider">A provider key or alias.</param>
    public IReadOnlyList<string> GetProviderKeys(string provider)
    {
        var canonical = ResolveProviderKey(provider);
        return [canonical, .. _providerAliases
            .Where(alias => string.Equals(alias.Value, canonical, StringComparison.OrdinalIgnoreCase))
            .Select(alias => alias.Key)
            .Order(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Executes get model.
    /// </summary>
    /// <param name="provider">The provider.</param>
    /// <param name="modelId">The model id.</param>
    /// <returns>The get model result.</returns>
    public LlmModel? GetModel(string provider, string modelId)
    {
        return GetModelCore(provider, modelId);
    }

    /// <summary>
    /// Returns the registered provider keys in precedence order, which <see cref="FindModel"/> walks.
    /// A key ranks at its <see cref="ReserveProvider">reservation</see> or at its first
    /// <see cref="Register">base registration</see>, whichever came first; keys known only through
    /// <see cref="ReplaceOwnedRegistrations">owned registrations</see> follow every ranked key.
    /// </summary>
    /// <returns>The provider keys, highest precedence first.</returns>
    public IReadOnlyList<string> GetProviders()
    {
        return _registry.Keys.ToList();
    }

    /// <summary>
    /// Resolves an unqualified model id (no provider prefix) to a registered model. The id is matched
    /// case-insensitively and the FIRST provider in precedence order (see <see cref="GetProviders"/>)
    /// that registers it wins. Hosts compose catalogues through <see cref="ModelCatalogComposer"/>,
    /// which ranks each contributor's providers by <see cref="IModelCatalogContributor.Precedence"/>,
    /// including providers whose models only arrive through discovery, so this is how a shared id such
    /// as <c>gpt-4o</c> deterministically picks one provider. Returns <c>null</c> when no allowed
    /// provider registers the id.
    /// </summary>
    /// <param name="modelId">The unqualified model id.</param>
    /// <param name="isAllowed">Optional provider filter; providers it rejects are skipped.</param>
    public LlmModel? FindModel(string modelId, Func<string, bool>? isAllowed = null)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            return null;

        foreach (var (provider, models) in _registry)
        {
            if (isAllowed is not null && !isAllowed(provider))
                continue;

            var match = models.Values.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;
        }

        return null;
    }

    /// <summary>
    /// Executes get models.
    /// </summary>
    /// <param name="provider">The provider.</param>
    /// <returns>The get models result.</returns>
    public IReadOnlyList<LlmModel> GetModels(string provider)
    {
        var resolved = ResolveProviderKey(provider);
        return _registry.TryGetValue(resolved, out var models)
            ? models.Values.ToList()
            : [];
    }

    /// <summary>
    /// Calculate cost from usage and model pricing.
    /// Port of pi-mono's calculateCost from models.ts.
    /// </summary>
    public static UsageCost CalculateCost(LlmModel model, Usage usage)
    {
        const decimal perMillion = 1_000_000m;
        var input = usage.Input * model.Cost.Input / perMillion;
        var output = usage.Output * model.Cost.Output / perMillion;
        var cacheRead = usage.CacheRead * model.Cost.CacheRead / perMillion;
        var cacheWrite = usage.CacheWrite * model.Cost.CacheWrite / perMillion;
        var total = input + output + cacheRead + cacheWrite;
        return new UsageCost(input, output, cacheRead, cacheWrite, total);
    }

    /// <summary>
    /// Executes supports extra high.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <returns>The supports extra high result.</returns>
    public static bool SupportsExtraHigh(LlmModel model)
    {
        return model.SupportsExtraHighThinking;
    }

    /// <summary>
    /// Returns the thinking levels a model legitimately supports, so the UI can offer
    /// only valid choices. Non-reasoning models support none; reasoning models support
    /// the base tiers, and ExtraHigh/Max are added only when the model advertises the
    /// extra-high capability.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <returns>The supported thinking levels.</returns>
    public static IReadOnlyList<ThinkingLevel> GetSupportedThinkingLevels(LlmModel model)
    {
        if (!model.Reasoning)
            return [];

        if (model.SupportsExtraHighThinking)
            return
            [
                ThinkingLevel.Minimal,
                ThinkingLevel.Low,
                ThinkingLevel.Medium,
                ThinkingLevel.High,
                ThinkingLevel.ExtraHigh,
                ThinkingLevel.Max
            ];

        return
        [
            ThinkingLevel.Minimal,
            ThinkingLevel.Low,
            ThinkingLevel.Medium,
            ThinkingLevel.High
        ];
    }

    /// <summary>
    /// Reports whether a model can be driven with the extended (1M) context window.
    /// Mirrors <see cref="SupportsExtraHigh"/> for thinking: the capability is carried per
    /// model on the registry so a caller never offers a context size the provider rejects.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <returns>True when the model advertises the extended-context capability.</returns>
    public static bool SupportsExtendedContext(LlmModel model)
    {
        return model.SupportsExtendedContextWindow;
    }

    /// <summary>
    /// Returns the context-window sizes a model legitimately supports, so the UI can offer
    /// only valid choices. Models without the extended capability expose just their single
    /// default window (for example Copilot Claude is fixed at 200K); models that advertise
    /// the extended capability expose the selectable 200K and 1M tiers (Anthropic-direct).
    /// </summary>
    /// <param name="model">The model.</param>
    /// <returns>The supported context-window sizes.</returns>
    public static IReadOnlyList<int> GetSupportedContextSizes(LlmModel model)
    {
        if (model.SupportsExtendedContextWindow)
            return [StandardContextWindow, ExtendedContextWindow];
        return [model.ContextWindow];
    }

    /// <summary>
    /// Executes models are equal.
    /// </summary>
    /// <param name="a">The a.</param>
    /// <param name="b">The b.</param>
    /// <returns>The models are equal result.</returns>
    public static bool ModelsAreEqual(LlmModel a, LlmModel b)
    {
        return string.Equals(a.Id, b.Id, StringComparison.Ordinal) &&
               string.Equals(a.Provider, b.Provider, StringComparison.Ordinal);
    }

    /// <summary>
    /// Executes clear.
    /// </summary>
    public void Clear()
    {
        lock (_sync)
        {
            _baseRegistrations.Clear();
            _ownedRegistrations.Clear();
            _providerOrder.Clear();
            _orderedProviders.Clear();
            _providerAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _registry = new Dictionary<string, IReadOnlyDictionary<string, LlmModel>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private IReadOnlyDictionary<string, IReadOnlyDictionary<string, LlmModel>> BuildSnapshot()
    {
        // Dictionary enumeration follows insertion order while nothing is removed, so seeding the
        // snapshot in _providerOrder is what makes the precedence order observable to FindModel.
        var snapshot = new Dictionary<string, Dictionary<string, LlmModel>>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in _providerOrder)
        {
            snapshot[provider] = _baseRegistrations.TryGetValue(provider, out var models)
                ? new Dictionary<string, LlmModel>(models, StringComparer.Ordinal)
                : new Dictionary<string, LlmModel>(StringComparer.Ordinal);
        }

        foreach (var registrations in _ownedRegistrations.Values)
        {
            foreach (var registration in registrations)
            {
                if (!snapshot.TryGetValue(registration.Provider, out var models))
                {
                    models = new Dictionary<string, LlmModel>(StringComparer.Ordinal);
                    snapshot[registration.Provider] = models;
                }

                models[registration.Model.Id] = registration.Model;
            }
        }

        return snapshot.Where(entry => entry.Value.Count > 0).ToDictionary(
            entry => entry.Key,
            entry => (IReadOnlyDictionary<string, LlmModel>)entry.Value,
            StringComparer.OrdinalIgnoreCase);
    }

    private LlmModel? GetModelCore(string provider, string modelId)
    {
        var resolved = ResolveProviderKey(provider);
        return _registry.TryGetValue(resolved, out var models) && models.TryGetValue(modelId, out var model)
            ? model
            : null;
    }
}
