using BotNexus.Gateway.Configuration;
using Spectre.Console;
using BotNexus.Gateway.Configuration.Writers;

namespace BotNexus.Cli.Commands;

/// <summary>
/// The single entry point every targeted CLI config mutation goes through.
/// </summary>
/// <remarks>
/// <para>
/// Before #2057 each command loaded a typed <see cref="PlatformConfig"/> outside the writer lock,
/// edited it, and asked the writer to replace the whole document. That silently dropped anything
/// the typed graph does not model - unknown root and child keys, extension-owned JSON, and the
/// reserved <c>agents.defaults</c> entry the loader lifts out of <c>Agents</c> - and it validated
/// only <em>after</em> the file had already been overwritten, so a rejected edit still left an
/// invalid file on disk.
/// </para>
/// <para>
/// Commands now express their change as a raw-JSON path mutation and hand it here. Read, mutate,
/// validate, and replace all happen inside the writer lock, and the live file is replaced only
/// once the <em>complete</em> candidate document has validated.
/// </para>
/// </remarks>
internal sealed record CliConfigMutationResult(
    int ExitCode,
    IReadOnlyList<ConfigurationBackendDescriptor> Backends)
{
    public static implicit operator int(CliConfigMutationResult result) => result.ExitCode;

    public void PrintReceipt()
    {
        if (ExitCode == 0)
            CliConfigMutation.PrintSuccessReceipt(Backends);
    }
}

/// <summary>
/// The CLI's configuration authority: every command reads and writes configuration through the one
/// instance the CLI root composes, so every write applies the same provider-owned rules.
/// </summary>
/// <param name="providerAuth">The provider-owned configuration rules, composed once per process.</param>
internal sealed class CliConfigMutation(ProviderAuthConfigurationValidator providerAuth)
{
    /// <summary>
    /// The provider-owned configuration rules every write and validation applies. Exposed for the
    /// commands that drive a writer operation this class does not wrap (store reconciliation).
    /// </summary>
    public ProviderAuthConfigurationValidator ProviderAuth { get; } = providerAuth
        ?? throw new ArgumentNullException(nameof(providerAuth));

    /// <summary>
    /// Validates a complete candidate document by the rules a write applies, including the
    /// provider-owned ones, without writing anything.
    /// </summary>
    /// <param name="rawJson">The candidate document's full JSON text.</param>
    /// <returns>One message per problem; empty when the candidate is valid.</returns>
    public IReadOnlyList<string> Validate(string rawJson) => PlatformConfigLoader.ValidateRawJson(rawJson, ProviderAuth);

    /// <summary>
    /// Applies <paramref name="mutation"/> to the raw config document at
    /// <paramref name="configPath"/> and persists it only if the resulting document validates.
    /// Rejection messages are rendered to the console.
    /// </summary>
    /// <param name="mutation">
    /// Edits the document in place through the canonical-path surface; returns <see langword="null"/>
    /// on success or a caller-presentable message to abort the write without touching the file.
    /// </param>
    /// <param name="namedSections">
    /// The top-level config section this mutation targets, declared to the destructive-section
    /// guard (#2816). This is not a bypass: naming <c>providers</c> permits a provider command to
    /// empty <c>providers</c> - which removing the last provider legitimately does - while still
    /// leaving it unable to flatten <c>channels</c>, which is the actual defect. Every call site
    /// already knows its section as a <c>const</c>, so passing it costs nothing and omitting it
    /// fails closed.
    /// </param>
    /// <returns>Process exit code: 0 when persisted, 1 when rejected.</returns>
    public async Task<CliConfigMutationResult> ApplyAsync(
        string configPath,
        Func<ConfigDocument, string?> mutation,
        string reason,
        bool verbose,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? namedSections = null)
        => await ApplyAsync(CreateWriter(configPath), mutation, reason, cancellationToken, namedSections);

    /// <summary>
    /// Applies <paramref name="mutation"/> to the configuration of the BotNexus home at
    /// <paramref name="homePath"/>. Behaves exactly like
    /// <see cref="ApplyAsync(string, Func{ConfigDocument, string?}, string, bool, CancellationToken, IReadOnlyCollection{string}?)"/>
    /// but takes the home as the configuration identity, so the caller never names a backend file.
    /// </summary>
    public async Task<CliConfigMutationResult> ApplyToHomeAsync(
        string homePath,
        Func<ConfigDocument, string?> mutation,
        string reason,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? namedSections = null)
        => await ApplyAsync(CreateWriterForHome(homePath), mutation, reason, cancellationToken, namedSections);

