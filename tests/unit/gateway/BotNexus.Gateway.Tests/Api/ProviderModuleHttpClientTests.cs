using System.Net.Http;
using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Gateway.Api;
using BotNexus.Gateway.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BotNexus.Gateway.Tests.Api;

/// <summary>
/// #4789: the Copilot provider module registers a client that keeps the shared provider handlers but never
/// follows redirects, so a redirect from a trusted endpoint cannot replay a conversation elsewhere.
/// </summary>
[Collection("IntegrationTests")]
public sealed class ProviderModuleHttpClientTests
{
    [Fact]
    public async Task CopilotClient_SharesProviderHandlersAndRefusesRedirects()
    {
        await using var factory = CreateFactory();
        var handlers = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>();

        var (copilotChain, copilotPrimary) = Walk(handlers.CreateHandler(CopilotHttpClient.Name));
        var (sharedChain, sharedPrimary) = Walk(handlers.CreateHandler(IProviderHttpClientFactory.DefaultClientName));

        copilotChain.ShouldBe(sharedChain);
        AllowsRedirect(copilotPrimary).ShouldBeFalse();
        AllowsRedirect(sharedPrimary).ShouldBeTrue();
    }

    [Fact]
    public async Task CopilotDiscoveryClient_UsedByPortalQuota_RefusesRedirects()
    {
        await using var factory = CreateFactory();
        var handlers = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>();

        // AddHttpClient<T>() names the typed client after the type's short name.
        var (_, primary) = Walk(handlers.CreateHandler(nameof(BotNexus.Agent.Providers.Copilot.Discovery.CopilotDiscoveryClient)));

        AllowsRedirect(primary).ShouldBeFalse();
    }

    [Fact]
    public async Task CopilotModels_RegisterBeforeOtherProviders_SoUnqualifiedLookupsStayOnCopilot()
    {
        await using var factory = CreateFactory();
        var models = factory.Services.GetRequiredService<BotNexus.Agent.Providers.Core.Registry.ModelRegistry>();

        var providers = models.GetProviders().ToList();
        providers.IndexOf("github-copilot").ShouldBeGreaterThanOrEqualTo(0);
        providers.IndexOf("github-copilot").ShouldBeLessThan(providers.IndexOf("openai"));
        providers.First(provider => models.GetModel(provider, "gpt-4.1") is not null).ShouldBe("github-copilot");
    }

    private static WebApplicationFactory<Program> CreateFactory()
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseUrls("http://127.0.0.1:0");
            builder.ConfigureServices(services =>
            {
                // The provider catalogue is composed by a hosted service, so it is the one kept.
                foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService)
                    && d.ImplementationType != typeof(ProviderCatalogStartupService)).ToList())
                    services.Remove(descriptor);
            });
        });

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
