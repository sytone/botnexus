using System.IO.Abstractions;
using System.Text.Json.Nodes;
using BotNexus.Cli.Commands;
using BotNexus.Cli.Tests.Commands;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Configuration.Store;

namespace BotNexus.Cli.Integration.Tests.Commands;

/// <summary>
/// File-backed SQLite counterpart of the unit InitCommandTests: init must write its fresh-install
/// defaults into a home whose authority is the real <c>config.sqlite</c> store.
/// </summary>
public sealed class InitCommandTests
{
    [Fact]
    public async Task Init_FreshSqliteBackedHome_IncludesSharedManagementDefault()
    {
        using var home = new TempHome();
        var storePath = ConfigStoreBootstrap.ResolveStorePath(home.ConfigPath, new FileSystem());
        await ConfigStoreBootstrap.PopulateAsync(storePath, new JsonObject());

        try
        {
            await new InitCommand(CliTestConfiguration.Mutation).ExecuteAsync(home.Path, force: false, verbose: false, CancellationToken.None);

            var entries = await new SqliteConfigStore($"Data Source={storePath}").ReadEntriesAsync();
            entries["agents.defaults.skills.allowSharedSkillManagement"]
                .Value.ShouldBe("true");
        }
        finally
        {
            ConfigStoreBootstrap.ReleaseConnections(storePath);
        }
    }
}
