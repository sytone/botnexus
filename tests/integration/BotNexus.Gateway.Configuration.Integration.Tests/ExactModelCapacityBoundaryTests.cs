using System.IO.Abstractions;
using System.Text.Json.Nodes;
using BotNexus.Gateway.Configuration.Store;
using BotNexus.Gateway.Configuration.Tests;

namespace BotNexus.Gateway.Configuration.Integration.Tests;

/// <summary>
/// Exact-id capacity maps resolved through the home-rooted store beside <c>config.json</c>, where the
/// options monitor discovers <c>config.sqlite</c> on disk. The store-only cases are unit tests.
/// </summary>
public sealed class ExactModelCapacityBoundaryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"botnexus-exact-capacity-{Guid.NewGuid():N}");

    public ExactModelCapacityBoundaryTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task SqliteOptionsMonitor_StoreMapWinsOverStaleJson()
    {
        var path = Path.Combine(_directory, "config.json");
        File.WriteAllText(path, ExactModelCapacityFixture.Document("""{"stale":{"contextWindow":900000}}"""));
        var storePath = ConfigStoreBootstrap.ResolveStorePath(path, new FileSystem());
        await ConfigStoreBootstrap.PopulateAsync(storePath, JsonNode.Parse(ExactModelCapacityFixture.Document(ExactModelCapacityFixture.Map)).ShouldBeOfType<JsonObject>());
        ExactModelCapacityFixture.AssertExact(PlatformConfigurationSources.BuildMonitor(path, providerAuth: null).CurrentValue);
    }

    [Fact]
    public async Task SqliteOptionsMonitor_AbsentStoreMapInheritsJsonMap()
    {
        var path = Path.Combine(_directory, "config.json");
        File.WriteAllText(path, ExactModelCapacityFixture.Document(ExactModelCapacityFixture.Map));
        var storePath = ConfigStoreBootstrap.ResolveStorePath(path, new FileSystem());
        await ConfigStoreBootstrap.PopulateAsync(storePath,
            JsonNode.Parse("""{"providers":{"custom":{"chat":{"defaultModel":"other"}}}}""").ShouldBeOfType<JsonObject>());
        var config = PlatformConfigurationSources.BuildMonitor(path, providerAuth: null).CurrentValue;
        ExactModelCapacityFixture.AssertExact(config);
        config.Providers.ShouldNotBeNull()["custom"].Chat.ShouldNotBeNull().DefaultModel.ShouldBe("other");
    }

    public void Dispose()
    {
        ConfigStoreBootstrap.ReleaseConnections(ConfigStoreBootstrap.ResolveStorePath(
            Path.Combine(_directory, "config.json"), new FileSystem()));
        Directory.Delete(_directory, recursive: true);
    }
}
