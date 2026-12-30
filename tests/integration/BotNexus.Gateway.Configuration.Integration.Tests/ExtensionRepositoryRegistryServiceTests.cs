using System.IO.Abstractions;
using System.Text.Json.Nodes;
using BotNexus.Gateway.Configuration.Store;
using BotNexus.Gateway.Configuration.Writers;

namespace BotNexus.Gateway.Configuration.Integration.Tests;

/// <summary>
/// Extension repository registration (#3899) on a store-only home, where the canonical writer
/// discovers <c>config.sqlite</c> beside an absent <c>config.json</c>.
/// </summary>
public sealed class ExtensionRepositoryRegistryServiceTests : IDisposable
{
    private readonly string _directory;
    private readonly string _configPath;
    private readonly string _storePath;
    private readonly IFileSystem _fileSystem = new FileSystem();

    public ExtensionRepositoryRegistryServiceTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"botnexus-extension-repositories-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _configPath = Path.Combine(_directory, "config.json");
        _storePath = ConfigStoreBootstrap.ResolveStorePath(_configPath, _fileSystem);
    }

    private ExtensionRepositoryRegistryService CreateService()
        => new(_configPath, _fileSystem, NoProviderAuthRules.Validator());

    [Fact]
    public async Task AddListAndUpdate_StoreOnlyInstallation_PersistThroughSqliteConfigStore()
    {
        await ConfigStoreBootstrap.PopulateAsync(
            _storePath,
            JsonNode.Parse("""{"version":1,"gateway":{"defaultTimezone":"UTC"}}""")!.AsObject());
        ConfigStoreBootstrap.ReleaseConnections(_storePath);
        File.Exists(_configPath).ShouldBeFalse();

        var writer = ConfigWriterFactory.Create(_configPath, _fileSystem, NoProviderAuthRules.Validator());
        var authority = writer.Backends.Where(backend => backend.WinsOnRead).ShouldHaveSingleItem();
        authority.Name.ShouldBe("sqlite");
        authority.Location.ShouldBe(_storePath);
        var before = await writer.ReadDocumentAsync();
        before.TryGetString("gateway.defaultTimezone", out var timezone).ShouldBeTrue();
        timezone.ShouldBe("UTC");

        var service = CreateService();
        await service.AddAsync("store-only", "https://example.test/extensions.git", "main");
        (await service.ListAsync()).ShouldHaveSingleItem().Id.ShouldBe("store-only");
        await service.UpdateAsync("store-only", "ssh://git@example.test/extensions.git", "stable", false);

        File.Exists(_configPath).ShouldBeFalse(
            "ordinary store-backed mutations must preserve an absent JSON projection");
        var stored = await new SqliteConfigStore($"Data Source={_storePath}").ReadEntriesAsync();
        stored["extensionRepositories.store-only.repositoryUrl"].Value.ShouldBe("\"ssh://git@example.test/extensions.git\"");
        stored["extensionRepositories.store-only.requestedRef"].Value.ShouldBe("\"stable\"");
        stored["extensionRepositories.store-only.enabled"].Value.ShouldBe("true");
        stored["extensionRepositories.store-only.updatesEnabled"].Value.ShouldBe("false");
        stored["gateway.defaultTimezone"].Value.ShouldBe("\"UTC\"");

        ConfigStoreBootstrap.ReleaseConnections(_storePath);
        var reloaded = (await CreateService().ListAsync()).ShouldHaveSingleItem();
        reloaded.Id.ShouldBe("store-only");
        reloaded.RepositoryUrl.ShouldBe("ssh://git@example.test/extensions.git");
        reloaded.RequestedRef.ShouldBe("stable");
        reloaded.Enabled.ShouldBeTrue();
        reloaded.UpdatesEnabled.ShouldBeFalse();
        var document = await ConfigWriterFactory.Create(_configPath, _fileSystem, NoProviderAuthRules.Validator()).ReadAsync();
        JsonNode.DeepEquals(document, ConfigDocumentRehydrator.Rehydrate(stored)).ShouldBeTrue();
        File.Exists(_configPath).ShouldBeFalse();
    }

    public void Dispose()
    {
        ConfigStoreBootstrap.ReleaseConnections(_storePath);
        try { Directory.Delete(_directory, recursive: true); } catch { /* best effort */ }
    }
}
