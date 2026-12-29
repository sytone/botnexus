using System.Text.Json.Serialization;
using BotNexus.Agent.Providers.Core.Authentication;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// A single credential record from <c>auth.json</c>. Each instance is one snapshot: a reload or a
/// refresh replaces it, and reference identity is what proves which snapshot supplied a call.
/// </summary>
internal sealed class AuthFileEntry
{
    // Opaque per-snapshot reference: never hand the credential-bearing entry to callers.
    internal object ExecutionSupplier { get; } = new();

    // Process-local provenance only: never persisted, never changes inference selection.
    // Replacement/reload naturally discards it; successful refresh restores attribution.
    [JsonIgnore]
    internal bool AttributionUnavailable { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = StoredProviderCredential.OAuthType;

    [JsonPropertyName("refresh")]
    public string Refresh { get; set; } = string.Empty;

    [JsonPropertyName("access")]
    public string Access { get; set; } = string.Empty;

    [JsonPropertyName("expires")]
    public long Expires { get; set; }

    [JsonPropertyName("endpoint")]
    public string? Endpoint { get; set; }

    /// <summary>
    /// The authority host that issued this credential; absent for a provider's default authority so
    /// legacy entries keep their exact on-disk shape. The owning provider compares it with the
    /// instance's configured host before any use.
    /// </summary>
    [JsonPropertyName("host")]
    public string? Host { get; set; }

    /// <summary>The provider-neutral snapshot handed to provider policies.</summary>
    internal StoredProviderCredential ToStoredCredential() => new(Type, Refresh, Access, Expires, Endpoint, Host);

    /// <summary>Creates the entry that records a refreshed credential.</summary>
    internal static AuthFileEntry FromStoredCredential(StoredProviderCredential credential) => new()
    {
        Type = credential.Type,
        Refresh = credential.Refresh,
        Access = credential.Access,
        Expires = credential.ExpiresAtUnixMs,
        Endpoint = credential.Endpoint,
        Host = credential.Host,
    };
}
