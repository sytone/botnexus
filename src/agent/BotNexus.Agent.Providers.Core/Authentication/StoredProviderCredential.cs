using System.Text;
using System.Text.Json.Serialization;

namespace BotNexus.Agent.Providers.Core.Authentication;

/// <summary>
/// An immutable snapshot of one credential the host persisted for a provider instance (a sign-in
/// recorded by a login command). Provider packages receive snapshots so they can decide whether the
/// credential belongs to the instance's authority and how to refresh it, without seeing the host's
/// storage format.
/// </summary>
/// <param name="Type">The credential kind the sign-in recorded, for example <c>oauth</c>.</param>
/// <param name="Refresh">The long-lived credential used to obtain new access tokens; may be empty.</param>
/// <param name="Access">The short-lived access token; may be empty before the first refresh.</param>
/// <param name="ExpiresAtUnixMs">When <paramref name="Access"/> expires, in Unix milliseconds.</param>
/// <param name="Endpoint">The API endpoint the issuer advertised for this credential, if any.</param>
/// <param name="Host">The authority host that issued the credential, or <c>null</c> for the provider's default authority.</param>
/// <remarks>The tokens are excluded from serialization and from <see cref="object.ToString"/>.</remarks>
public sealed record StoredProviderCredential(
    string Type,
    [property: JsonIgnore] string Refresh,
    [property: JsonIgnore] string Access,
    long ExpiresAtUnixMs,
    string? Endpoint,
    string? Host)
{
    /// <summary>The credential kind recorded by an OAuth sign-in, which is refreshed before expiry.</summary>
    public const string OAuthType = "oauth";

    // An OAuth access token is exchanged this long before it expires, so a call never starts with a
    // token that lapses in flight.
    private const long RefreshLeewayMs = 60_000;

    /// <summary><c>true</c> when the sign-in is an OAuth sign-in.</summary>
    public bool IsOAuth => string.Equals(Type, OAuthType, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>true</c> when the sign-in is an OAuth sign-in that carries a refresh credential.</summary>
    public bool IsRefreshableOAuth => IsOAuth && !string.IsNullOrWhiteSpace(Refresh);

    /// <summary>
    /// <c>true</c> when this is an OAuth sign-in whose access token expires within a minute of
    /// <paramref name="now"/>. The common refresh rule; a provider policy may add its own conditions.
    /// </summary>
    /// <param name="now">The current time.</param>
    public bool IsNearExpiry(DateTimeOffset now) => IsOAuth && now.ToUnixTimeMilliseconds() >= ExpiresAtUnixMs - RefreshLeewayMs;

    // Records print every positional member; a credential that reaches a log line or an exception
    // message through a containing record must not carry its tokens with it.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Type = ").Append(Type)
            .Append(", ExpiresAtUnixMs = ").Append(ExpiresAtUnixMs)
            .Append(", Endpoint = ").Append(Endpoint)
            .Append(", Host = ").Append(Host);
        return true;
    }
}
