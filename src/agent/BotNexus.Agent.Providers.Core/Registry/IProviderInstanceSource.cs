namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// The host's view of which provider instances the operator configured. Providers read their own
/// instances through this port so the host never has to know which provider is asking, and a new
/// provider needs no host change to see its configuration.
/// </summary>
public interface IProviderInstanceSource
{
    /// <summary>
    /// Returns every configured provider instance, in configuration order. Implementations read the
    /// current configuration on every call, so callers that hold the source see later reloads.
    /// </summary>
    IReadOnlyList<ConfiguredProviderInstance> GetConfiguredProviderInstances();
}
