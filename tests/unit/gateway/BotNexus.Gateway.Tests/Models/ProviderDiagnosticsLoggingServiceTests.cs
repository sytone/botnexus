using BotNexus.Agent.Providers.Core.Diagnostics;
using BotNexus.Gateway.Models;
using BotNexus.Gateway.Tests.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Tests.Models;

[Collection(ProviderDiagnosticsCollection.Name)]
public sealed class ProviderDiagnosticsLoggingServiceTests : IDisposable
{
    private readonly ILoggerFactory _previous = ProviderDiagnostics.LoggerFactory;

    public void Dispose() => ProviderDiagnostics.LoggerFactory = _previous;

    [Fact]
    public async Task HostLifetime_HandsTheHostFactoryToProviderHelpers_AndReleasesItOnStop()
    {
        using var factory = new LoggerFactory();
        var service = new ProviderDiagnosticsLoggingService(factory);

        await service.StartingAsync(CancellationToken.None);
        ProviderDiagnostics.LoggerFactory.ShouldBeSameAs(factory);

        await service.StoppedAsync(CancellationToken.None);
        ProviderDiagnostics.LoggerFactory.ShouldBeSameAs(NullLoggerFactory.Instance);
    }

    [Fact]
    public async Task Stopped_LeavesAFactoryAnotherHostInstalled()
    {
        using var ours = new LoggerFactory();
        using var theirs = new LoggerFactory();
        var service = new ProviderDiagnosticsLoggingService(ours);
        await service.StartingAsync(CancellationToken.None);
        ProviderDiagnostics.LoggerFactory = theirs;

        await service.StoppedAsync(CancellationToken.None);

        ProviderDiagnostics.LoggerFactory.ShouldBeSameAs(theirs);
    }
}
