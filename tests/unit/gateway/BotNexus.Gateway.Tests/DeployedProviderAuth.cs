using BotNexus.Agent.Providers.Core.Authentication;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Extensions;

namespace BotNexus.Gateway.Tests;

/// <summary>
/// The provider configuration rules of every provider package the gateway ships with, composed the
/// way the gateway <c>Program</c> composes them, for tests that register platform configuration.
/// </summary>
internal static class DeployedProviderAuth
{
    public static ProviderAuthConfigurationValidator Validator()
        => new(new ProviderAuthPolicyResolver(
            ProviderContributorServiceCollectionExtensions.CreateDeployedContracts<IProviderAuthContributor>()));
}
