using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Keeps the live model registry's provider-key aliases in step with configuration. Provider
/// packages claim aliases as a function of the configured instances, so a reload that gives an
/// alias key to another provider (or hands it back) must change which models that key reaches;
/// without this the aliases chosen at startup would keep routing a reassigned key's model lookups to
/// the provider that no longer owns it.
/// </summary>
public sealed class ProviderAliasRegistryReconciler : IHostedService, IDisposable
{
    private readonly IOptionsMonitor<PlatformConfig> _config;
    private readonly IProviderInstanceSource _instances;
    private readonly ModelCatalogComposer _composer;
    private readonly ModelRegistry _registry;
    private readonly ILogger<ProviderAliasRegistryReconciler> _logger;
    private readonly object _reconcileLock = new();
    private long _reconcileGeneration;
    private IDisposable? _subscription;

    /// <summary>Creates the reconciler over the host's single configuration and registry.</summary>
    /// <param name="config">Raises the reloads the aliases follow.</param>
    /// <param name="instances">Projects the current configuration into provider instances.</param>
    /// <param name="composer">Collects every provider package's alias claims.</param>
    /// <param name="registry">The live registry whose aliases are replaced.</param>
    /// <param name="logger">Reports a reconciliation that failed and cleared the aliases.</param>
    public ProviderAliasRegistryReconciler(
        IOptionsMonitor<PlatformConfig> config,
        IProviderInstanceSource instances,
        ModelCatalogComposer composer,
        ModelRegistry registry,
        ILogger<ProviderAliasRegistryReconciler> logger)
    {
        _logger = logger;
        _config = config;
        _instances = instances;
        _composer = composer;
        _registry = registry;
    }

    /// <summary>Applies the current aliases and follows every later reload.</summary>
    /// <param name="cancellationToken">Cancels startup.</param>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _subscription ??= _config.OnChange((_, _) => ReconcileCurrent());
        ReconcileCurrent();
        return Task.CompletedTask;
    }

    /// <summary>Stops following reloads; the last applied aliases stay in place.</summary>
    /// <param name="cancellationToken">Cancels shutdown.</param>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Releases the reload subscription.</summary>
    public void Dispose()
    {
        _subscription?.Dispose();
        _subscription = null;
    }

    private void ReconcileCurrent()
    {
        lock (_reconcileLock)
        {
            // Notifications can arrive late or overlap startup, and the instance read can itself
            // raise a nested notification that re-enters this lock with a newer snapshot. Only the
            // newest reconciliation writes, so an older callback never restores stale aliases.
            var generation = ++_reconcileGeneration;
            try
            {
                var configured = _instances.GetConfiguredProviderInstances();
                if (generation == _reconcileGeneration)
                    _composer.ApplyProviderAliases(_registry, configured);
            }
            catch (Exception ex)
            {
                // Provider packages compute the aliases; a faulty one must not break the reload for
                // every later listener. The reload may have given an alias key to another provider,
                // so the previous aliases cannot be trusted either: every key falls back to its own
                // models until a later reload reconciles.
                if (generation == _reconcileGeneration)
                    _registry.ReplaceProviderAliases(new Dictionary<string, string>());
                _logger.LogError(ex, "Failed to reconcile provider aliases; cleared them until the next reload.");
            }
        }
    }
}
