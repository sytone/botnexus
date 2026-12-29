namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// Captures the host's provider configuration as one consistent revision. Startup composition reads
/// the revision the host captured once and registered as a singleton; use
/// <see cref="IProviderInstanceSource"/> when only the live instances are needed.
/// </summary>
public interface IProviderConfigurationRevisionSource
{
    /// <summary>
    /// Reads the current configuration once and returns its instances, declared models and
    /// authentication. The result never observes a later reload.
    /// </summary>
    ProviderConfigurationRevision Capture();
}