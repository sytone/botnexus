using BotNexus.Agent.Providers.Anthropic;
using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.OpenAI;

namespace BotNexus.Gateway.Tests.Helpers;

/// <summary>
/// Registers the canonical Copilot catalogue with its legacy alias, then the direct Anthropic and direct OpenAI static catalogues, in that
/// order, from their owning provider packages. Tests that only need the shipped catalogues (not the
/// full DI-composed registry) use this instead of reproducing the three calls each time (#5286).
/// </summary>
internal static class ShippedModelCatalogs
{
    public static void Register(ModelRegistry registry, Func<string, string?>? endpointResolver = null)
    {
        registry.ReplaceProviderAliases(new CopilotModelCatalogContributor().GetProviderAliases([]));
        CopilotModelCatalog.RegisterInstance(registry, CopilotProviderInstances.Canonical, endpointResolver);
        AnthropicModelCatalog.Register(registry);
        OpenAIModelCatalog.Register(registry);
    }
}
