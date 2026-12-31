using System.Net.Http;
using BotNexus.Agent.Providers.Core.Resilience;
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NamedClient_RechecksLifetimeAfterInnerHandlers_BeforeTransport(bool expire)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddProviderHttpPipeline();
        using var transport = new RecordingTransport();
        services.AddProviderHttpClient("dispatch", new ProviderHttpClientOptions { PrimaryHandlerFactory = () => transport });
        var live = true;
        services.AddHttpClient("dispatch").AddHttpMessageHandler(() => new BeforeDispatch(() => live = !expire));
        using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("dispatch");
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/");
        request.Options.Set(TransientHttpRetryHandler.ValidateAttempt, () =>
        {
            if (!live) throw new InvalidOperationException("Lifetime ended");
        });

        if (expire)
        {
            var error = await Should.ThrowAsync<InvalidOperationException>(() => client.SendAsync(request));
            error.Message.ShouldBe("Lifetime ended");
            transport.Sends.ShouldBe(0);
        }
        else
        {
            using var response = await client.SendAsync(request);
            transport.Sends.ShouldBe(1);
        }
    }

    private sealed class BeforeDispatch(Action update) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            update();
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class RecordingTransport : HttpMessageHandler
    {
        public int Sends { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }
}
