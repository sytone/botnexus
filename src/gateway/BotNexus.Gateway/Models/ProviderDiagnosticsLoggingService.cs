using BotNexus.Agent.Providers.Core.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BotNexus.Gateway.Models;

/// <summary>
/// Hands the host logger factory to the static provider helpers that have no injected logger
/// (#2485), for exactly the lifetime of the host. It is registered before
/// <see cref="ProviderCatalogStartupService"/>, so catalogue composition can already report through
/// it, and it releases the factory once the host has stopped, or when the host is disposed without a
/// successful stop (a failed or cancelled startup), so a disposed factory never stays ambient for
/// code that outlives the host.
/// </summary>
public sealed class ProviderDiagnosticsLoggingService : IHostedLifecycleService, IDisposable
{
    private readonly ILoggerFactory _loggerFactory;

    /// <summary>Creates the service over the host logger factory.</summary>
    /// <param name="loggerFactory">The factory the static provider helpers log through.</param>
    public ProviderDiagnosticsLoggingService(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _loggerFactory = loggerFactory;
    }

    /// <inheritdoc />
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        ProviderDiagnostics.LoggerFactory = _loggerFactory;
        return Task.CompletedTask;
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
    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        ProviderDiagnostics.ReleaseLoggerFactory(_loggerFactory);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Releases the factory when the container is disposed, which covers a host whose startup failed
    /// or was cancelled and therefore never reached <see cref="StoppedAsync"/>.
    /// </summary>
    public void Dispose() => ProviderDiagnostics.ReleaseLoggerFactory(_loggerFactory);
}
