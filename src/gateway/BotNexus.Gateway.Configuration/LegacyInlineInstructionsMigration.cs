using System.IO.Abstractions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Agents;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Preserves retired inline agent instructions before removing them from canonical configuration.
/// </summary>
public sealed class LegacyInlineInstructionsMigration(
    PlatformConfigWriter writer,
    IAgentWorkspaceManager workspaceManager,
    IFileSystem fileSystem,
    ILogger<LegacyInlineInstructionsMigration> logger) : IHostedService
{
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _ = await writer.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            logger.LogError(ex,
                "Legacy inline instruction migration skipped because configuration is malformed; the source was not changed.");
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            logger.LogWarning(ex,
                "Legacy inline instruction migration skipped because configuration could not be read; the source was not changed.");
            return;
        }

        try
        {
            await writer.MutateAsync(async root =>
            {
                foreach (var (_, agentsNode) in root.Where(pair =>
                    pair.Key.Equals("agents", StringComparison.OrdinalIgnoreCase)))
                {
                    if (agentsNode is not JsonObject agents)
                        continue;

                    foreach (var (agentKey, node) in agents)
                    {
                        if (node is not JsonObject agent)
                            continue;

                        var legacyFields = agent
                            .Where(pair => pair.Key.Equals("systemContext", StringComparison.OrdinalIgnoreCase)
                                || pair.Key.Equals("systemPrompt", StringComparison.OrdinalIgnoreCase))
                            .ToArray();
                        foreach (var (key, value) in legacyFields)
                        {
                            if (value is null)
                            {
                                agent.Remove(key);
                                continue;
                            }

                            var content = value is JsonValue json && json.TryGetValue<string>(out var text)
                                ? text
                                : value.ToJsonString();
                            if (string.IsNullOrWhiteSpace(content))
                            {
                                agent.Remove(key);
                                continue;
                            }

                            var target = ParseExportTarget(agentKey);
                            var workspace = workspaceManager.GetWorkspacePath(target.Value);
                            await LegacyInlineInstructionsExport.SaveAsync(
                                fileSystem, workspace, content, cancellationToken).ConfigureAwait(false);
                            agent.Remove(key);
                            logger.LogWarning(
                                "Retired inline agent instructions for '{AgentId}' were exported to a non-loaded workspace text file for review.",
                                target.Value);
                        }
                    }
                }
            }, "retire-inline-agent-instructions", cancellationToken).ConfigureAwait(false);
        }
        catch (AggregateException ex)
        {
            logger.LogError(ex,
                "Legacy inline instruction migration encountered a partial configuration write; backend state may differ. Recovery copies were created before the mutation.");
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or SqliteException
            or InvalidOperationException
            or ArgumentException
            or JsonException)
        {
            logger.LogError(ex,
                "Legacy inline instruction migration could not complete; the source configuration was not committed.");
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // Agent keys come straight from configuration JSON, so reject anything that could escape the
    // agents directory before converting the key to a typed AgentId.
    private static AgentId ParseExportTarget(string agentKey)
    {
        if (string.IsNullOrWhiteSpace(agentKey)
            || agentKey is "." or ".."
            || agentKey.IndexOfAny(['/', '\\', '\0']) >= 0
            || Path.IsPathRooted(agentKey))
        {
            throw new InvalidOperationException($"Cannot export legacy instructions for agent '{agentKey}'.");
        }

        return AgentId.From(agentKey);
    }
}

/// <summary>
/// Writes retry-safe, non-loaded recovery copies of retired inline instructions.
/// </summary>
public static class LegacyInlineInstructionsExport
{
    /// <summary>
    /// Writes a complete text value without replacing an existing workspace file.
    /// </summary>
    /// <exception cref="IOException">An existing export conflicts or cannot be secured.</exception>
    public static async Task SaveAsync(
        IFileSystem fileSystem,
        string workspace,
        string? content,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(content))
            return;

        cancellationToken.ThrowIfCancellationRequested();
        fileSystem.Directory.CreateDirectory(workspace);
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var destination = fileSystem.Path.Combine(workspace, $"legacy-system-context-{hash}.txt");
        if (fileSystem.File.Exists(destination))
        {
            await VerifyExistingAsync().ConfigureAwait(false);
            return;
        }

        var temporary = fileSystem.Path.Combine(workspace, $".legacy-system-context-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            await using (fileSystem.FileStream.New(
                temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
            }

            RestrictExport(temporary);
            await using (var stream = fileSystem.FileStream.New(
                temporary, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                fileSystem.File.Move(temporary, destination);
                created = false;
            }
            catch (IOException) when (fileSystem.File.Exists(destination))
            {
                await VerifyExistingAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (created)
                fileSystem.File.Delete(temporary);
        }

        async Task VerifyExistingAsync()
        {
            if ((fileSystem.File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A legacy instruction export cannot be a symbolic link.");
            var existing = await fileSystem.File.ReadAllTextAsync(destination, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(existing, content, StringComparison.Ordinal))
                throw new IOException("An existing legacy instruction export has different content.");
            RestrictExport(destination);
        }

        void RestrictExport(string path)
        {
            if (SecureFilePermissions.RestrictToOwner(fileSystem, path) == FilePermissionOutcome.Failed)
                throw new IOException("Could not restrict access to a legacy instruction export.");
        }
    }
}
