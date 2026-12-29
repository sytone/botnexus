using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Projects config-defined chat models into the live model registry and replaces that complete
/// owned overlay whenever the effective platform configuration changes.
/// </summary>
public sealed class ConfigDefinedModelRegistryReconciler : IHostedService, IDisposable
{
    private const string Owner = "platform-config";
    private readonly IOptionsMonitor<PlatformConfig> _config;
    private readonly ModelRegistry _registry;
    private readonly ApiProviderRegistry? _apiProviders;
    private readonly WithheldProviderInstances? _withheld;
    private readonly ILogger<ConfigDefinedModelRegistryReconciler> _logger;
    private volatile IReadOnlyDictionary<string, string> _activationFailures =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private IDisposable? _subscription;
    private readonly object _reconcileLock = new();
    private long _reconcileGeneration;

    public ConfigDefinedModelRegistryReconciler(
        IOptionsMonitor<PlatformConfig> config,
        ModelRegistry registry,
        ILogger<ConfigDefinedModelRegistryReconciler> logger)
        : this(config, registry, apiProviders: null, logger)
    {
    }

    /// <summary>
    /// Creates the production reconciler with the execution-provider registry used to reject
    /// catalogue entries that cannot be routed by an agent turn.
    /// </summary>
    public ConfigDefinedModelRegistryReconciler(
        IOptionsMonitor<PlatformConfig> config,
        ModelRegistry registry,
        ApiProviderRegistry? apiProviders,
        ILogger<ConfigDefinedModelRegistryReconciler> logger)
        : this(config, registry, apiProviders, withheld: null, logger)
    {
    }

    /// <summary>
    /// Creates the gateway reconciler, which also leaves without models every instance the startup
    /// catalogue composition withheld until restart: the transports cannot serve its live declaration.
    /// </summary>
    public ConfigDefinedModelRegistryReconciler(
        IOptionsMonitor<PlatformConfig> config,
        ModelRegistry registry,
        ApiProviderRegistry? apiProviders,
        WithheldProviderInstances? withheld,
        ILogger<ConfigDefinedModelRegistryReconciler> logger)
    {
        _config = config;
        _registry = registry;
        _apiProviders = apiProviders;
        _withheld = withheld;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _subscription ??= _config.OnChange((_, _) => ReconcileCurrent());
        ReconcileCurrent();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        _subscription = null;
    }

    /// <summary>
    /// Returns the current activation failure for a configured provider, if its latest catalogue
    /// revision was rejected. A successful later revision clears the failure.
    /// </summary>
    public string? GetActivationFailure(string providerName) =>
        _activationFailures.TryGetValue(providerName, out var failure) ? failure : null;

    private void ReconcileCurrent()
    {
        lock (_reconcileLock)
        {
            // Notifications can arrive late or overlap startup. Read the current snapshot under
            // the same lock rather than allowing an older callback to restore an old catalogue.
            var generation = ++_reconcileGeneration;
            var current = _config.CurrentValue;
            // A synchronous notification during the read can re-enter this lock and already
            // apply a newer snapshot. Do not overwrite that nested reconciliation on return.
            if (generation == _reconcileGeneration)
                Apply(current);
        }
    }

    private void Apply(PlatformConfig config)
    {
        try
        {
            var registrations = BuildRegistrations(config);
            _registry.ReplaceOwnedRegistrations(Owner, registrations);
            _activationFailures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _logger.LogInformation(
                "Reconciled {ModelCount} config-defined model registrations.",
                registrations.Count);
        }
        catch (ConfigDefinedProviderActivationException ex)
        {
            _activationFailures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [ex.ProviderName] = ex.Message
            };
            _logger.LogError(ex, "Rejected config-defined model catalogue; retaining last-known-good registrations.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Rejected config-defined model catalogue; retaining last-known-good registrations.");
        }
    }

    internal IReadOnlyList<ModelRegistration> BuildRegistrations(PlatformConfig config)
    {
        var registrations = new List<ModelRegistration>();
        if (config.Providers is null)
            return registrations;

        foreach (var (providerName, providerConfig) in config.Providers)
        {
            if (!providerConfig.Enabled ||
                _withheld?.Contains(providerName) == true ||
                string.Equals(providerConfig.Type, "github-copilot", StringComparison.OrdinalIgnoreCase) ||
                IsLegacyCanonicalCopilot(providerName, providerConfig))
                continue;

            var apiName = string.IsNullOrWhiteSpace(providerConfig.ResolveChatApi())
                ? "openai-completions"
                : providerConfig.ResolveChatApi()!;
            if (apiName == "openai-completions" && string.IsNullOrWhiteSpace(providerConfig.BaseUrl))
                throw new ConfigDefinedProviderActivationException(
                    providerName,
                    $"Provider '{providerName}' requires a base URL for openai-completions.");
            if (_apiProviders is not null && _apiProviders.Get(apiName) is null)
                throw new ConfigDefinedProviderActivationException(
                    providerName,
                    $"Provider '{providerName}' uses unregistered chat API '{apiName}'.");

            registrations.AddRange(ConfiguredChatModelProjection.Project(config, providerName, providerConfig, apiName)
                .Select(model => new ModelRegistration(providerName, model)));
        }

        return registrations;
    }

    private static bool IsLegacyCanonicalCopilot(string providerName, ProviderConfig providerConfig) =>
        string.Equals(providerName, "github-copilot", StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrWhiteSpace(providerConfig.Type) &&
        string.IsNullOrWhiteSpace(providerConfig.BaseUrl);

}
