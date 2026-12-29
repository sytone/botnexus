namespace BotNexus.Agent.Providers.Core;

/// <summary>
/// Marks an interface as a provider contract: a small, role-shaped question a provider package
/// answers for the host. Hosts discover every public implementation of every interface that derives
/// from this marker in the provider package assemblies (and in extension load contexts) and register
/// it as a singleton, so adding a contract or a provider never edits host composition.
/// </summary>
/// <remarks>
/// Derive a contract from this marker; never implement the marker directly. The container activates
/// each implementation, so it may take provider-neutral host ports (configuration sources, loggers,
/// HTTP client factories) through its constructor; it must never need provider-specific host wiring.
/// A contract that hosts activate without those ports derives from <see cref="IStatelessProviderContract"/>.
/// </remarks>
public interface IProviderContract;
