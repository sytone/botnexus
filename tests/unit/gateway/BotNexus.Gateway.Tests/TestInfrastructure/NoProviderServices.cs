using BotNexus.Agent.Providers.Core.ProviderServices;

namespace BotNexus.Gateway.Tests.TestInfrastructure;

/// <summary>
/// A provider service resolver for hosts composed without provider contributors: no provider offers
/// any service, so tool contributors take their no-binding path.
/// </summary>
internal sealed class NoProviderServices : IProviderServiceResolver
{
    public static readonly NoProviderServices Instance = new();

    private NoProviderServices()
    {
    }

    public ProviderServiceBinding? Resolve(string serviceKind, string providerInstance) => null;
}
