using System.Text.Json.Nodes;

namespace BotNexus.Cli.Tests.Commands;

/// <summary>
/// Throwaway BotNexus home for init/reconcile command tests. Linked into
/// BotNexus.Cli.Integration.Tests so the SQLite-backed init tests share it rather than copying it.
/// </summary>
internal sealed class TempHome : IDisposable
{
    public TempHome()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"botnexus-init-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string ConfigPath => System.IO.Path.Combine(Path, "config.json");

    public JsonObject ReadConfig() => JsonNode.Parse(File.ReadAllText(ConfigPath))!.AsObject();

    public void WriteConfig(JsonObject config) => File.WriteAllText(ConfigPath, config.ToJsonString());

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // Best effort temp cleanup.
        }
    }
}
