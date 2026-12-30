using BotNexus.Agent.Providers.Core.RateLimits;
using BotNexus.Gateway.Extensions;
using BotNexus.Gateway.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Tests.Helpers;

/// <summary>
/// The provider contracts shipped by the provider packages next to the test assembly, discovered
/// exactly as the host discovers them, so tests exercise the real host claims and header dialects
/// rather than a hand-maintained copy.
/// </summary>
internal static class ShippedProviderContracts
{
    private static readonly Lazy<ServiceProvider> Services = new(() =>
        new ServiceCollection().AddProviderContributors().BuildServiceProvider());

    public static ProviderHostResolver HostResolver { get; } =
        new(Services.Value.GetServices<IProviderHostClaim>());

    public static RateLimitHeaderReader RateLimitHeaders { get; } =
        new(Services.Value.GetServices<IRateLimitHeaderDialect>());

    public static ProviderRateLimitHandler RateLimitHandler(IProviderUsageStore store, HttpMessageHandler innerHandler) =>
        new(store, HostResolver, RateLimitHeaders, NullLogger<ProviderRateLimitHandler>.Instance)
        {
            InnerHandler = innerHandler,
        };
}
