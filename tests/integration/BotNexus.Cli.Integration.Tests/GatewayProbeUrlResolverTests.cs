using System.IO.Abstractions;
using System.Text.Json.Nodes;
using BotNexus.Cli.Services;
using BotNexus.Gateway.Configuration;

namespace BotNexus.Cli.Integration.Tests;

/// <summary>
/// Home-resolved probe URL tests that need the real <c>config.sqlite</c> beside the home's
/// <c>config.json</c>: the stored <c>gateway.listenUrl</c> must win whether the generated projection
/// is absent, conflicting or corrupt.
/// </summary>
public sealed class GatewayProbeUrlResolverTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"botnexus-probe-{Guid.NewGuid():N}");
    private readonly IFileSystem _fileSystem = new FileSystem();

    public GatewayProbeUrlResolverTests() => Directory.CreateDirectory(_home);

    [Fact]
    public async Task ResolveFromHome_SqliteOnly_UsesStoredListenUrl()
    {
        await SeedStoreAsync("http://192.0.2.20:7100");

        GatewayProbeUrlResolver.ResolveFromHome(5005, _home)
            .ShouldBe("http://192.0.2.20:7100");
    }

    [Fact]
    public async Task ResolveFromHome_ConflictingProjection_UsesStoredListenUrl()
    {
        File.WriteAllText(Path.Combine(_home, "config.json"),
            """{ "gateway": { "listenUrl": "http://192.0.2.30:7200" } }""");
        await SeedStoreAsync("http://192.0.2.20:7100");

        GatewayProbeUrlResolver.ResolveFromHome(5005, _home)
            .ShouldBe("http://192.0.2.20:7100");
    }

    [Fact]
    public async Task ResolveFromHome_CorruptProjection_UsesStoredListenUrl()
    {
        File.WriteAllText(Path.Combine(_home, "config.json"), "{ invalid");
        await SeedStoreAsync("http://192.0.2.20:7100");

        GatewayProbeUrlResolver.ResolveFromHome(5005, _home)
            .ShouldBe("http://192.0.2.20:7100");
    }

    [Fact]
    public void ResolveFromHome_UnreadableStore_FallsBackToLoopback()
    {
        File.WriteAllText(Path.Combine(_home, ConfigStoreBootstrap.StoreFileName), "{ not a sqlite database");

        GatewayProbeUrlResolver.ResolveFromHome(5005, _home)
            .ShouldBe("http://localhost:5005");
    }

    private async Task SeedStoreAsync(string listenUrl)
    {
        var configPath = Path.Combine(_home, "config.json");
        var storePath = ConfigStoreBootstrap.ResolveStorePath(configPath, _fileSystem);
        var document = JsonNode.Parse(
            $$"""{ "gateway": { "listenUrl": "{{listenUrl}}" } }""").ShouldBeOfType<JsonObject>();
        await ConfigStoreBootstrap.PopulateAsync(storePath, document);
        ConfigStoreBootstrap.ReleaseConnections(storePath);
    }

    public void Dispose()
    {
        var storePath = ConfigStoreBootstrap.ResolveStorePath(
            Path.Combine(_home, "config.json"), _fileSystem);
        ConfigStoreBootstrap.ReleaseConnections(storePath);
        try { Directory.Delete(_home, recursive: true); }
        catch (IOException) { /* best effort after pooled SQLite handles */ }
    }
}
