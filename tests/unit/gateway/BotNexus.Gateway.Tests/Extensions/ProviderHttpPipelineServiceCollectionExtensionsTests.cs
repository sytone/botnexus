using System.Net.Http;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Gateway.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Gateway.Tests.Extensions;

public sealed class ProviderHttpPipelineServiceCollectionExtensionsTests
{
    [Fact]
    public void DirectHttpClientConsumers_GetTheSharedProviderClient_NotTheFrameworkDefault()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddProviderHttpPipeline();
        using var provider = services.BuildServiceProvider();

        var client = provider.GetRequiredService<HttpClient>();

        client.Timeout.ShouldBe(new ProviderHttpClientOptions().Timeout);
        provider.GetRequiredService<HttpClient>().ShouldBeSameAs(client);
        services.Count(d => d.ServiceType == typeof(HttpClient)).ShouldBe(1);
    }
}
