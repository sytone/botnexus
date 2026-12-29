namespace BotNexus.Agent.Providers.Core.Authentication;

/// <summary>
/// The authentication rules a provider applies to one of its instances. The host consults the policy
/// before any stored or ambient credential is used, so a credential issued by one authority is never
/// presented to another.
/// </summary>
public interface IProviderAuthPolicy
{
    /// <summary>
    /// <c>true</c> when ambient credentials (environment variables) may stand in for a missing stored
    /// credential. A policy bound to a private authority returns <c>false</c> so public tokens never
    /// reach it; an explicitly declared credential is still used.
    /// </summary>
    bool AllowsAmbientCredentials { get; }

    /// <summary>
    /// The authentication mode whose calls carry a verifiable account identity, or <c>null</c> when
    /// the provider attributes no calls to an account.
    /// </summary>
    string? ExchangedAuthenticationMode { get; }

    /// <summary>
    /// <c>true</c> when an OAuth credential is only usable once an exchange has advertised its API
    /// endpoint, so a stored credential with no recorded endpoint is refreshed before use. A provider
    /// with a fixed API endpoint returns <c>false</c> and its credential is refreshed only near expiry.
    /// </summary>
    bool RequiresAdvertisedEndpoint { get; }

    /// <summary>
    /// Checks the instance configuration and, when given, the stored credential against each other.
    /// Returns <c>null</c> when the credential may be used, otherwise the rejection to report; a
    /// rejected instance sends no credential at all.
    /// </summary>
    /// <param name="credential">The selected stored credential, or <c>null</c> to check only the configuration.</param>
    ProviderCredentialRejection? Bind(StoredProviderCredential? credential);

    /// <summary>
    /// Returns the API endpoint the instance's calls go to, or <c>null</c> when there is no override
    /// or the candidate is outside the instance's authority (fail closed). Only called after
    /// <see cref="Bind"/> accepted <paramref name="credential"/>.
    /// </summary>
    /// <param name="credential">The selected stored credential, or <c>null</c> when none is stored.</param>
    string? ResolveApiEndpoint(StoredProviderCredential? credential);

    /// <summary>
    /// Exchanges an expiring stored credential for a fresh one issued by the same authority. Failures
    /// surface as exceptions, which the host records as a refresh failure.
    /// </summary>
    /// <param name="credential">The credential to refresh, already accepted by <see cref="Bind"/>.</param>
    /// <param name="cancellationToken">Cancellation for the exchange.</param>
    /// <returns>The refreshed credential, keeping the issuing authority.</returns>
    Task<StoredProviderCredential> RefreshAsync(StoredProviderCredential credential, CancellationToken cancellationToken);

    /// <summary>
    /// Decides whether a stored credential identifies a single account of this instance, and the
    /// scope that account is reported under. Returns <c>null</c> when the account is not attributable.
    /// </summary>
    /// <param name="evidence">The credential and any distinct credentials stored under equivalent keys.</param>
    ProviderAccountScope? BindAccount(ProviderAccountEvidence evidence);

    /// <summary>
    /// Returns the execution metadata for a call made with the resolved credential, and whether the
    /// credential must be withheld because it cannot be bound to its authority.
    /// </summary>
    /// <param name="evidence">What the host resolved for this call.</param>
    ProviderExecutionBinding BindExecution(ProviderExecutionEvidence evidence);

    /// <summary>
    /// Returns the configuration errors for this instance, phrased for the operator and prefixed with
    /// <paramref name="configurationPath"/>. Empty when the configuration is valid.
    /// </summary>
    /// <param name="configurationPath">The instance's configuration path, for example <c>providers.work</c>.</param>
    IReadOnlyList<string> ValidateConfiguration(string configurationPath);
}
