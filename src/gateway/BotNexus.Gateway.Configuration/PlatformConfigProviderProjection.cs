using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Gateway.Configuration;

// The single projection of a provider declaration, shared by the instance and authentication sources so
// a provider sees the same instance shape whichever port it reads.
internal static class PlatformConfigProviderProjection
{
    public static ConfiguredProviderInstance ToInstance(KeyValuePair<string, ProviderConfig> declaration)
        => declaration.Value.ToConfiguredProviderInstance(declaration.Key);
}