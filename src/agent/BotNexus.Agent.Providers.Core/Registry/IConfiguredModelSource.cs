using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// The chat models an operator declared for a provider instance, projected by the host from its own
/// configuration. A provider whose models exist only because the operator declared them (a
/// deployment-based service, for example) registers them in its static catalogue through this port,
/// so they precede the built-in catalogues and survive a later rejected configuration overlay.
/// </summary>
public interface IConfiguredModelSource
{
    /// <summary>
    /// Returns every chat model declared for <paramref name="instanceName"/> (its configured model list
    /// and the models agents select from it), with the declared capabilities and capacities, or an
    /// empty list when the instance declares none. The models carry the operator's chat API and base
    /// URL; a provider stamps its own transport values on them.
    /// </summary>
    /// <param name="instanceName">The provider-instance key.</param>
    /// <exception cref="InvalidOperationException">A declared model capacity is invalid.</exception>
    IReadOnlyList<LlmModel> GetConfiguredModels(string instanceName);
}
