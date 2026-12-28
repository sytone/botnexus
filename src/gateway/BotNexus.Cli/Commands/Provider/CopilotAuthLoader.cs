using System.Text.Json;
using System.Text.Json.Serialization;
using BotNexus.Agent.Providers.Copilot;
using BotNexus.Cli.Commands;
using BotNexus.Gateway.Configuration;

namespace BotNexus.Cli.Commands.Provider;

/// <summary>
/// Loads a selected GitHub Copilot provider-instance entry from <c>~/.botnexus/auth.json</c> and
/// turns it into a usable pair of credentials: the long-lived GitHub OAuth
/// token (required to call <c>/copilot_internal/user</c>) and a short-lived
/// Copilot session token (required to call the model endpoints). Auto-refreshes
/// the session token via <see cref="CopilotOAuth.RefreshAsync"/> when it is
/// missing or near expiry. Reuses <see cref="ProviderCommand.AuthFileEntry"/>
/// as the on-disk shape so reads and writes match the format the gateway
/// itself produces.
/// </summary>
internal static class CopilotAuthLoader
{
    private const string AuthFileName = "auth.json";
    private const string ConfigFileName = "config." + "json";
    private const string DefaultProviderKey = "github-copilot";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Resolves Copilot credentials from the BotNexus auth file under
    /// <paramref name="home"/>. Returns <see langword="null"/> if no entry
    /// exists for the selected <paramref name="providerInstance"/>. The returned record contains the
    /// GitHub OAuth token, a fresh Copilot session token, and the resolved API
    /// endpoint base URL. The auth file is rewritten with refreshed credentials
    /// when a token exchange occurs so the next CLI invocation reuses them.
    /// </summary>
    public static Task<CopilotResolvedAuth?> LoadAsync(
        string home,
        string providerInstance = DefaultProviderKey,
        CancellationToken cancellationToken = default)
        => LoadAsync(home, providerInstance, CopilotOAuth.RefreshAsync, cancellationToken);

    /// <summary>
    /// Refresh-injectable load used by <see cref="LoadAsync(string, string, CancellationToken)"/> and
    /// tests, so the whole read → host check → exchange → persist chain runs against a fake transport.
    /// </summary>
    internal static async Task<CopilotResolvedAuth?> LoadAsync(
        string home,
        string providerInstance,
        Func<OAuthCredentials, CancellationToken, Task<OAuthCredentials>> refresh,
        CancellationToken cancellationToken)
    {
        providerInstance = NormalizeProviderInstance(providerInstance);
        var configuredHost = await ReadConfiguredHostAsync(home, providerInstance, cancellationToken).ConfigureAwait(false);
        var authPath = Path.Combine(home, AuthFileName);
        if (!File.Exists(authPath))
        {
            return null;
        }

        Dictionary<string, ProviderCommand.AuthFileEntry> entries;
        try
        {
            var json = await File.ReadAllTextAsync(authPath, cancellationToken).ConfigureAwait(false);
            entries = JsonSerializer.Deserialize<Dictionary<string, ProviderCommand.AuthFileEntry>>(json, JsonOptions)
                ?? new Dictionary<string, ProviderCommand.AuthFileEntry>(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return null;
        }

        if (!entries.TryGetValue(providerInstance, out var entry))
        {
            return null;
        }

        var authority = ResolveBoundAuthority(providerInstance, configuredHost, entry.Host);

        // The GitHub OAuth token lives in Refresh; if that's empty (older auth.json
        // shape) Access doubles as the GitHub token until the first refresh.
        var githubToken = !string.IsNullOrWhiteSpace(entry.Refresh) ? entry.Refresh : entry.Access;
        if (string.IsNullOrWhiteSpace(githubToken))
        {
            return null;
        }

        // Refresh the Copilot session token when it's missing, near expiry, or
        // the endpoint hasn't been resolved yet. Mirrors GatewayAuthManager.
        var needsRefresh = string.IsNullOrWhiteSpace(entry.Access)
            || string.IsNullOrWhiteSpace(entry.Endpoint)
            || entry.Expires <= 0
            || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= entry.Expires - 60_000;

        if (needsRefresh)
        {
            var credentials = new OAuthCredentials(
                AccessToken: entry.Access,
                RefreshToken: githubToken,
                ExpiresAt: entry.Expires / 1000,
                ApiEndpoint: entry.Endpoint,
                Authority: authority.IsGitHubDotCom ? null : authority);

            var refreshed = await refresh(credentials, cancellationToken).ConfigureAwait(false);

            entry = new ProviderCommand.AuthFileEntry
            {
                Type = entry.Type,
                Refresh = refreshed.RefreshToken,
                Access = refreshed.AccessToken,
                Expires = refreshed.ExpiresAt * 1000,
                Endpoint = refreshed.ApiEndpoint ?? entry.Endpoint,
                Host = entry.Host
            };

            entries[providerInstance] = entry;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(authPath)!);
                await File.WriteAllTextAsync(authPath, JsonSerializer.Serialize(entries, JsonOptions), cancellationToken)
                    .ConfigureAwait(false);
                // #2392: the refreshed OAuth tokens just written must not be group/world readable.
                SecureFilePermissions.RestrictToOwner(authPath);
            }
            catch
            {
                // Non-fatal: even if we cannot persist, the in-memory tokens
                // remain usable for the current invocation.
            }

            githubToken = entry.Refresh;
        }

