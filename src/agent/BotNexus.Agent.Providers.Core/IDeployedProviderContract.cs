namespace BotNexus.Agent.Providers.Core;

/// <summary>
/// Marks a provider contract that only the provider packages deployed with the host may implement.
/// Such a contract is consulted before extensions load (for example to validate configuration
/// writes and reloads), so an extension-supplied implementation would make the running gateway
/// disagree with those earlier checks; hosts therefore skip it in extension load contexts.
/// Because hosts activate it before their container exists, an implementation must have a public
/// parameterless constructor; discovery rejects one that does not.
/// </summary>
/// <remarks>Derive a contract from this marker instead of <see cref="IProviderContract"/>; never implement it directly.</remarks>
public interface IDeployedProviderContract : IProviderContract;
