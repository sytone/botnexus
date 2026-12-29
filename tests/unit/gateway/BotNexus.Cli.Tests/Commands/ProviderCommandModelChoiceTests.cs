using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Cli.Commands.Provider;
using BotNexus.Gateway.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Cli.Tests.Commands;

/// <summary>
/// The provider wizard offers default-model choices for an instance that is not saved yet. They
/// must come from that instance's own provider, whatever the instance is called.
/// </summary>
public sealed class ProviderCommandModelChoiceTests
{
    private static IReadOnlyList<string> ChoiceIds(string providerName, string? providerType)
    {
        using var services = new ServiceCollection().AddProviderContributors().BuildServiceProvider();
        return ProviderSetupWizard.ModelChoicesForNewInstance(
                services.GetRequiredService<ModelCatalogComposer>(), providerName, providerType)
            .Select(m => m.Id)
            .ToList();
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    [InlineData("github-models")]
    public void ACopilotInstanceNamedLikeAnotherProvider_OffersOnlyTheCopilotCatalogue(string instanceName)
    {
        var copilotChoices = ChoiceIds("copilot-work", "github-copilot");

        copilotChoices.ShouldNotBeEmpty();
        ChoiceIds(instanceName, "github-copilot").ShouldBe(copilotChoices);
    }

    [Fact]
    public void AnInstanceWithoutItsOwnCatalogue_OffersTheCanonicalProviderCatalogue()
    {
        using var services = new ServiceCollection().AddProviderContributors().BuildServiceProvider();
        var canonical = new ModelRegistry();
        services.GetRequiredService<ModelCatalogComposer>()
            .RegisterCatalogs(new ModelCatalogContext(canonical, [], new NoEndpoints()));

        ChoiceIds("anthropic", "anthropic").ShouldBe(canonical.GetModels("anthropic").Select(m => m.Id));
        ChoiceIds("copilot", providerType: null).ShouldBe(canonical.GetModels("github-copilot").Select(m => m.Id));
    }

    private sealed class NoEndpoints : IProviderEndpointResolver
    {
        public string? GetApiEndpoint(string providerInstance) => null;
    }
}
