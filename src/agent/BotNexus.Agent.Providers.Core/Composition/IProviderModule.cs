namespace BotNexus.Agent.Providers.Core.Composition;

/// <summary>
/// A provider package's service registrations. Hosts discover every implementation shipped with a
/// provider package and run it once while building their container, so a provider that needs its
/// own services (a dedicated HTTP client, shared state between its transports and its account
/// usage source) registers them itself instead of the host naming them.
/// </summary>
/// <remarks>
/// Implementations must be stateless and have a public parameterless constructor so hosts can
/// activate them before the container exists. Providers whose only contribution is an
/// <see cref="IApiProviderContributor"/> or a catalogue need no module: hosts discover those
/// contracts directly.
/// </remarks>
public interface IProviderModule
{
    /// <summary>Adds the provider's services to the host container.</summary>
    /// <param name="builder">The host's provider registration surface.</param>
    void ConfigureServices(IProviderModuleBuilder builder);
}
