namespace BotNexus.Agent.Providers.Core.ProviderServices;

/// <summary>
/// A resolved provider credential together with the authority that issued it, so a provider can
/// refuse to present a credential to an endpoint outside that authority.
/// </summary>
/// <param name="ApiKey">The credential, or <c>null</c> when none is available.</param>
/// <param name="Issuer">
/// The stored sign-in that issued <see cref="ApiKey"/>, or <c>null</c> when the credential did not
/// come from a stored sign-in (for example an API key from configuration). Providers that bind
/// credentials to an authority treat <c>null</c> as "issued by the configured authority".
/// </param>
public sealed record ProviderCredential(string? ApiKey, ProviderCredentialIssuer? Issuer);

/// <summary>
/// The stored sign-in that issued a <see cref="ProviderCredential"/>.
/// </summary>
/// <param name="Host">
/// The authority host recorded with the sign-in, or <c>null</c> when the sign-in predates host
/// recording (the provider decides what a missing host means).
/// </param>
public sealed record ProviderCredentialIssuer(string? Host);
