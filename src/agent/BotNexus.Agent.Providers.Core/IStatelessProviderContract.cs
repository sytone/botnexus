namespace BotNexus.Agent.Providers.Core;

/// <summary>
/// Marks a provider contract that hosts activate without the gateway's ports, such as the CLI's model
/// picker, which composes catalogues from a container holding only the discovered contracts.
/// Implementations must be stateless and have a public parameterless constructor; discovery rejects
/// one that does not, so a constructor dependency fails at registration in every host instead of only
/// at activation in the hosts that lack the port.
/// </summary>
public interface IStatelessProviderContract : IProviderContract;