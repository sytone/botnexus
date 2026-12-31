using System.IO.Abstractions;
using Microsoft.Extensions.Logging;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Where the gateway reads stored sign-ins from: the home <c>auth.json</c>, which is also the only
/// file written, and the legacy working-directory file, whose entries the home file overrides.
/// </summary>
/// <param name="Primary">The home auth file, read last and written on refresh.</param>
/// <param name="Legacy">The legacy auth file, read first.</param>
internal sealed record AuthFilePaths(string Primary, string Legacy)
{
    private const string AuthFileName = "auth.json";

    /// <summary>The paths every gateway uses outside tests.</summary>
    public static AuthFilePaths Default(IFileSystem fileSystem) => new(
        Path.Combine(PlatformConfigLoader.GetDefaultConfigDirectory(fileSystem), AuthFileName),
        Path.Combine(Environment.CurrentDirectory, ".botnexus-agent", AuthFileName));
}

/// <summary>
/// The provider-neutral cache of <c>auth.json</c> sign-ins. It notices out-of-process rewrites (for
/// example <c>botnexus provider login</c>) without reading the file on every resolution, and replaces
/// a refreshed entry only when no other writer replaced it first.
/// </summary>
/// <remarks>
/// One instance serves the process, so every credential decision shares one cache and one lock.
/// </remarks>
public sealed class AuthFileCredentialCache
{
    // A refresh waits for the auth file lock while holding SyncRoot, which stalls every credential
    // resolution, so it waits only briefly: a CLI sign-in holds the lock for one small rewrite.
    private static readonly TimeSpan SidecarFileLockTimeout = TimeSpan.FromSeconds(2);

    private readonly IFileSystem _fileSystem;
    private readonly ILogger _logger;
    private readonly AuthFilePaths _paths;
    private readonly SidecarFileLock _authFileLock;
    private readonly OwnerOnlyFileReplacer _replacer;
    private Dictionary<string, AuthFileEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;

    /// <summary>
    /// #3673: the observed on-disk state of the auth files at the moment the cache was populated.
    ///
    /// <para>
    /// The cache used to be a one-shot latch, so a credential written <b>out of process</b> - which
    /// is exactly what <c>botnexus provider login</c> does - was invisible to a running gateway. It
    /// kept serving the revoked token and every call failed <c>HTTP 403</c> until someone restarted
    /// the daemon. Recording the files' last-write stamp and size lets the next resolution notice
    /// the rewrite and re-read.
    /// </para>
    /// <para>
    /// A stat is deliberately used rather than a read: the steady state must not perform disk I/O on
    /// every credential resolution, and an unchanged stamp is sufficient evidence that the cached
    /// entries still match the file.
    /// </para>
    /// </summary>
    private string? _loadedSignature;

    /// <summary>Creates the store over the home <c>auth.json</c> and the legacy working-directory file.</summary>
    /// <param name="fileSystem">Reads and writes the auth files.</param>
    /// <param name="logger">Receives diagnostics; never credentials or auth paths.</param>
    public AuthFileCredentialCache(IFileSystem fileSystem, ILogger<AuthFileCredentialCache> logger)
        : this(fileSystem, logger, AuthFilePaths.Default(fileSystem))
    {
    }

    internal AuthFileCredentialCache(IFileSystem fileSystem, ILogger logger, AuthFilePaths paths)
        : this(fileSystem, logger, paths, new SidecarFileLock(fileSystem, SidecarFileLockTimeout))
    {
    }

    internal AuthFileCredentialCache(IFileSystem fileSystem, ILogger logger, AuthFilePaths paths, SidecarFileLock authFileLock)
    {
        _fileSystem = fileSystem;
        _logger = logger;
        _paths = paths;
        _authFileLock = authFileLock;
        _replacer = new OwnerOnlyFileReplacer(fileSystem);
    }

    /// <summary>
    /// The lock that guards the entries. Callers that combine several reads into one decision (for
    /// example selecting a supplier and then attributing it) hold it across the whole decision.
    /// </summary>
    internal object SyncRoot { get; } = new();

