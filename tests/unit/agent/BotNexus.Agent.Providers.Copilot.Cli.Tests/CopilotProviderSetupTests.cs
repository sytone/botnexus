using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Agent.Providers.Core.Cli.Testing;
using Shouldly;

namespace BotNexus.Agent.Providers.Copilot.Cli.Tests;

/// <summary>The Copilot setup's result as the shared setup flow receives it.</summary>
public sealed class CopilotProviderSetupTests
{
    private readonly ScriptedProviderCliDisplay _display = new();

    [Fact]
    public async Task CopilotSetup_on_success_offers_catalogue_models_without_local_endpoint_settings()
    {
        // Regression: the OAuth path used to fall through into the Ollama setup, which overwrote
        // baseUrl/api with local Ollama values. A Copilot sign-in must yield only its auth
        // reference and go straight to model selection.
        var result = await ConfigureCopilotAsync(
            (_, _) => Task.FromResult<OAuthCredentials?>(new OAuthCredentials("access", "refresh", 1700000000)));

        result.ShouldNotBeNull();
        result.ApiKey.ShouldBe("auth:github-copilot");
        result.BaseUrl.ShouldBeNull();
        result.Api.ShouldBeNull();
        result.OfferCatalogueModels.ShouldBeTrue();
    }

    [Fact]
    public async Task CopilotSetup_on_failure_aborts()
    {
        var result = await ConfigureCopilotAsync((_, _) => Task.FromResult<OAuthCredentials?>(null));

        result.ShouldBeNull();
        _display.Output.ShouldContain("OAuth flow failed");
    }

    private async Task<ProviderSetupResult?> ConfigureCopilotAsync(
        Func<CopilotAuthority, CancellationToken, Task<OAuthCredentials?>> login)
    {
        var setup = new CopilotProviderSetup(
            new InMemoryOAuthCredentialStore(),
            new InMemoryProviderConfiguration(),
            _display,
            requestedHost: null,
            login,
            refresh: (credentials, _) => Task.FromResult(credentials));

        var session = await setup.BeginAsync(new ProviderSetupRequest("github-copilot", "copilot-setup-home"), CancellationToken.None);
        session.ShouldNotBeNull();
        return await session.ConfigureAsync(CancellationToken.None);
    }
}
