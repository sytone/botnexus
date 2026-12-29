using BotNexus.Cli.Commands;
using BotNexus.Cli.Commands.Doctor;
using BotNexus.Cli.Tests.Commands;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Configuration.Store;
using System.Text.Json.Nodes;

namespace BotNexus.Cli.Integration.Tests.Commands;

/// <summary>
/// Doctor-config repairs against a store-only home whose authority is a real <c>config.sqlite</c>.
/// </summary>
[Collection("AnsiConsole")]
public sealed class DoctorConfigCommandTests : DoctorConfigCommandTestBase
{
    [Fact]
    public async Task DoctorConfig_StoreOnlyLegacyExtensions_DryRunDoesNotCreateJsonOrChangeStore()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"botnexus-doctor-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var configPath = Path.Combine(directory, "config.json");
        var storePath = Path.Combine(directory, ConfigStoreBootstrap.StoreFileName);
        var store = new BotNexus.Gateway.Configuration.Store.SqliteConfigStore($"Data Source={storePath}");
        await store.WriteDocumentAsync(JsonNode.Parse(LegacyExtensionsJson).ShouldBeOfType<JsonObject>());
        var before = ConfigDocumentRehydrator.Rehydrate(await store.ReadEntriesAsync()).ToJsonString();
        try
        {
            var result = await new DoctorConfigCommand(CliTestConfiguration.Mutation).ExecuteAsync(
                configPath, autoApply: true, dryRun: true, verbose: false, CancellationToken.None);

            result.ShouldBe(0);
            File.Exists(configPath).ShouldBeFalse();
            ConfigDocumentRehydrator.Rehydrate(await store.ReadEntriesAsync()).ToJsonString().ShouldBe(before);
        }
        finally
        {
            ConfigStoreBootstrap.ReleaseConnections(storePath);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task DoctorConfig_StoreOnlyLegacyExtensions_YesWritesCanonicalStoreWithoutCreatingProjection()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"botnexus-doctor-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var configPath = Path.Combine(directory, "config.json");
        var storePath = Path.Combine(directory, ConfigStoreBootstrap.StoreFileName);
        var store = new BotNexus.Gateway.Configuration.Store.SqliteConfigStore($"Data Source={storePath}");
        await store.WriteDocumentAsync(JsonNode.Parse(LegacyExtensionsJson).ShouldBeOfType<JsonObject>());
        File.Exists(configPath).ShouldBeFalse();
        var writer = CliTestConfiguration.Mutation.CreateWriter(configPath);
        var authority = writer.Backends.Where(backend => backend.WinsOnRead).ShouldHaveSingleItem();
        authority.Name.ShouldBe("sqlite");
        authority.Location.ShouldBe(storePath);
        JsonNode.DeepEquals(JsonNode.Parse((await writer.ReadDocumentAsync()).ToJsonString()),
            JsonNode.Parse(LegacyExtensionsJson)).ShouldBeTrue();
        try
        {
            var result = await new DoctorConfigCommand(CliTestConfiguration.Mutation).ExecuteAsync(
                configPath, autoApply: true, dryRun: false, verbose: false, CancellationToken.None);

            result.ShouldBe(0);
            File.Exists(configPath).ShouldBeFalse("ordinary doctor repairs must not recreate an absent projection");
            var stored = ConfigDocument.Parse(ConfigDocumentRehydrator.Rehydrate(await store.ReadEntriesAsync()).ToJsonString());
            LegacyGatewayExtensionsMigration.IsApplicable(stored).ShouldBeFalse();
            stored.TryGetString("gateway.extensionLoader.path", out var loaderPath).ShouldBeTrue();
            loaderPath.ShouldBe("legacy/extensions");
            stored.GetBool("gateway.extensionLoader.enabled").ShouldBeTrue(
                "the legacy migration preserves false, then the separately accepted extensions-block doctor check enables the loader");
            stored.ToJsonString().ShouldContain("canonicalUnknown");
            stored.ToJsonString().ShouldContain("\"token\": null");
            ConfigStoreBootstrap.ReleaseConnections(storePath);
            var reloaded = await CliTestConfiguration.Mutation.ReadAsync(configPath, CancellationToken.None);
            JsonNode.DeepEquals(JsonNode.Parse(reloaded.ToJsonString()),
                JsonNode.Parse(stored.ToJsonString())).ShouldBeTrue();
            PlatformConfigLoader.ValidateRawJson(reloaded.ToJsonString(), CliTestConfiguration.Mutation.ProviderAuth).ShouldBeEmpty();
            File.Exists(configPath).ShouldBeFalse();
        }
        finally
        {
            ConfigStoreBootstrap.ReleaseConnections(storePath);
            Directory.Delete(directory, recursive: true);
        }
    }
}
