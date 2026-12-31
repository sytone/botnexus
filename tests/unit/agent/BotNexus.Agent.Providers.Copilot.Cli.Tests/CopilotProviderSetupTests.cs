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
    public async Task CopilotSetup_for_a_ghe_tenant_binds_the_host_and_offers_no_catalogue_model()
    {
        // #4789: the built-in catalogue describes github.com, so a GHE.com tenant gets no public
        // default model; the shared flow skips its model step on this flag.
        var result = await ConfigureCopilotAsync(
            (_, _) => Task.FromResult<OAuthCredentials?>(new OAuthCredentials("access", "refresh", 1700000000)),
            requestedHost: "acme.ghe.com");

        result.ShouldNotBeNull();
        result.OfferCatalogueModels.ShouldBeFalse();
        result.AdditionalSettings.ShouldBe([new KeyValuePair<string, object?>("host", "acme.ghe.com")]);
        _display.Output.ShouldContain("Skipping default model selection for a GHE.com instance");
    }

    [Fact]
    public async Task CopilotSetup_on_failure_aborts()
    {
        var result = await ConfigureCopilotAsync((_, _) => Task.FromResult<OAuthCredentials?>(null));

        result.ShouldBeNull();
        _display.Output.ShouldContain("OAuth flow failed");
    }

    [Fact]
    public async Task CopilotSetup_commits_by_saving_last_and_leaves_reporting_to_the_host()
    {
        // A failure after the save would otherwise look like a failed commit and make the host undo
        // the configuration that the saved sign-in now depends on.
        var store = new InMemoryOAuthCredentialStore();
        var setup = new CopilotProviderSetup(
            store,
            new InMemoryProviderConfiguration(),
            _display,
            requestedHost: null,
            (_, _) => Task.FromResult<OAuthCredentials?>(new OAuthCredentials("access", "refresh", 1700000000)),
            refresh: (credentials, _) => Task.FromResult(credentials));
        var session = (await setup.BeginAsync(new ProviderSetupRequest("github-copilot", "copilot-setup-home"), CancellationToken.None))
            .ShouldNotBeNull();
        var result = (await session.ConfigureAsync(CancellationToken.None)).ShouldNotBeNull();
        var beforeCommit = _display.Output;

        await session.CommitAsync(CancellationToken.None);

        (await store.ReadAsync("copilot-setup-home", "github-copilot", CancellationToken.None)).ShouldNotBeNull().Access.ShouldBe("access");
        _display.Output.ShouldBe(beforeCommit);
        result.CommitReceipt.ShouldBe("OAuth credentials saved to auth.json");
    }

    private async Task<ProviderSetupResult?> ConfigureCopilotAsync(
        Func<CopilotAuthority, CancellationToken, Task<OAuthCredentials?>> login,
        string? requestedHost = null)
    {
        var setup = new CopilotProviderSetup(
            new InMemoryOAuthCredentialStore(),
            new InMemoryProviderConfiguration(),
            _display,
            requestedHost,
            login,
            refresh: (credentials, _) => Task.FromResult(credentials));

        var session = await setup.BeginAsync(new ProviderSetupRequest("github-copilot", "copilot-setup-home"), CancellationToken.None);
        session.ShouldNotBeNull();
        return await session.ConfigureAsync(CancellationToken.None);
    }
}
