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

    [Fact]
    public async Task ReadAsync_SqliteOnlyHome_FindsTheInstanceCaseInsensitivelyAndReadsItsSettings()
    {
        Directory.CreateDirectory(_home);
        var root = JsonNode.Parse(
            """{"providers":{"copilot-acme":{"type":"github-copilot","host":"acme.ghe.com"}}}""").ShouldNotBeNull().AsObject();
        await ConfigStoreBootstrap.PopulateAsync(StorePath, root);
        Directory.EnumerateFiles(_home, "*.json").ShouldBeEmpty();

        var snapshot = await new CliProviderConfigurationReader().ReadAsync(_home, CancellationToken.None);

        var key = snapshot.FindProviderKey("COPILOT-ACME").ShouldNotBeNull();
        key.ShouldBe("copilot-acme");
        snapshot.GetSetting(key, "host").ShouldBe("acme.ghe.com");
        snapshot.GetSetting(key, "baseUrl").ShouldBeNull();
        snapshot.FindProviderKey("copilot-other").ShouldBeNull();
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
