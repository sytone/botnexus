using System.Net.Http;
using BotNexus.Gateway.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BotNexus.Gateway.Tests.Api;

/// <summary>
/// #4789: gateway Copilot requests use a client that keeps the shared provider handlers but never
/// follows redirects, so a redirect from a trusted endpoint cannot replay a conversation elsewhere.
/// </summary>
[Collection("IntegrationTests")]
public sealed class CopilotProviderHttpClientTests
{
    [Fact]
    public async Task CopilotClient_SharesProviderHandlersAndRefusesRedirects()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseUrls("http://127.0.0.1:0");
            builder.ConfigureServices(services =>
            {
                foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService)).ToList())
                    services.Remove(descriptor);
            });
        });
        var handlers = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>();

        var (copilotChain, copilotPrimary) = Walk(handlers.CreateHandler(CopilotProviderHttpClient.Name));
        var (sharedChain, sharedPrimary) = Walk(handlers.CreateHandler("BotNexus"));

        copilotChain.ShouldBe(sharedChain);
        AllowsRedirect(copilotPrimary).ShouldBeFalse();
        AllowsRedirect(sharedPrimary).ShouldBeTrue();
    }

    private static bool AllowsRedirect(HttpMessageHandler primary) => primary switch
    {
        SocketsHttpHandler sockets => sockets.AllowAutoRedirect,
        HttpClientHandler client => client.AllowAutoRedirect,
        _ => throw new ShouldAssertException($"Unexpected primary handler {primary.GetType().Name}.")
    };

    // The factory wraps the configured pipeline in its own lifetime handler; only the provider
    // handlers between it and the primary handler are compared.
    private static (IReadOnlyList<string> Chain, HttpMessageHandler Primary) Walk(HttpMessageHandler handler)
    {
        var chain = new List<string>();
        while (handler is DelegatingHandler delegating && delegating.InnerHandler is { } inner)
        {
            if (delegating.GetType().Namespace?.StartsWith("BotNexus", StringComparison.Ordinal) == true)
                chain.Add(delegating.GetType().FullName ?? delegating.GetType().Name);
            handler = inner;
        }
        return (chain, handler);
    }
}