    /// <summary>
    /// Re-reads the auth files when they changed on disk since the last read; otherwise does nothing
    /// beyond a stat. Call once at the start of each credential decision.
    /// </summary>
    internal void Synchronize()
    {
        lock (SyncRoot)
            Load();
    }

    /// <summary>
    /// Finds the entry stored under <paramref name="key"/>, then under each equivalent key in order,
    /// in the entries read by the last <see cref="Synchronize"/>.
    /// </summary>
    /// <param name="key">The key to look up first.</param>
    /// <param name="equivalentKeys">Keys that name the same instance, tried when the exact key is absent.</param>
    /// <param name="authKey">The key the entry was found under.</param>
    /// <param name="entry">The entry snapshot.</param>
    internal bool TryGet(string key, IReadOnlyList<string> equivalentKeys, out string authKey, out AuthFileEntry entry)
    {
        lock (SyncRoot)
        {
            authKey = key;
            if (_entries.TryGetValue(key, out entry!))
                return true;

            foreach (var equivalent in equivalentKeys)
            {
                authKey = equivalent;
                if (_entries.TryGetValue(equivalent, out entry!))
                    return true;
            }

            authKey = key;
            return false;
        }
    }

    /// <summary>
    /// Persists <paramref name="replacement"/> under <paramref name="key"/> only if
    /// <paramref name="expected"/> is still the stored snapshot, so a login or rotation that completed
    /// while a refresh was in flight is never overwritten. Either way the expected snapshot stops
    /// being attributable.
    /// </summary>
    /// <param name="key">The auth entry key.</param>
    /// <param name="expected">The snapshot the replacement was derived from.</param>
    /// <param name="replacement">The entry to store.</param>
    /// <param name="canCommit">
    /// Asked after the file is re-read and immediately before the write, so a decision that depends on
    /// state outside the store (such as the provider configuration) is not overtaken by a blocking read.
    /// Returning <c>false</c> stores nothing.
    /// </param>
    /// <returns>
    /// <c>true</c> when the replacement was stored; <c>false</c> when the snapshot was superseded or
    /// <paramref name="canCommit"/> declined.
    /// </returns>
    /// <remarks>
    /// The re-read, the write and the change-detection baseline all happen under the cross-process
    /// <see cref="SidecarFileLock"/>, so a concurrent CLI sign-in is neither overwritten from a stale
    /// read nor mistaken for this process's own write. The entry is compared with the file's actual
    /// content rather than its stamp, which a coarse-grained filesystem can leave unchanged. The
    /// replacement is merged into that fresh read, so another entry rotated under an unchanged stamp is
    /// kept, and it is published to the cache only after it is persisted.
    /// </remarks>
    /// <exception cref="IOException">
    /// Another process kept the auth file locked, the home file exists but could not be read, or the
    /// write failed; the file and the cache keep the
    /// previous entry. Unlike a superseded snapshot, the replacement exists nowhere else.
    /// </exception>
    internal bool Replace(string key, AuthFileEntry expected, AuthFileEntry replacement, Func<bool> canCommit)
    {
        ArgumentNullException.ThrowIfNull(canCommit);
        lock (SyncRoot)
        {
            using var authFileLock = _authFileLock.TryAcquire(_paths.Primary);
            if (authFileLock is null)
            {
                expected.AttributionUnavailable = true;
                throw new IOException("The auth file stayed locked by another writer; the refreshed sign-in was not stored.");
            }

            Load();
            expected.AttributionUnavailable = true;
            if (!_entries.TryGetValue(key, out var current) || !ReferenceEquals(current, expected))
                return false;

            var signature = ComputeSignature();
            var onDisk = ReadEntries(out var primaryReadable);
            // The write replaces the whole home file, so one that exists but cannot be read would lose
            // every sign-in it holds even when the legacy file still supplies the expected entry.
            if (!primaryReadable)
                throw new IOException("The auth file could not be read; the refreshed sign-in was not stored.");
            if (!onDisk.TryGetValue(key, out var stored) || !AuthFileFormat.SameContent(stored, expected))
            {
                // The stamp hid a rewrite: adopt what is on disk so the next resolution serves it.
                _entries = onDisk;
                _loadedSignature = signature;
                return false;
            }

            if (!canCommit())
                return false;

            // Unchanged entries keep their cached snapshot identity, which in-flight decisions compare by reference.
            var entries = new Dictionary<string, AuthFileEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, entry) in onDisk)
                entries[name] = _entries.TryGetValue(name, out var cached) && AuthFileFormat.SameContent(cached, entry) ? cached : entry;
            entries[key] = replacement;
            Save(entries);
            // A failed exchange, lost comparison or failed write must never confer continuity.
            replacement.RecordPersistedRefresh(expected);
            replacement.AttributionUnavailable = false;
            _entries = entries;
            return true;
        }
    }

    /// <summary>
    /// Drops the cached entries so the next lookup re-reads from disk (#3673), for callers with
    /// independent evidence the cache is wrong, such as a provider that just answered 401/403.
    /// </summary>
    internal void Invalidate()
    {
        lock (SyncRoot)
        {
            _loaded = false;
            _loadedSignature = null;
        }
    }

    private void Load()
    {
        var signature = ComputeSignature();
        if (_loaded && string.Equals(_loadedSignature, signature, StringComparison.Ordinal))
            return;

        _entries = ReadEntries(out _);
        _loaded = true;
        _loadedSignature = signature;
    }

    // Legacy entries first, so the home file overrides them; an unreadable file contributes nothing.
    // primaryReadable is false only when the home file exists and could not be read.
    private Dictionary<string, AuthFileEntry> ReadEntries(out bool primaryReadable)
    {
        primaryReadable = true;
        var entries = new Dictionary<string, AuthFileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidatePath in new[] { _paths.Legacy, _paths.Primary })
        {
            if (!_fileSystem.File.Exists(candidatePath))
                continue;

            try
            {
                foreach (var (key, value) in AuthFileFormat.Parse(_fileSystem.File.ReadAllText(candidatePath)))
                    entries[key] = value;
            }
            catch (Exception)
            {
                // Auth paths and parser diagnostics can contain private data; log neither.
                _logger.LogWarning("Failed to parse auth file.");
                if (string.Equals(candidatePath, _paths.Primary, StringComparison.Ordinal))
                    primaryReadable = false;
            }
        }

        return entries;
    }

    /// <summary>
    /// Stats the candidate auth files and renders their observable state as a comparison token (#3673).
    /// Last-write time alone is not enough on filesystems with coarse timestamp granularity, so the
    /// length participates too - two rewrites within the same tick that changed the token almost
    /// always differ in length, and the explicit <see cref="Invalidate"/> seam covers the rest.
    /// A stat failure renders as a stable marker rather than a changing one: a transient error must
    /// not be able to turn every subsequent resolution into a disk read.
    /// </summary>
    private string ComputeSignature()
    {
        var builder = new System.Text.StringBuilder();
        foreach (var candidatePath in new[] { _paths.Legacy, _paths.Primary })
        {
            builder.Append(candidatePath).Append('|');
            try
            {
                var info = _fileSystem.FileInfo.New(candidatePath);
                if (info.Exists)
                    builder.Append(info.LastWriteTimeUtc.Ticks).Append(':').Append(info.Length);
                else
                    builder.Append("absent");
            }
            catch (Exception)
            {
                // Auth paths and filesystem exceptions can contain private data; log neither.
                _logger.LogDebug("Failed to stat auth file for staleness detection.");
                builder.Append("unknown");
            }

            builder.Append(';');
        }

        return builder.ToString();
    }

    private void Save(Dictionary<string, AuthFileEntry> entries)
    {
        // #2392: auth.json holds every instance's OAuth tokens, so a refresh never truncates it in
        // place and never leaves it readable by other accounts.
        _replacer.Replace(_paths.Primary, AuthFileFormat.Serialize(entries));

        // #3673: this process just rewrote the file, so the cache already matches what is on disk.
        // Re-baselining the signature keeps an in-process refresh from being mistaken for a foreign
        // rotation and forcing a pointless re-read of our own write.
        _loadedSignature = ComputeSignature();
    }
}
