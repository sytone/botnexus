using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Tests.TestInfrastructure;

/// <summary>
/// An auxiliary model boundary for hosts composed without provider tenant boundaries: no instance is
/// tenant-bound, so every provider stays eligible. Tests that supply an auth manager for credentials,
/// but are not about tenancy, pass this to satisfy the boundary requirement.
/// </summary>
internal static class UnboundAuxiliaryModelBoundary
{
    public static readonly AuxiliaryModelBoundary Instance =
        new(new NoInstances(), [], NullLogger<AuxiliaryModelBoundary>.Instance);

    private sealed class NoInstances : IProviderInstanceSource
    {
        public IReadOnlyList<ConfiguredProviderInstance> GetConfiguredProviderInstances() => [];
    }
}
