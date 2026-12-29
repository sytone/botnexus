using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.MicrosoftFoundry;

/// <summary>
/// Registers the deployments the operator declared for every enabled Microsoft Foundry instance.
/// Foundry has no built-in catalogue and no discovery: its models exist only because the operator
/// named them, so they are registered here, served by the Foundry Responses transport at the
/// instance's validated endpoint.
/// </summary>
/// <remarks>
/// <para>
/// The lowest precedence registers Foundry ahead of every built-in catalogue, so an unqualified
/// deployment id shared with a built-in model (for example <c>gpt-4o</c>) resolves to the operator's
/// Foundry deployment rather than to a provider the operator did not choose.
/// </para>
/// <para>
/// These registrations sit beneath the host's config-defined overlay and are not owned by it, so a
/// configuration revision the overlay rejects because of an unrelated provider leaves the Foundry
/// deployments routable. A misconfigured instance or an invalid declared capacity fails composition
/// before any Foundry model is registered.
/// </para>
/// </remarks>
public sealed class MicrosoftFoundryModelCatalogContributor : IModelCatalogContributor
{
    /// <inheritdoc />
    public int Precedence => -100;

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">An enabled Foundry instance or one of its declared models is misconfigured.</exception>
    public void RegisterCatalog(ModelCatalogContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var registrations = new List<(string Instance, LlmModel Model)>();
        foreach (var instance in MicrosoftFoundryInstances.Enabled(context.ConfiguredInstances))
        {
            var endpoint = MicrosoftFoundryInstances.ValidateInferenceEndpoint(instance).AbsoluteUri.TrimEnd('/');
            registrations.AddRange(context.ConfiguredModels.GetConfiguredModels(instance.Name)
                .Select(model => (instance.Name, model with
                {
                    Api = MicrosoftFoundryApiProviderContributor.ProviderApi,
                    Provider = instance.Name,
                    BaseUrl = endpoint,
                })));
        }

        foreach (var (instance, model) in registrations)
            context.Registry.Register(instance, model);
    }

    /// <inheritdoc />
    public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context) => [];
}
