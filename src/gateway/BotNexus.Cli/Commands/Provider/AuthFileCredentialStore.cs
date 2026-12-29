using System.IO.Abstractions;
using System.Text.Json;
using System.Text.Json.Serialization;
using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Gateway.Configuration;

namespace BotNexus.Cli.Commands.Provider;

/// <summary>
/// Stores provider OAuth sign-ins in <c>auth.json</c> under the BotNexus home, in the entry shape
/// the gateway's own credential manager reads, so a sign-in made by the CLI is used by the running
/// gateway unchanged. The file holds refresh and access tokens and is restricted to its owner
/// whenever it is written (#2392).
/// </summary>
internal sealed class AuthFileCredentialStore : IOAuthCredentialStore
{
    private const string AuthFileName = "auth.json";
    private static readonly TimeSpan SidecarFileLockTimeout = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IFileSystem _fileSystem;
    private readonly SidecarFileLock _authFileLock;
    private readonly OwnerOnlyFileReplacer _replacer;

    /// <summary>Creates a store over the real file system.</summary>
    public AuthFileCredentialStore()
        : this(new FileSystem(), SidecarFileLockTimeout)
    {
    }

    internal AuthFileCredentialStore(IFileSystem fileSystem, TimeSpan lockTimeout)
    {
        _fileSystem = fileSystem;
        _authFileLock = new SidecarFileLock(fileSystem, lockTimeout);
        _replacer = new OwnerOnlyFileReplacer(fileSystem);
    }

    /// <summary>
    /// Returns the entry named <paramref name="entry"/>, or <see langword="null"/> when the file or
    /// the entry is absent or the file is not valid JSON.
    /// </summary>
    public async Task<OAuthCredentialRecord?> ReadAsync(string home, string entry, CancellationToken cancellationToken)
    {
        var entries = await ReadEntriesAsync(Path.Combine(home, AuthFileName), cancellationToken).ConfigureAwait(false);
        return entries is not null && entries.TryGetValue(entry, out var stored) ? stored.ToRecord() : null;
    }

    /// <summary>
    /// Writes <paramref name="record"/> as <paramref name="entry"/>, keeping every other entry. A
    /// corrupt existing file is replaced rather than blocking a fresh sign-in.
    /// </summary>
    /// <remarks>
    /// The read and the rewrite run under the <see cref="SidecarFileLock"/> the gateway's token refresh
    /// also holds, so neither loses the other's entry. The file is swapped in whole and owner-only
    /// by <see cref="OwnerOnlyFileReplacer"/> (#2392).
    /// </remarks>
    /// <exception cref="IOException">Another writer kept the file locked, or the write failed.</exception>
    public Task SaveAsync(string home, string entry, OAuthCredentialRecord record, CancellationToken cancellationToken)
        => WriteAsync(home, entry, record, static _ => true, cancellationToken);

    /// <summary>
    /// Writes <paramref name="replacement"/> as <paramref name="entry"/> only while the file still
    /// holds <paramref name="expected"/> there. The comparison and the rewrite run under the same
    /// <see cref="SidecarFileLock"/> as <see cref="SaveAsync"/>.
    /// </summary>
    /// <exception cref="IOException">Another writer kept the file locked, or the write failed.</exception>
    public Task<bool> ReplaceAsync(
        string home,
        string entry,
        OAuthCredentialRecord expected,
        OAuthCredentialRecord replacement,
        CancellationToken cancellationToken)
        => WriteAsync(home, entry, replacement, current => current == expected, cancellationToken);

    private async Task<bool> WriteAsync(
        string home,
        string entry,
        OAuthCredentialRecord record,
        Func<OAuthCredentialRecord?, bool> accepts,
        CancellationToken cancellationToken)
    {
        var authPath = Path.Combine(home, AuthFileName);
        using var authFileLock = await _authFileLock.TryAcquireAsync(authPath, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException("auth.json stayed locked by another writer; the sign-in was not saved.");

        var entries = await ReadEntriesAsync(authPath, cancellationToken).ConfigureAwait(false)
            ?? new Dictionary<string, AuthFileEntry>(StringComparer.OrdinalIgnoreCase);
        if (!accepts(entries.TryGetValue(entry, out var current) ? current.ToRecord() : null))
            return false;

        entries[entry] = AuthFileEntry.From(record);
        cancellationToken.ThrowIfCancellationRequested();
        _replacer.Replace(authPath, JsonSerializer.Serialize(entries, WriteJsonOptions));
        return true;
    }

    private async Task<Dictionary<string, AuthFileEntry>?> ReadEntriesAsync(string authPath, CancellationToken cancellationToken)
    {
        if (!_fileSystem.File.Exists(authPath))
            return null;

        try
        {
            var json = await _fileSystem.File.ReadAllTextAsync(authPath, cancellationToken).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, AuthFileEntry>>(json, ReadJsonOptions);
            if (parsed is null)
                return null;

            // Entry names are case-insensitive, as in GatewayAuthManager: a later casing-only
            // duplicate wins, and re-signing in under another casing replaces the entry.
            var entries = new Dictionary<string, AuthFileEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, entry) in parsed)
                entries[name] = entry;
            return entries;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Auth entry matching GatewayAuthManager's internal format for auth.json compatibility.
    /// </summary>
    internal sealed class AuthFileEntry
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "oauth";

        [JsonPropertyName("refresh")]
        public string Refresh { get; set; } = string.Empty;

        [JsonPropertyName("access")]
        public string Access { get; set; } = string.Empty;

        [JsonPropertyName("expires")]
        public long Expires { get; set; }

        [JsonPropertyName("endpoint")]
        public string? Endpoint { get; set; }

        /// <summary>
        /// The GHE.com host that issued the credential (#4789); absent for github.com so legacy
        /// entries keep their exact shape. Round-tripping it keeps other instances' bindings intact
        /// whenever the CLI rewrites the file.
        /// </summary>
        [JsonPropertyName("host")]
        public string? Host { get; set; }

        public OAuthCredentialRecord ToRecord() => new(Type, Refresh, Access, Expires, Endpoint, Host);

        public static AuthFileEntry From(OAuthCredentialRecord record) => new()
        {
            Type = record.Type,
            Refresh = record.Refresh,
            Access = record.Access,
            Expires = record.ExpiresUnixMs,
            Endpoint = record.Endpoint,
            Host = record.Host
        };
    }
}
