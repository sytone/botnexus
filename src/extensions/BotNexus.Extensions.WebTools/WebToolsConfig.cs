using System.Text.Json.Serialization;

namespace BotNexus.Extensions.WebTools;

/// <summary>
/// Configuration for the Web Tools extension.
/// </summary>
public sealed class WebToolsConfig
{
    /// <summary>Search provider configuration.</summary>
    [JsonPropertyName("search")]
    public WebSearchConfig? Search { get; set; }

    /// <summary>Fetch tool configuration.</summary>
    [JsonPropertyName("fetch")]
    public WebFetchConfig? Fetch { get; set; }
}

/// <summary>
/// Configuration for the web search provider.
/// </summary>
public sealed class WebSearchConfig
{
    /// <summary>
    /// The <see cref="Provider"/> value that selects web search served by the agent's own model
    /// provider, authenticated with that provider's credential, instead of a separately keyed engine.
    /// </summary>
    public const string ProviderHostedSearch = "provider";

    /// <summary>
    /// Search provider: "brave", "tavily", "bing", "microsoft", or <see cref="ProviderHostedSearch"/>.
    /// Default: "brave".
    /// </summary>
    [JsonPropertyName("provider")]
    public string Provider { get; set; } = "brave";

    /// <summary>
    /// Whether <see cref="Provider"/> selects search served by the agent's provider, which needs no
    /// API key of its own and never follows redirects with the provider's credential.
    /// </summary>
    [JsonIgnore]
    public bool UsesProviderHostedSearch
        => string.Equals(Provider, ProviderHostedSearch, StringComparison.OrdinalIgnoreCase);

    /// <summary>API key for the search provider. Supports ${env:VAR} syntax.</summary>
    [JsonPropertyName("apiKey")]
    public string? ApiKey { get; set; }

    /// <summary>Maximum number of results to return. Default: 5.</summary>
    [JsonPropertyName("maxResults")]
    public int MaxResults { get; set; } = 5;
}

/// <summary>
/// Configuration for the web fetch tool.
/// </summary>
public sealed class WebFetchConfig
{
    /// <summary>Maximum content length in characters. Default: 20000.</summary>
    [JsonPropertyName("maxLengthChars")]
    public int MaxLengthChars { get; set; } = 20_000;

    /// <summary>HTTP timeout in seconds. Default: 30.</summary>
    [JsonPropertyName("timeoutSeconds")]
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>User-Agent header for HTTP requests.</summary>
    [JsonPropertyName("userAgent")]
    public string UserAgent { get; set; } = "BotNexus/1.0 (compatible; bot)";

    /// <summary>
    /// When <see langword="false" /> (the default), requests to private, loopback, link-local,
    /// IMDS, and reserved IP ranges are rejected in <c>PrepareArgumentsAsync</c> to prevent
    /// Server-Side Request Forgery (SSRF) attacks.
    /// Set to <see langword="true" /> only for self-hosted deployments where agents need
    /// to reach services on private networks.
    /// </summary>
    [JsonPropertyName("allowPrivateNetworks")]
    public bool AllowPrivateNetworks { get; set; } = false;

    /// <summary>
    /// Additional hostnames (exact match, case-insensitive) that are always blocked,
    /// even when <see cref="AllowPrivateNetworks" /> is <see langword="true" />.
    /// Useful for blocking known-internal hostnames that resolve to public IPs.
    /// Example: <c>["internal.corp.example", "secrets.internal"]</c>
    /// </summary>
    [JsonPropertyName("additionalBlockedHosts")]
    public IReadOnlyList<string> AdditionalBlockedHosts { get; set; } = [];

    /// <summary>
    /// Maximum number of bytes read from a fetched response body before the read is aborted.
    /// The fetched URL is fully agent/attacker-controlled, so an oversized or maliciously
    /// streamed body must be capped <em>during</em> the read (not truncated after buffering the
    /// whole thing) to prevent an out-of-memory denial of service on the gateway. Default: 16 MiB.
    /// </summary>
    [JsonPropertyName("maxResponseBytes")]
    public long MaxResponseBytes { get; set; } = 16L * 1024 * 1024;
}
