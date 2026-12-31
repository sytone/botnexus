using System.Text.Json.Serialization;

namespace BotNexus.Agent.Providers.Core.AccountUsage;

/// <summary>
/// The host's locally stored sign-in for one provider account, scoped to the configured instance it
/// serves. Providers read account facts (quota, entitlement) with it; the token is excluded from
/// serialization and diagnostics.
/// </summary>
public sealed class ProviderAccountCredential
{
    /// <summary>Creates a credential scope.</summary>
    /// <param name="provider">The canonical type of the provider that attributed the account.</param>
    /// <param name="instance">The canonical configured instance the credential belongs to.</param>
    /// <param name="generation">A process-keyed, non-secret fingerprint that changes when the credential rotates.</param>
    /// <param name="token">The account credential; never serialized.</param>
    /// <param name="issuerHost">The authority host that issued <paramref name="token"/>, or <c>null</c> for the provider's default authority.</param>
    public ProviderAccountCredential(string provider, string instance, string generation, string token, string? issuerHost = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(instance);
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(token);
        Provider = provider;
        Instance = instance;
        Generation = generation;
        Token = token;
        IssuerHost = issuerHost;
    }

    /// <summary>
    /// The canonical type of the provider that attributed the account. A provider checks it so a
    /// credential is only ever presented to the provider that issued it.
    /// </summary>
    public string Provider { get; }

    /// <summary>The canonical configured instance.</summary>
    public string Instance { get; }

    /// <summary>Process-keyed, non-secret generation fingerprint; changes when the credential rotates.</summary>
    public string Generation { get; }

    /// <summary>The account credential, for provider account requests only; never serialize.</summary>
    [JsonIgnore]
    public string Token { get; }

    /// <summary>
    /// The authority host that issued <see cref="Token"/>, or <c>null</c> for the provider's default
    /// authority. Account requests must go to this authority only.
    /// </summary>
    public string? IssuerHost { get; }

    /// <summary>Safe diagnostic description containing no credential.</summary>
    public override string ToString() => "Provider account credential";
}
