using System.IO.Abstractions;
using System.Text.Json;
using BotNexus.Gateway.Abstractions.Extensions;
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
        ProviderAuthConfigurationValidator providerAuth,
        Action<Exception, string> reportInvalidManifest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(providerAuth);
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
                    var manifest = JsonSerializer.Deserialize<ExtensionManifest>(
                        fileSystem.File.ReadAllText(manifestPath), AssemblyLoadContextExtensionLoader.ManifestJsonOptions)
                        ?? throw new JsonException("An extension manifest must be an object.");
                    if (string.Equals(manifest.Id, CoreSkillsMigration.LegacyExtensionId, StringComparison.OrdinalIgnoreCase))
                    {
                        legacyDisabled |= config.Gateway?.ExtensionLoader?.Enabled is false
                            || !manifest.Enabled;
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    reportInvalidManifest(ex, manifestPath);
                }
            }
        }
        await CoreSkillsMigration.UpgradeAsync(ConfigWriterFactory.Create(configPath, fileSystem, providerAuth), legacyDisabled, cancellationToken);
    }
}
