using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Configuration.Store;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;

namespace BotNexus.Skills.Integration.Tests;

/// <summary>
/// Skills policy tests that resolve the config store from a real BotNexus home on disk; the store
/// location is derived from the home, so it cannot be pointed at an in-memory database.
/// </summary>
public sealed class SkillsEndpointContributorTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("{broken projection")]
    [InlineData("""{"agents":{"defaults":{"skills":{"protectionsEnabled":false}}}}""")]
    public async Task ProtectionsPolicy_UsesSqliteBackedPlatformOptions_RegardlessOfProjection(string? projection)
    {
        var directory = Directory.CreateTempSubdirectory("botnexus-skill-policy-");
        var fs = new System.IO.Abstractions.FileSystem();
        var path = Path.Combine(directory.FullName, "config.json");
        var storePath = ConfigStoreBootstrap.ResolveStorePath(path, fs);
        var store = new SqliteConfigStore($"Data Source={storePath}");
        try
        {
            var document = System.Text.Json.Nodes.JsonNode.Parse(
                """{"agents":{"defaults":{"skills":{"protectionsEnabled":true}}}}""")
                .ShouldBeOfType<System.Text.Json.Nodes.JsonObject>();
            await store.WriteDocumentAsync(document);
            if (projection is not null)
                await File.WriteAllTextAsync(path, projection);
            var monitor = Substitute.For<IOptionsMonitor<PlatformConfig>>();
            monitor.CurrentValue.Returns(PlatformConfigurationSources.BuildSnapshotForHome(directory.FullName));
            var contributor = new SkillsEndpointContributor(new BotNexusHome(fs, directory.FullName), monitor);

            contributor.ProtectionsEnabled.ShouldBeTrue();

            await store.WriteDocumentAsync(System.Text.Json.Nodes.JsonNode.Parse(
                """{"agents":{"defaults":{"skills":{"allowSkillCreation":false}}}}""")
                .ShouldBeOfType<System.Text.Json.Nodes.JsonObject>());
            monitor.CurrentValue.Returns(PlatformConfigurationSources.BuildSnapshotForHome(directory.FullName));
            contributor.ProtectionsEnabled.ShouldBeFalse();
            File.Exists(path).ShouldBe(projection is not null);
        }
        finally
        {
            ConfigStoreBootstrap.ReleaseConnections(storePath);
            directory.Delete(recursive: true);
        }
    }
}
