using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Cli.Commands.Provider;
using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Cli.Tests.Commands.Provider;

/// <summary>
/// The CLI composes provider contributors but not the gateway's provider runtime: a provider
/// module's HTTP pipeline would otherwise become the container's unnamed <see cref="HttpClient"/>,
/// which DI then injects into CLI commands and the gateway status probe in place of their own
/// clients (retrying mutating requests and replacing the probe's short timeout).
/// </summary>
public sealed class ProviderCliServiceCollectionExtensionsTests
{
    [Fact]
    public void AddProviderCli_RegistersNoProviderHttpPipelineOrUnnamedHttpClient()
    {
        var services = new ServiceCollection().AddProviderCli();

        services.ShouldNotContain(d => d.ServiceType == typeof(HttpClient));
        services.ShouldNotContain(d => d.ServiceType == typeof(IProviderHttpClientFactory));
        services.ShouldNotContain(d => d.ServiceType == typeof(IHttpClientFactory));
    }
}