        // #4789: an enterprise session must never be pointed at a host outside its own tenant, so a
        // stored endpoint that fails the trust check is replaced by the tenant default rather than used.
        // A github.com session is equally refused a cached GHE.com endpoint, so its token never reaches a tenant.
        var apiEndpoint = authority.IsGitHubDotCom
            ? (CopilotAuthorityEndpoints.IsEnterpriseHostEndpoint(entry.Endpoint)
                ? throw new CopilotEndpointValidationException(authority)
                : entry.Endpoint)
            : CopilotAuthorityEndpoints.ResolveAdvertisedApiEndpoint(authority, entry.Endpoint)
                ?? throw new CopilotEndpointValidationException(authority);

        return new CopilotResolvedAuth(
            GitHubToken: githubToken,
            CopilotSessionToken: entry.Access,
            ApiEndpoint: apiEndpoint,
            ExpiresAtUnixMs: entry.Expires,
            Authority: authority);
    }

    /// <summary>
    /// Validates the instance type and returns the GitHub host bound to the instance in
    /// configuration (#4789), or <see langword="null"/> when none is set (github.com).
    /// </summary>
    private static async Task<string?> ReadConfiguredHostAsync(
        string home,
        string providerInstance,
        CancellationToken cancellationToken)
    {
        var document = await CliConfigMutation.ReadAsync(
            Path.Combine(home, ConfigFileName), cancellationToken).ConfigureAwait(false);
        var isDefault = string.Equals(providerInstance, DefaultProviderKey, StringComparison.OrdinalIgnoreCase);
        var configuredKey = FindProviderKey(document, providerInstance);

        if (!isDefault)
        {
            var hasCopilotType = configuredKey is not null &&
                document.TryGetString($"providers.{configuredKey}.type", out var providerType) &&
                string.Equals(providerType, DefaultProviderKey, StringComparison.OrdinalIgnoreCase);
            if (!hasCopilotType)
            {
                throw new InvalidOperationException(
                    $"Provider instance '{providerInstance}' is not configured with type '{DefaultProviderKey}'.");
            }
        }

        return ReadHost(document, configuredKey);
    }

    /// <summary>
    /// Returns the GitHub host saved for <paramref name="providerInstance"/>, or
    /// <see langword="null"/> when the instance is absent or has no host (github.com). Reads through
    /// the home-rooted configuration authority, so a SQLite-only home without a JSON projection
    /// still reports its binding (#4789). The canonical <c>github-copilot</c> instance
    /// also matches a legacy <c>providers.copilot</c> entry, as the gateway does.
    /// </summary>
    internal static async Task<string?> ReadSavedHostAsync(
        string configPath,
        string providerInstance,
        CancellationToken cancellationToken)
    {
        var document = await CliConfigMutation.ReadAsync(configPath, cancellationToken).ConfigureAwait(false);
        return ReadHost(document, FindProviderKey(document, providerInstance));
    }

    private static string? FindProviderKey(ConfigDocument document, string providerInstance)
        => document.FindEntryKey("providers", providerInstance)
           ?? (string.Equals(providerInstance, DefaultProviderKey, StringComparison.OrdinalIgnoreCase)
               ? document.FindEntryKey("providers", "copilot")
               : null);

    private static string? ReadHost(ConfigDocument document, string? providerKey)
        => providerKey is not null && document.TryGetString($"providers.{providerKey}.host", out var host)
            ? host
            : null;

    /// <summary>
    /// Binds a stored credential to its authority, failing closed before any token is sent when the
    /// configured host and the host recorded with the credential disagree. Legacy entries and
    /// configurations without a host both mean github.com.
    /// </summary>
    internal static CopilotAuthority ResolveBoundAuthority(string providerInstance, string? configuredHost, string? credentialHost)
    {
        if (!CopilotAuthority.TryFrom(string.IsNullOrWhiteSpace(configuredHost) ? "github.com" : configuredHost, out var configured))
        {
            throw new InvalidOperationException(
                $"Provider instance '{providerInstance}' has an invalid host. Use github.com or SUBDOMAIN.ghe.com.");
        }

        if (!CopilotAuthority.TryFrom(string.IsNullOrWhiteSpace(credentialHost) ? "github.com" : credentialHost, out var stored)
            || stored != configured)
        {
            throw new InvalidOperationException(
                $"The saved sign-in for provider instance '{providerInstance}' belongs to a different GitHub host than its configuration. " +
                $"Run 'botnexus provider copilot login --instance {providerInstance}' to sign in again.");
        }

        return configured;
    }

    internal static string NormalizeProviderInstance(string providerInstance)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerInstance);
        var normalized = providerInstance.Trim();
        return string.Equals(normalized, "copilot", StringComparison.OrdinalIgnoreCase)
            ? DefaultProviderKey
            : normalized;
    }
}

/// <summary>
/// Resolved Copilot credentials ready for use by the CLI diagnostic commands.
/// </summary>
internal sealed record CopilotResolvedAuth(
    string GitHubToken,
    string CopilotSessionToken,
    string? ApiEndpoint,
    long ExpiresAtUnixMs,
    CopilotAuthority Authority);
