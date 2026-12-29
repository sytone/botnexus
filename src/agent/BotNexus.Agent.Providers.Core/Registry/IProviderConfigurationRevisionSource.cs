namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// Captures the host's provider configuration as one consistent revision. Use it when a single
/// operation reads both the instances and the models declared for them; use
/// <see cref="IProviderInstanceSource"/> when only the instances are needed.
/// </summary>
public interface IProviderConfigurationRevisionSource
{
    /// <summary>
    /// Reads the current configuration once and returns its instances and declared models. The
    /// result never observes a later reload.
    /// </summary>
    ProviderConfigurationRevision Capture();
}