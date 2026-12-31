using BotNexus.Gateway.Configuration;

namespace BotNexus.Gateway.Configuration.Integration.Tests;

/// <summary>
/// The provider configuration rules of a host with no provider packages deployed. Every
/// provider-specific binding (such as an authority host) is refused, so a test that writes
/// configuration still runs the full rule set instead of skipping it.
/// </summary>
internal static class NoProviderAuthRules
{
    public static ProviderAuthConfigurationValidator Validator() => new(new ProviderAuthPolicyResolver([]));
}
