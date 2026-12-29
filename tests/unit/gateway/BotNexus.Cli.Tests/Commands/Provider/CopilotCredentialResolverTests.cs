using System.Text.Json;
using BotNexus.Agent.Providers.Copilot.Cli;
using BotNexus.Cli.Commands.Provider;

namespace BotNexus.Cli.Tests.Commands.Provider;

public sealed class CopilotCredentialResolverTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"botnexus-copilot-auth-{Guid.NewGuid():N}");

    [Fact]
    public async Task LoadAsync_NamedInstance_ReadsOnlySelectedEntry()
    {
        Directory.CreateDirectory(_home);
        await WriteEntriesAsync(new Dictionary<string, AuthFileCredentialStore.AuthFileEntry>
        {
            ["github-copilot"] = Entry("default-refresh", "default-access", "https://api.individual.githubcopilot.com"),
            ["copilot-work"] = Entry("work-refresh", "work-access", "https://api.enterprise.githubcopilot.com")
        });
        await WriteCopilotProviderAsync("copilot-work");

        var auth = await Resolver().LoadAsync(_home, "copilot-work", CancellationToken.None);

        auth.ShouldNotBeNull();
        auth.GitHubToken.ShouldBe("work-refresh");
        auth.CopilotSessionToken.ShouldBe("work-access");
        auth.ApiEndpoint.ShouldBe("https://api.enterprise.githubcopilot.com");
    }

    [Fact]
    public async Task LoadAsync_CopilotAlias_UsesCanonicalDefaultEntry()
    {
        Directory.CreateDirectory(_home);
        await WriteEntriesAsync(new Dictionary<string, AuthFileCredentialStore.AuthFileEntry>
        {
            ["github-copilot"] = Entry("default-refresh", "default-access", "https://api.individual.githubcopilot.com"),
            ["copilot"] = Entry("wrong-refresh", "wrong-access", "https://api.enterprise.githubcopilot.com")
        });

        var auth = await Resolver().LoadAsync(_home, "copilot", CancellationToken.None);

        auth.ShouldNotBeNull();
        auth.GitHubToken.ShouldBe("default-refresh");
        auth.CopilotSessionToken.ShouldBe("default-access");
    }

    [Fact]
    public async Task LoadAsync_NamedInstance_RequiresConfiguredCopilotProviderType()
    {
        Directory.CreateDirectory(_home);
        await WriteEntriesAsync(new Dictionary<string, AuthFileCredentialStore.AuthFileEntry>
        {
            ["work-account"] = Entry("work-refresh", "work-access", "https://api.enterprise.githubcopilot.com")
        });
        await File.WriteAllTextAsync(Path.Combine(_home, "config.json"), """
            {
              "providers": {
                "work-account": {
                  "type": "openai",
                  "enabled": true,
                  "apiKey": "auth:work-account"
                }
              }
            }
            """);

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            () => Resolver().LoadAsync(_home, "work-account", CancellationToken.None));

        exception.Message.ShouldContain("work-account");
        exception.Message.ShouldContain("github-copilot");
        exception.Message.ShouldNotContain("work-refresh");
        exception.Message.ShouldNotContain("work-access");
    }

    [Fact]
    public async Task LoadAsync_NamedInstance_AcceptsConfiguredCopilotProviderType()
    {
        Directory.CreateDirectory(_home);
        await WriteEntriesAsync(new Dictionary<string, AuthFileCredentialStore.AuthFileEntry>
        {
            ["copilot-work"] = Entry("work-refresh", "work-access", "https://api.enterprise.githubcopilot.com")
        });
        await WriteCopilotProviderAsync("copilot-work");

        var auth = await Resolver().LoadAsync(_home, "copilot-work", CancellationToken.None);

        auth.ShouldNotBeNull();
        auth.GitHubToken.ShouldBe("work-refresh");
        auth.CopilotSessionToken.ShouldBe("work-access");
    }

    // Every entry here is fresh, so a refresh would mean the resolver ignored the stored session.
    private static CopilotCredentialResolver Resolver() => new(
        new AuthFileCredentialStore(),
        new CliProviderConfigurationReader(),
        (_, _) => throw new InvalidOperationException("No refresh expected."));

    private async Task WriteEntriesAsync(Dictionary<string, AuthFileCredentialStore.AuthFileEntry> entries)
    {
        var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        await File.WriteAllTextAsync(Path.Combine(_home, "auth.json"), json);
    }

    private Task WriteCopilotProviderAsync(string instance)
        => File.WriteAllTextAsync(Path.Combine(_home, "config.json"), $$"""
            {
              "providers": {
                "{{instance}}": {
                  "type": "github-copilot",
                  "enabled": true,
                  "apiKey": "auth:{{instance}}"
                }
              }
            }
            """);

    private static AuthFileCredentialStore.AuthFileEntry Entry(string refresh, string access, string endpoint) => new()
    {
        Type = "token",
        Refresh = refresh,
        Access = access,
        Expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
        Endpoint = endpoint
    };

    public void Dispose()
    {
        if (Directory.Exists(_home))
            Directory.Delete(_home, recursive: true);
    }
}
