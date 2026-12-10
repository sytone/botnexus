using System.IO.Abstractions;
using System.Text.Json;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Configuration.Writers;

namespace BotNexus.Gateway.Extensions;

/// <summary>Consumes retired extension deployment state before the core configuration is bound.</summary>
public static class CoreSkillsUpgrade
{
    /// <summary>
    /// Migrates persisted settings through the canonical writer. A disabled legacy manifest is
    /// upgrade input only; stale binaries are never loaded and operator-authored core values win.
    /// </summary>
    public static async Task ApplyAsync(string configPath, IFileSystem fileSystem,
        Action<Exception, string> reportInvalidManifest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reportInvalidManifest);
        var config = PlatformConfigurationSources.BuildSnapshot(configPath, fileSystem);
        var extensionRoot = ServiceCollectionExtensions.ResolveExtensionsPath(config.Gateway?.ExtensionLoader, fileSystem);
        var legacyDisabled = false;
        if (fileSystem.Directory.Exists(extensionRoot))
        {
            foreach (var directory in fileSystem.Directory.GetDirectories(extensionRoot))
            {
                var manifestPath = fileSystem.Path.Combine(directory, "botnexus-extension.json");
                if (!fileSystem.File.Exists(manifestPath))
                    continue;
                try
                {
                    using var manifest = JsonDocument.Parse(fileSystem.File.ReadAllText(manifestPath));
                    if (manifest.RootElement.ValueKind == JsonValueKind.Object
                        && manifest.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                        && string.Equals(id.GetString(), CoreSkillsMigration.LegacyExtensionId, StringComparison.OrdinalIgnoreCase))
                    {
                        legacyDisabled |= config.Gateway?.ExtensionLoader?.Enabled is false
                            || manifest.RootElement.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False;
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    reportInvalidManifest(ex, manifestPath);
                }
            }
        }
        await CoreSkillsMigration.UpgradeAsync(ConfigWriterFactory.Create(configPath, fileSystem), legacyDisabled, cancellationToken);
    }
}
