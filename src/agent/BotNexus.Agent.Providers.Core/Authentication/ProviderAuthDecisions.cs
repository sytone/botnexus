using System.Text;
using System.Text.Json.Serialization;
using BotNexus.Agent.Providers.Core.AccountUsage;

namespace BotNexus.Agent.Providers.Core.Authentication;

/// <summary>
/// Why a provider refused an instance's credential. The host reports it as a failed credential
/// outcome and sends no credential.
/// </summary>
/// <param name="FailureClass">A stable, non-secret classification for health reporting.</param>
/// <param name="Message">The operator-facing message; must not echo hosts or credentials.</param>
/// <param name="Remedy">The action that resolves the rejection, logged for the operator.</param>
public sealed record ProviderCredentialRejection(string FailureClass, string Message, string Remedy);

/// <summary>What a policy needs to decide whether a stored credential identifies one account.</summary>
/// <param name="Credential">The selected stored credential.</param>
/// <param name="DistinctEquivalentCredentials">
/// Other stored credentials selected for the instance's equivalent keys that are not the same
/// snapshot as <paramref name="Credential"/>.
/// </param>
/// <param name="EquivalentKeys">
/// The other keys the host currently treats as this instance, after its ownership rules. A key the
/// provider declares equivalent but that another provider now owns is absent, so the policy never
/// shares an account scope with it.
/// </param>
public sealed record ProviderAccountEvidence(
    StoredProviderCredential Credential,
    IReadOnlyList<StoredProviderCredential> DistinctEquivalentCredentials,
    IReadOnlyList<string> EquivalentKeys);

/// <summary>
/// An attributable account: the provider that owns it, the scope it is reported under, the authority
/// that issued it and the token its account APIs accept.
/// </summary>
/// <param name="Provider">
/// The canonical type of the provider that attributed the account. Account discovery only presents the
/// credential to that provider's own services, never to another provider's.
/// </param>
/// <param name="Scope">The account scope; equivalent keys share one scope.</param>
/// <param name="IssuerHost">The issuing authority host, or <c>null</c> for the provider's default authority.</param>
/// <param name="AccountToken">
/// The part of the stored credential the provider's account APIs accept, chosen by the owning provider
/// because sign-ins store it differently. The host fingerprints it to detect rotation. A blank token
/// attributes nothing. Excluded from <see cref="object.ToString"/> and from serialization.
/// </param>
public sealed record ProviderAccountScope(string Provider, string Scope, string? IssuerHost, [property: JsonIgnore] string AccountToken)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Provider = ").Append(Provider)
            .Append(", Scope = ").Append(Scope)
            .Append(", IssuerHost = ").Append(IssuerHost);
        return true;
    }
}

/// <summary>What the host resolved for one provider call.</summary>
/// <param name="CredentialRejected"><c>true</c> when <see cref="IProviderAuthPolicy.Bind"/> refused the credential.</param>
/// <param name="Issuer">The stored credential that issued the resolved key, or <c>null</c> for declared or ambient keys.</param>
/// <param name="Account">The attributable account that supplied the key, or <c>null</c> when none is attributable.</param>
public sealed record ProviderExecutionEvidence(
    bool CredentialRejected,
    StoredProviderCredential? Issuer,
    ProviderAccountCredential? Account)
{
    /// <summary>
    /// Evidence for a call no credential is bound to. The host binds it before the resolved credential
    /// is bound, and alone when the call is released without one, so caller-supplied metadata never
    /// survives a resolution that produced a different credential.
    /// </summary>
    public static ProviderExecutionEvidence Unbound { get; } = new(CredentialRejected: true, Issuer: null, Account: null);
}

/// <summary>A policy's execution decision for one provider call.</summary>
/// <param name="Metadata">
/// Metadata stamped on the call; overrides the unbound defaults. Its keys must be among the
/// contributor's <see cref="IProviderAuthContributor.ExecutionMetadataKeys"/>.
/// </param>
/// <param name="WithholdCredential"><c>true</c> to send a blank key so no ambient fallback can apply.</param>
public sealed record ProviderExecutionBinding(
    IReadOnlyDictionary<string, object> Metadata,
    bool WithholdCredential)
{
    /// <summary>A binding that stamps nothing and keeps the credential.</summary>
    public static ProviderExecutionBinding Unchanged { get; } = new(new Dictionary<string, object>(), false);
}

/// <summary>Where and how an account-attributed provider call is executed.</summary>
/// <param name="Endpoint">The absolute API endpoint the call is sent to.</param>
/// <param name="AuthenticationMode">The provider's authentication mode for attributed calls, compared exactly.</param>
public sealed record ProviderExecutionRoute(string Endpoint, string AuthenticationMode);
