using System.IO.Abstractions;
using BotNexus.Gateway.Configuration;
using BotNexus.Persistence.Sqlite;
using BotNexus.Skills.Telemetry;
using BotNexus.Skills.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Skills.Integration.Tests;

/// <summary>
/// Skills startup tests that assert the usage-telemetry database file lands in the configured
/// data directory.
/// </summary>
public sealed class SkillsToolContributorStartupTests
{
    [Fact]
    public async Task UsageTelemetry_UsesTheRegisteredWritableDataDirectory()
    {
        using var directory = new IsolatedHome(seedExample: false);
        var home = new BotNexusHome(new FileSystem(),
            homePath: System.IO.Path.Combine(directory.Path, "configured-home"),
            dataPath: System.IO.Path.Combine(directory.Path, "configured-data"));
        var services = new ServiceCollection();
        services.AddSingleton(home);
        new SkillsServiceContributor().ConfigureServices(services);
        var databasePath = SqliteStorePathPolicy.ResolveOwnedStorePath(
            System.IO.Path.Combine(home.DataPath, "data"), "skill-usage");
        try
        {
            await using var provider = services.BuildServiceProvider();
            var telemetry = provider.GetRequiredService<ISkillUsageTelemetry>();

            await telemetry.RecordViewAsync("isolated-skill");

            File.Exists(databasePath).ShouldBeTrue();
            Directory.Exists(home.RootPath).ShouldBeFalse();
        }
        finally
        {
            // Release only this test's pool so Windows can remove the isolated directory.
            using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadWriteCreate");
            SqliteConnection.ClearPool(connection);
        }
    }
}
