namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// What a <see cref="IModelCatalogContributor"/> needs to register its static catalogue. Kept to
/// provider-neutral inputs so the host never has to know which provider is asking.
/// </summary>
/// <param name="Registry">The registry to populate.</param>
/// <param name="ConfiguredInstances">Every provider instance the operator configured, in configuration order.</param>
/// <param name="Endpoints">
/// Resolves each instance's effective API endpoint override; <c>null</c> means the provider's
/// default applies.
/// </param>
public sealed record ModelCatalogContext(
    ModelRegistry Registry,
    IReadOnlyList<ConfiguredProviderInstance> ConfiguredInstances,
    IProviderEndpointResolver Endpoints)
{
    /// <summary>
    /// The chat models the operator declared per instance. Hosts that compose only the built-in
    /// catalogues (the CLI's model picker, for example) leave the default, which declares none.
    /// </summary>
    public IConfiguredModelSource ConfiguredModels { get; init; } = NoConfiguredModels.Instance;

    private sealed class NoConfiguredModels : IConfiguredModelSource
    {
        public static readonly NoConfiguredModels Instance = new();

        public IReadOnlyList<Models.LlmModel> GetConfiguredModels(string instanceName) => [];
    }
}