    private static async Task<CliConfigMutationResult> ApplyAsync(
        PlatformConfigWriter writer,
        Func<ConfigDocument, string?> mutation,
        string reason,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? namedSections)
    {
        IReadOnlyList<string> errors;
        try
        {
            errors = await writer.MutateDocumentValidatedAsync(mutation, reason, cancellationToken, namedSections);
        }
        catch (PlatformConfigLockTimeoutException ex)
        {
            // #2134: another BotNexus process (a second CLI invocation, or the running gateway) is
            // inside the config critical section. Report the conflict explicitly and exit non-zero
            // rather than writing without the lock - a silently lost config edit is the defect.
            AnsiConsole.MarkupLine($"[red]Error:[/] {CliText.SafeDisplay(ex.Message)}");
            return new(1, writer.Backends);
        }

        if (errors.Count > 0)
        {
            AnsiConsole.MarkupLine("[red]Config validation failed; the existing config was not modified:[/]");
            foreach (var error in errors)
                AnsiConsole.MarkupLine($"  [red]\u2022[/] {CliText.SafeDisplay(error)}");
            return new(1, writer.Backends);
        }

        return new(0, writer.Backends);
    }

    /// <summary>Prints the redacted receipt for the backends that completed the write.</summary>
    internal static void PrintSuccessReceipt(IReadOnlyList<ConfigurationBackendDescriptor> backends)
    {
        ArgumentNullException.ThrowIfNull(backends);

        if (backends.Count == 1 && string.Equals(backends[0].Name, "json", StringComparison.OrdinalIgnoreCase))
        {
            AnsiConsole.MarkupLine($"  Config saved to: {CliText.SafeDisplay(backends[0].Location)}");
            return;
        }

        AnsiConsole.MarkupLine("  Updated configuration backends:");
        foreach (var backend in backends)
        {
            var label = string.Equals(backend.Name, "json", StringComparison.OrdinalIgnoreCase)
                ? "JSON:   "
                : string.Equals(backend.Name, "sqlite", StringComparison.OrdinalIgnoreCase)
                    ? "SQLite: "
                    : $"{CliText.SafeDisplay(backend.Name)}: ";
            var precedence = backend.WinsOnRead ? " (wins on read)" : string.Empty;
            AnsiConsole.MarkupLine($"    {label}{CliText.SafeDisplay(backend.Location)}{precedence}");
        }
    }

    /// <summary>
    /// Reads the config document for a command that must inspect what is on disk (existing keys,
    /// unknown fields) before deciding what to mutate. Note this read is outside the writer lock and
    /// is therefore advisory only - the authoritative read happens inside
    /// <see cref="ApplyAsync"/>, so the mutation callback must re-check anything it depends on.
    /// </summary>
    public async Task<ConfigDocument> ReadAsync(string configPath, CancellationToken cancellationToken)
        => await CreateWriter(configPath).ReadDocumentAsync(cancellationToken);

    /// <summary>
    /// Reads the configuration document of the BotNexus home at <paramref name="homePath"/>; the
    /// home-keyed counterpart of <see cref="ReadAsync"/>, with the same advisory-only semantics.
    /// </summary>
    public async Task<ConfigDocument> ReadFromHomeAsync(string homePath, CancellationToken cancellationToken)
        => await CreateWriterForHome(homePath).ReadDocumentAsync(cancellationToken);

    /// <summary>
    /// Creates the writer for <paramref name="configPath"/> with the backup service wired up.
    /// Exposed so the few commands that perform a whole-document write (<c>init</c>) or need the
    /// non-validating mutate overload go through the same construction rather than re-deriving the
    /// backup directory.
    /// </summary>
    public PlatformConfigWriter CreateWriter(string configPath)
    {
        var directory = Path.GetDirectoryName(configPath) ?? BotNexusHome.ResolveHomePath();
        PlatformConfigLoader.EnsureConfigDirectory(directory);

        var fileSystem = new System.IO.Abstractions.FileSystem();
        var backupsDir = Path.Combine(directory, "backups");
        return ConfigWriterFactory.Create(
            configPath, fileSystem, ProviderAuth, new ConfigBackupService(backupsDir, fileSystem));
    }

    private PlatformConfigWriter CreateWriterForHome(string homePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homePath);
        PlatformConfigLoader.EnsureConfigDirectory(homePath);

        var fileSystem = new System.IO.Abstractions.FileSystem();
        return ConfigWriterFactory.CreateForHome(
            homePath,
            fileSystem,
            ProviderAuth,
            new ConfigBackupService(Path.Combine(homePath, "backups"), fileSystem));
    }

    /// <summary>
    /// Creates the restore service for <paramref name="configPath"/> (#2884), wiring the backup
    /// store and the writer to the <em>same</em> filesystem and backups directory the write path
    /// uses.
    /// </summary>
    /// <remarks>
    /// Constructed here rather than at the call site so the backups directory is derived in exactly
    /// one place. A restore that enumerated a different directory from the one
    /// <see cref="CreateWriter"/> writes into would list snapshots it could not restore, and
    /// restore snapshots it had never listed.
    /// </remarks>
    public ConfigBackupRestoreService CreateRestoreService(string configPath)
    {
        var directory = Path.GetDirectoryName(configPath) ?? BotNexusHome.ResolveHomePath();
        PlatformConfigLoader.EnsureConfigDirectory(directory);

        var fileSystem = new System.IO.Abstractions.FileSystem();
        var backups = new ConfigBackupService(Path.Combine(directory, "backups"), fileSystem);
        var writer = ConfigWriterFactory.Create(configPath, fileSystem, ProviderAuth, backups);
        return new ConfigBackupRestoreService(backups, writer, fileSystem);
    }
}


