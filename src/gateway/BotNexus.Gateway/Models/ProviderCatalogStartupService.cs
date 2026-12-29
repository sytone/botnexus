using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Hosting;

namespace BotNexus.Gateway.Models;

/// <summary>
/// Composes the provider model catalogue while the host is starting, before any hosted service or
/// the web server starts. Running in <see cref="IHostedLifecycleService.StartingAsync"/> keeps the
/// ordering the gateway relies on: every provider's static catalogue and live discovery are in the
/// <see cref="ModelRegistry"/> before the config-defined reconciler overlays operator models on top
/// and before the first request can resolve a model, without blocking a DI factory on discovery.
/// </summary>
public sealed class ProviderCatalogStartupService : IHostedLifecycleService
{
    private readonly ProviderModelCatalogComposition _composition;
    private readonly ModelRegistry _models;

    /// <summary>Creates the startup step over the gateway's catalogue composition.</summary>
    /// <param name="composition">Runs every provider's catalogue and discovery.</param>
    /// <param name="models">The registry the gateway serves models from.</param>
    public ProviderCatalogStartupService(
        ProviderModelCatalogComposition composition,
        ModelRegistry models)
    {
        ArgumentNullException.ThrowIfNull(composition);
        ArgumentNullException.ThrowIfNull(models);
        _composition = composition;
        _models = models;
    }

    /// <inheritdoc />
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        // #5286: every provider package contributes its own catalogue and discovery; contributors
        // run in ascending precedence, which also decides which provider an unqualified model id
        // resolves to (ModelRegistry.FindModel). Discovery is best-effort and overlays the static
        // catalogues.
        await _composition.ComposeAsync(_models, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
