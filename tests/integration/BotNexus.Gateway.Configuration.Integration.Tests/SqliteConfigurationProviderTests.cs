using System.Text.Json.Nodes;
using BotNexus.Gateway.Configuration.Store;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace BotNexus.Gateway.Configuration.Integration.Tests;

/// <summary>
/// Background change detection for the SQLite configuration provider (#4329). The detector runs only
/// for an on-disk store, because a separate process can write only to a file.
/// </summary>
public sealed class SqliteConfigurationProviderTests
{
    private static JsonObject Document(string json) => JsonNode.Parse(json).ShouldBeOfType<JsonObject>();

    /// <summary>
    /// #4329 AC1/6/13: the provider-owned detector observes an out-of-process write on its configured
    /// interval and publishes the options callback. The clock is advanced explicitly; calling
    /// <see cref="SqliteConfigurationProvider.CheckForChangesAsync"/> would only prove the read path.
    /// </summary>
    [Fact]
    public async Task DetectionInterval_AutomaticallyReloadsExternalWrite_WithoutSleep()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"botnexus-config-detector-{Guid.NewGuid():N}.db");

        try
        {
            var readerStore = new SqliteConfigStore($"Data Source={dbPath}");
            var writerStore = new SqliteConfigStore($"Data Source={dbPath}");
            await writerStore.WriteDocumentAsync(Document("""{ "gateway": { "defaultAgentId": "before" } }"""));

            var time = new TestTimeProvider();
            using var provider = new SqliteConfigurationProvider(
                readerStore,
                detectionInterval: TimeSpan.FromSeconds(1),
                timeProvider: time);
            provider.Load();

            var config = new ConfigurationRoot([provider]);
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(config);
            services.AddOptions<GatewayOptions>().Bind(config.GetSection("gateway"));
            using var sp = services.BuildServiceProvider();

            var monitor = sp.GetRequiredService<IOptionsMonitor<GatewayOptions>>();
            var changed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var subscription = monitor.OnChange(options => changed.TrySetResult(options.DefaultAgentId));

            await writerStore.ApplyChangesAsync(new ConfigChangeSet(
                [new ConfigEntry("gateway.defaultAgentId", ConfigValueState.Value, "\"after\"")],
                []));

            time.Advance(TimeSpan.FromSeconds(1));

            (await changed.Task.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe("after");
            monitor.CurrentValue.DefaultAgentId.ShouldBe("after");
        }
        finally
        {
            SqlitePoolCleanup.ClearPoolFor(dbPath);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var path = dbPath + suffix;
                if (File.Exists(path))
                {
                    try { File.Delete(path); } catch (IOException) { /* best effort in temp */ }
                }
            }
        }
    }
}
