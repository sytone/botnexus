using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.IntegrationMock;

/// <summary>
/// Contributes the deterministic transport that integration tests and demos drive conversations with.
/// </summary>
public sealed class IntegrationMockApiProviderContributor : IApiProviderContributor
{
    /// <inheritdoc />
    public IReadOnlyList<IApiProvider> CreateApiProviders() => [new IntegrationMockProvider()];
}
