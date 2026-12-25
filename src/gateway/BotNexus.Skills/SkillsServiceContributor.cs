using BotNexus.Skills.Telemetry;
using BotNexus.Gateway.Abstractions.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using BotNexus.Persistence.Sqlite;
using BotNexus.Gateway.Configuration;

namespace BotNexus.Skills;

/// <summary>
/// Registers skill usage telemetry (#1833) so the agent-facing skill tools and the read API share a
/// single <see cref="ISkillUsageTelemetry"/> instance backed by SQLite. Runs while the host service
/// collection is still mutable (see <see cref="IServiceContributor"/>); the store is a singleton so
/// counter increments from every session accumulate into one database.
/// </summary>
public sealed class SkillsServiceContributor : IServiceContributor
{
    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton<ISkillUsageTelemetry>(provider =>
        {
            var home = provider.GetService<BotNexusHome>() ?? new BotNexusHome();
            var dbPath = SqliteStorePathPolicy.ResolveOwnedStorePath(
                Path.Combine(home.DataPath, "data"),
                "skill-usage");
            return new SqliteSkillUsageStore(dbPath);
        });
    }
}
