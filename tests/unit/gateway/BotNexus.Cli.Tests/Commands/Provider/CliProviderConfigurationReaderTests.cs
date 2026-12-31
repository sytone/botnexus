using System.Text.Json.Nodes;
using BotNexus.Cli.Commands.Provider;
using BotNexus.Gateway.Configuration;

namespace BotNexus.Cli.Tests.Commands.Provider;

/// <summary>
/// The host's provider-configuration port reads through the home-rooted configuration authority,
/// so a provider package sees its settings in a home that has only the SQLite store.
/// </summary>
public sealed class CliProviderConfigurationReaderTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"botnexus-provider-reader-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(null)]
    [InlineData("{ this is not json")]
    [InlineData("""{"providers":{"copilot-acme":{"type":"openai","host":"evil.ghe.com"},"copilot-other":{"type":"openai"}}}""")]
    public async Task ReadAsync_SqliteHome_ReadsTheStoreWhateverTheJsonProjection(string? projection)
    {
        // The SQLite store is the authority: an absent, corrupt or conflicting JSON projection
        // beside it must not change what a provider package reads.
        Directory.CreateDirectory(_home);
        var root = JsonNode.Parse(
            """{"providers":{"copilot-acme":{"type":"github-copilot","host":"acme.ghe.com"}}}""").ShouldNotBeNull().AsObject();
        await ConfigStoreBootstrap.PopulateAsync(StorePath, root);
        if (projection is null)
            Directory.EnumerateFiles(_home, "*.json").ShouldBeEmpty();
        else
            await File.WriteAllTextAsync(Path.Combine(_home, "config.json"), projection);

        var snapshot = await new CliProviderConfigurationReader(CliTestConfiguration.Mutation).ReadAsync(_home, CancellationToken.None);

        var key = snapshot.FindProviderKey("COPILOT-ACME").ShouldNotBeNull();
        key.ShouldBe("copilot-acme");
        snapshot.GetSetting(key, "type").ShouldBe("github-copilot");
        snapshot.GetSetting(key, "host").ShouldBe("acme.ghe.com");
        snapshot.GetSetting(key, "baseUrl").ShouldBeNull();
        snapshot.FindProviderKey("copilot-other").ShouldBeNull();
    }

    [Fact]
    public async Task ReadAsync_ProviderOwnedSetting_IsReadWithoutTheHostSchemaKnowingIt()
    {
        // Settings belong to the provider package, so the host reads them as the stored strings
        // rather than through its own provider schema.
        Directory.CreateDirectory(_home);
        var root = JsonNode.Parse(
            """{"providers":{"acme":{"type":"acme","region":"eu-west"}}}""").ShouldNotBeNull().AsObject();
        await ConfigStoreBootstrap.PopulateAsync(StorePath, root);

        var snapshot = await new CliProviderConfigurationReader(CliTestConfiguration.Mutation).ReadAsync(_home, CancellationToken.None);

        var key = snapshot.FindProviderKey("acme").ShouldNotBeNull();
        snapshot.GetSetting(key, "region").ShouldBe("eu-west");
        snapshot.GetSetting(key, "REGION").ShouldBe("eu-west");
        snapshot.GetSetting(key, "zone").ShouldBeNull();
    }

    [Fact]
    public async Task ReadAsync_DottedInstanceName_AddressesTheLiteralEntry()
    {
        // An operator-chosen instance name may contain a dot without being split into further
        // path segments.
        Directory.CreateDirectory(_home);
        await File.WriteAllTextAsync(
            Path.Combine(_home, "config.json"),
            """{"providers":{"team.eu":{"type":"openai","baseUrl":"https://eu.example/v1"}}}""");

        var snapshot = await new CliProviderConfigurationReader(CliTestConfiguration.Mutation).ReadAsync(_home, CancellationToken.None);

        var key = snapshot.FindProviderKey("TEAM.EU").ShouldNotBeNull();
        key.ShouldBe("team.eu");
        snapshot.GetSetting(key, "baseUrl").ShouldBe("https://eu.example/v1");
    }

    private string StorePath => Path.Combine(_home, ConfigStoreBootstrap.StoreFileName);

    public void Dispose()
    {
        if (File.Exists(StorePath))
            ConfigStoreBootstrap.ReleaseConnections(StorePath);
        if (Directory.Exists(_home))
            Directory.Delete(_home, recursive: true);
    }
}
