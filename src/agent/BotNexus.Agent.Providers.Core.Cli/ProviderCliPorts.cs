using System.Text;
using Spectre.Console;

namespace BotNexus.Agent.Providers.Core.Cli;

/// <summary>
/// Resolves the BotNexus home directory a provider command operates on, applying the same
/// <c>--target</c> / <c>BOTNEXUS_HOME</c> / default precedence as every other CLI command.
/// </summary>
public interface IProviderCliHome
{
    /// <summary>Returns the absolute home directory for the supplied <c>--target</c> value.</summary>
    /// <param name="target">The raw <c>--target</c> option value; <see langword="null"/> when omitted.</param>
    string Resolve(string? target);
}

/// <summary>
/// Console output for provider commands. Provider code writes through this port so the host keeps
/// control of where output goes and how untrusted text is escaped and redacted.
/// </summary>
public interface IProviderCliDisplay
{
    /// <summary>
    /// The console to write to. Read it at the point of writing rather than caching it, so the host
    /// can redirect output for the duration of a command.
    /// </summary>
    IAnsiConsole Console { get; }

    /// <summary>
    /// Makes untrusted text safe to interpolate into Spectre markup: terminal escape sequences and
    /// control characters are removed and markup characters are escaped.
    /// </summary>
    /// <param name="value">Text from a server, a file or the operator.</param>
    string Safe(string value);

    /// <summary>
    /// Projects a URL for display, removing credentials, query strings and other secret-bearing
    /// parts. The result still needs <see cref="Safe"/> before it is used in markup.
    /// </summary>
    /// <param name="url">The URL to show.</param>
    string ProjectUrl(string url);

    /// <summary>
    /// Projects an exception or transport message for display, redacting secret-shaped values and
    /// URLs embedded in it. The result still needs <see cref="Safe"/> before it is used in markup.
    /// </summary>
    /// <param name="message">The message to show.</param>
    string ProjectMessage(string message);
}

/// <summary>
/// Read-only view of the provider section of the live BotNexus configuration. Reads go through
/// the host's configuration authority, so a SQLite-only home without a JSON projection is read the
/// same way as any other.
/// </summary>
public interface IProviderConfigurationReader
{
    /// <summary>Reads the current provider configuration for <paramref name="home"/>.</summary>
    /// <param name="home">The BotNexus home directory.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IProviderConfigurationSnapshot> ReadAsync(string home, CancellationToken cancellationToken);
}

/// <summary>A point-in-time view of the configured provider instances.</summary>
public interface IProviderConfigurationSnapshot
{
    /// <summary>
    /// Returns the stored key of the provider instance named <paramref name="instance"/> (matched
    /// case-insensitively), or <see langword="null"/> when no such instance is configured.
    /// </summary>
    /// <param name="instance">The provider instance name.</param>
    string? FindProviderKey(string instance);

    /// <summary>
    /// Returns the string setting <paramref name="setting"/> of the provider stored under
    /// <paramref name="providerKey"/>, or <see langword="null"/> when it is absent or not a string.
    /// </summary>
    /// <param name="providerKey">A key returned by <see cref="FindProviderKey"/>.</param>
    /// <param name="setting">The setting name, for example <c>type</c> or <c>host</c>.</param>
    string? GetSetting(string providerKey, string setting);
}

/// <summary>
/// The host's store of OAuth sign-ins (<c>auth.json</c> under the BotNexus home). Entries are
/// keyed by provider instance name and the store keeps every other entry intact on each write.
/// </summary>
public interface IOAuthCredentialStore
{
    /// <summary>
    /// Returns the entry stored under <paramref name="entry"/>, or <see langword="null"/> when the
    /// store does not exist, cannot be parsed or has no such entry.
    /// </summary>
    /// <param name="home">The BotNexus home directory.</param>
    /// <param name="entry">The entry key, normally the provider instance name.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<OAuthCredentialRecord?> ReadAsync(string home, string entry, CancellationToken cancellationToken);

    /// <summary>
    /// Writes <paramref name="record"/> under <paramref name="entry"/>, preserving every other entry
    /// and restricting the file to its owner. An unreadable existing store is replaced.
    /// </summary>
    /// <param name="home">The BotNexus home directory; created when missing.</param>
    /// <param name="entry">The entry key, normally the provider instance name.</param>
    /// <param name="record">The credentials to store.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task SaveAsync(string home, string entry, OAuthCredentialRecord record, CancellationToken cancellationToken);

    /// <summary>
    /// Writes <paramref name="replacement"/> under <paramref name="entry"/> only while the entry still
    /// holds <paramref name="expected"/>, so a sign-in that completed while a refresh derived from
    /// <paramref name="expected"/> was in flight is never overwritten by it.
    /// </summary>
    /// <param name="home">The BotNexus home directory.</param>
    /// <param name="entry">The entry key, normally the provider instance name.</param>
    /// <param name="expected">The stored sign-in the replacement was derived from.</param>
    /// <param name="replacement">The credentials to store.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns><see langword="true"/> when the replacement was stored; <see langword="false"/> when the entry changed or is gone.</returns>
    Task<bool> ReplaceAsync(
        string home,
        string entry,
        OAuthCredentialRecord expected,
        OAuthCredentialRecord replacement,
        CancellationToken cancellationToken);
}

/// <summary>One stored OAuth sign-in.</summary>
/// <param name="Type">The entry kind, normally <c>oauth</c>.</param>
/// <param name="Refresh">The long-lived token used to obtain new access tokens.</param>
/// <param name="Access">The short-lived access token.</param>
/// <param name="ExpiresUnixMs">When <paramref name="Access"/> expires, in Unix milliseconds; 0 when unknown.</param>
/// <param name="Endpoint">The API endpoint the sign-in resolved, when the provider reports one.</param>
/// <param name="Host">The identity host that issued the sign-in, when it is not the provider's default.</param>
public sealed record OAuthCredentialRecord(
    string Type,
    string Refresh,
    string Access,
    long ExpiresUnixMs,
    string? Endpoint,
    string? Host)
{
    // The generated member printing would put both tokens into ToString, and so into any log line
    // or failure message that formats the record.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Type = {Type}, Refresh = redacted, Access = redacted, ExpiresUnixMs = {ExpiresUnixMs}, ");
        builder.Append($"Endpoint = {Endpoint}, Host = {Host}");
        return true;
    }
}
