namespace BotNexus.Agent.Providers.Core;

/// <summary>
/// Marks an interface as a provider contract: a small, role-shaped question a provider package
/// answers for the host. Hosts discover every public parameterless implementation of every interface
/// that derives from this marker in the provider package assemblies (and in extension load contexts)
/// and register it as a singleton, so adding a contract or a provider never edits host composition.
/// </summary>
/// <remarks>
/// Derive a contract from this marker; never implement the marker directly. Implementations must be
/// stateless and have a public parameterless constructor so hosts can activate them without
/// provider-specific wiring.
/// </remarks>
public interface IProviderContract;
