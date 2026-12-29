using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Agent.Providers.Core.Cli.Testing;
using Shouldly;

namespace BotNexus.Agent.Providers.Copilot.Cli.Tests;

public sealed class CopilotCredentialResolverTests
{
    private const string Home = "copilot-resolver-home";
    private readonly InMemoryOAuthCredentialStore _store = new();
    private readonly InMemoryProviderConfiguration _configuration = new();

    [Fact]
    public async Task LoadAsync_NamedInstance_ReadsOnlySelectedEntry()
    {
        _store
            .Seed("github-copilot", Entry("default-refresh", "default-access", "https://api.individual.githubcopilot.com"))
            .Seed("copilot-work", Entry("work-refresh", "work-access", "https://api.enterprise.githubcopilot.com"));
        ConfigureProvider("copilot-work", "github-copilot");

        var auth = await Resolver().LoadAsync(Home, "copilot-work", CancellationToken.None);

        auth.ShouldNotBeNull();
        auth.GitHubToken.ShouldBe("work-refresh");
        auth.CopilotSessionToken.ShouldBe("work-access");
        auth.ApiEndpoint.ShouldBe("https://api.enterprise.githubcopilot.com");
    }

    [Fact]
    public async Task LoadAsync_CopilotAlias_UsesCanonicalDefaultEntry()
    {
        _store
            .Seed("github-copilot", Entry("default-refresh", "default-access", "https://api.individual.githubcopilot.com"))
            .Seed("copilot", Entry("wrong-refresh", "wrong-access", "https://api.enterprise.githubcopilot.com"));

        var auth = await Resolver().LoadAsync(Home, "copilot", CancellationToken.None);

        auth.ShouldNotBeNull();
        auth.GitHubToken.ShouldBe("default-refresh");
        auth.CopilotSessionToken.ShouldBe("default-access");
    }

    [Fact]
    public async Task LoadAsync_NamedInstance_RequiresConfiguredCopilotProviderType()
    {
        _store.Seed("work-account", Entry("work-refresh", "work-access", "https://api.enterprise.githubcopilot.com"));
        ConfigureProvider("work-account", "openai");

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            () => Resolver().LoadAsync(Home, "work-account", CancellationToken.None));

        exception.Message.ShouldContain("work-account");
        exception.Message.ShouldContain("github-copilot");
        exception.Message.ShouldNotContain("work-refresh");
        exception.Message.ShouldNotContain("work-access");
    }

    [Fact]
    public async Task LoadAsync_NamedInstance_AcceptsConfiguredCopilotProviderType()
    {
        _store.Seed("copilot-work", Entry("work-refresh", "work-access", "https://api.enterprise.githubcopilot.com"));
        ConfigureProvider("copilot-work", "github-copilot");

        var auth = await Resolver().LoadAsync(Home, "copilot-work", CancellationToken.None);

        auth.ShouldNotBeNull();
        auth.GitHubToken.ShouldBe("work-refresh");
        auth.CopilotSessionToken.ShouldBe("work-access");
    }

    [Fact]
    public async Task LoadAsync_CopilotShorthandOwnedByAnotherProvider_RefusesItInsteadOfTheCanonicalSignIn()
    {
        _store.Seed("github-copilot", Entry("default-refresh", "default-access", "https://api.individual.githubcopilot.com"));
        ConfigureProvider("copilot", "openai");

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            () => Resolver().LoadAsync(Home, "copilot", CancellationToken.None));

        exception.Message.ShouldContain("'copilot'");
        exception.Message.ShouldNotContain("default-refresh");
    }

    [Fact]
    public async Task LoadAsync_RefreshOvertakenByAConcurrentSignIn_KeepsAndUsesTheNewerSignIn()
    {
        var stale = Entry("stale-refresh", "stale-access", "https://api.individual.githubcopilot.com") with { ExpiresUnixMs = 1 };
        var concurrent = Entry("login-refresh", "login-access", "https://api.individual.githubcopilot.com");
        _store.Seed("github-copilot", stale);
        var resolver = new CopilotCredentialResolver(_store, _configuration, (credentials, _) =>
        {
            _store.Seed("github-copilot", concurrent);
            return Task.FromResult(credentials with { AccessToken = "refreshed-access", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() });
        });

        var auth = await resolver.LoadAsync(Home, "github-copilot", CancellationToken.None);

        // The refreshed session belongs to the replaced sign-in, so the newer sign-in is the one used.
        var resolved = auth.ShouldNotBeNull();
        resolved.CopilotSessionToken.ShouldBe("login-access");
        resolved.GitHubToken.ShouldBe("login-refresh");
        _store.Entries["github-copilot"].ShouldBe(concurrent);
    }

    [Fact]
    public async Task LoadAsync_InstanceRehostedDuringTheRefresh_RefusesTheRefreshedSignIn()
    {
        _store.Seed("github-copilot", Entry("stale-refresh", "stale-access", "https://api.individual.githubcopilot.com") with { ExpiresUnixMs = 1 });
        ConfigureProvider("github-copilot", "github-copilot");
        var resolver = new CopilotCredentialResolver(_store, _configuration, (credentials, _) =>
        {
            _configuration.Set("github-copilot", "host", "acme.ghe.com");
            return Task.FromResult(credentials with { AccessToken = "refreshed-access", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() });
        });

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            () => resolver.LoadAsync(Home, "github-copilot", CancellationToken.None));

        exception.Message.ShouldContain("different GitHub host");
        exception.Message.ShouldNotContain("refreshed-access");
    }

    // Every entry here is fresh, so a refresh would mean the resolver ignored the stored session.
    private CopilotCredentialResolver Resolver() => new(
        _store,
        _configuration,
        (_, _) => throw new InvalidOperationException("No refresh expected."));

    private void ConfigureProvider(string instance, string type)
        => _configuration
            .Set(instance, "type", type)
            .Set(instance, "enabled", "true")
            .Set(instance, "apiKey", $"auth:{instance}");

    private static OAuthCredentialRecord Entry(string refresh, string access, string endpoint) => new(
        "token",
        refresh,
        access,
        DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
        endpoint,
        Host: null);
}
