namespace BotNexus.Agent.Providers.Core.Composition;

/// <summary>
/// Creates the host-configured HTTP clients providers send their traffic through. The host owns
/// handler lifetimes and the provider handler pipeline; providers only name the client they need.
/// </summary>
public interface IProviderHttpClientFactory
{
    /// <summary>
    /// The name of the host's shared provider client, used by every provider that registers no
    /// client of its own.
    /// </summary>
    public const string DefaultClientName = "BotNexus";

    /// <summary>
    /// Creates a client for <paramref name="name"/>: <see cref="DefaultClientName"/> or a name a
    /// provider registered through <see cref="IProviderModuleBuilder.AddProviderHttpClient"/>.
    /// Callers may hold the returned client for the host's lifetime.
    /// </summary>
    /// <param name="name">The client name.</param>
    HttpClient CreateClient(string name);
}
