using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Agent.Providers.Core.Cli.Testing;
using Shouldly;

namespace BotNexus.Agent.Providers.Anthropic.Cli.Tests;

/// <summary>#5288: how Anthropic is offered in <c>botnexus provider setup</c>.</summary>
public sealed class AnthropicProviderSetupTests
{
    [Fact]
    public void Setup_is_offered_under_the_anthropic_key()
    {
        var setup = new AnthropicProviderSetup(new ScriptedProviderCliDisplay());

        setup.ProviderKey.ShouldBe("anthropic");
        setup.DisplayName.ShouldBe("Anthropic (API key required)");
        setup.Order.ShouldBe(30);
    }

    [Fact]
    public async Task Setup_returns_the_entered_api_key_and_offers_the_catalogue()
    {
        var display = new ScriptedProviderCliDisplay("sk-entered");
        var session = await new AnthropicProviderSetup(display)
            .BeginAsync(new ProviderSetupRequest("anthropic", "anthropic-setup-home"), CancellationToken.None);

        var result = await session.ShouldNotBeNull().ConfigureAsync(CancellationToken.None);

        result.ShouldNotBeNull();
        result.ApiKey.ShouldBe("sk-entered");
        result.BaseUrl.ShouldBeNull();
        result.Api.ShouldBeNull();
        result.OfferCatalogueModels.ShouldBeTrue();
        display.Output.ShouldContain("Enter your API key:");
        display.Output.ShouldNotContain("sk-entered");
    }
}
