using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Core.Authentication;

/// <summary>
/// The provider instance an authentication decision is about: the key the caller asked for and the
/// configuration the host selected for it (which may be configured under an equivalent key).
/// </summary>
/// <param name="Key">The provider-instance key the caller asked for.</param>
/// <param name="Configuration">The instance's configuration, or <c>null</c> when none is configured.</param>
public sealed record ProviderAuthInstance(string Key, ConfiguredProviderInstance? Configuration)
{
    /// <summary>
    /// The declared provider type. Without one the instance is identified by the name it is
    /// configured under (which an alias may have selected), and only then by the requested key, so
    /// an alias can never bypass the owner of the configuration it resolved to.
    /// </summary>
    public string ProviderType => Configuration?.Type ?? Configuration?.Name ?? Key;
}
