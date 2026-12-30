using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Agent.Providers.Core.Composition;

/// <summary>
/// The registration surface a host hands to each <see cref="IProviderModule"/>. It exposes the
/// container plus the host-owned capabilities a provider cannot build for itself, such as an HTTP
/// client carrying the host's diagnostics, retry, logging and usage handlers.
/// </summary>
public interface IProviderModuleBuilder
{
    /// <summary>The host container the provider adds its services to.</summary>
    IServiceCollection Services { get; }

    /// <summary>
    /// Registers a named HTTP client that carries the host's provider handler pipeline, so the
    /// provider's traffic is diagnosed, retried, logged and metered exactly like every other
    /// provider's. Resolve it later through <see cref="IProviderHttpClientFactory"/>.
    /// </summary>
    /// <param name="name">The client name; owned by the provider package.</param>
    /// <param name="options">The client's timeout and optional primary handler.</param>
    IProviderModuleBuilder AddProviderHttpClient(string name, ProviderHttpClientOptions options);
}
