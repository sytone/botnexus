using System.Text.RegularExpressions;
using Vogen;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// The GitHub authentication authority a Copilot provider instance signs in against: either
/// <c>github.com</c> (the default, including GitHub.com enterprise subscriptions) or one
/// GitHub Enterprise Cloud with data residency tenant on <c>SUBDOMAIN.ghe.com</c>.
/// </summary>
/// <remarks>
/// The authority decides where device codes are issued and polled, where the Copilot token is
/// exchanged, where entitlement and quota are read, and which advertised model endpoints may carry
/// the session token. Accepting a bare host or an https origin keeps operator input forgiving,
/// while rejecting userinfo, ports, paths, queries, fragments, plain http, lookalike suffixes and
/// the bare <c>ghe.com</c> apex stops a typo or a crafted value from widening that trust boundary.
/// The stored value is always the lower-case host.
/// </remarks>
[ValueObject<string>(conversions: Conversions.SystemTextJson)]
public readonly partial struct CopilotAuthority
{
    private const string GitHubDotComHost = "github.com";

    // One DNS label (the tenant subdomain) directly under ghe.com. Multi-label hosts such as
    // a.b.ghe.com are deliberately refused: GHE.com tenants are single-label subdomains, and
    // allowing more would let one tenant's authority vouch for hosts beneath another's.
    private static readonly Regex GheDotComHost = new(
        "^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\\.ghe\\.com$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // An https origin with nothing after the host but an optional trailing slash. Anything that
    // carries userinfo, a port, a path, a query or a fragment fails this match and is then rejected
    // by Validate because the remaining text is not a bare host.
    private static readonly Regex HttpsOrigin = new(
        "^https://([^/:?#@\\s]+)/?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>The github.com authority used whenever no host is configured.</summary>
    public static CopilotAuthority GitHub => From(GitHubDotComHost);

    /// <summary>
    /// <c>true</c> for github.com, whose endpoints and endpoint allowlist are unchanged from the
    /// pre-authority behaviour; <c>false</c> for a GHE.com tenant, whose endpoints are tenant-local.
    /// </summary>
    public bool IsGitHubDotCom => string.Equals(Value, GitHubDotComHost, StringComparison.Ordinal);

    /// <summary>
    /// Parses an optional configured host. A blank value means github.com so legacy configuration
    /// and credential entries without a host keep their existing meaning.
    /// </summary>
    /// <param name="host">The configured host, or <c>null</c>/blank for github.com.</param>
    /// <returns>The validated authority.</returns>
    /// <exception cref="ValueObjectValidationException">The host is not github.com or a single-label *.ghe.com host.</exception>
    public static CopilotAuthority FromOptional(string? host)
        => string.IsNullOrWhiteSpace(host) ? GitHub : From(host);

    private static Validation Validate(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return Validation.Invalid("CopilotAuthority cannot be null, empty, or whitespace.");

        return string.Equals(value, GitHubDotComHost, StringComparison.Ordinal) || GheDotComHost.IsMatch(value)
            ? Validation.Ok
            : Validation.Invalid(
                "CopilotAuthority must be github.com or a SUBDOMAIN.ghe.com host, given as a bare host or an https origin " +
                "without credentials, port, path, query or fragment.");
    }

    private static string NormalizeInput(string input)
    {
        if (input is null)
            return string.Empty;

        var trimmed = input.Trim().ToLowerInvariant();
        var origin = HttpsOrigin.Match(trimmed);
        return origin.Success ? origin.Groups[1].Value : trimmed;
    }
}
