using System.Collections.ObjectModel;

namespace BotNexus.Agent.Providers.Core.ProviderServices;

/// <summary>
/// A provider service resolved for one provider instance: where to call it and how to authenticate.
/// </summary>
/// <param name="Endpoint">
/// The absolute service endpoint, fixed when the binding is created. Callers must send requests only
/// to this endpoint.
/// </param>
/// <param name="GetCredentialAsync">
/// Resolves the credential to present to <see cref="Endpoint"/>, at the time of use. Returns
/// <c>null</c> when no credential is available or when the instance's current credential must not
/// be presented to this endpoint (for example, the instance was re-authorised against another
/// authority after the binding was created). A <c>null</c> result means "send nothing", never
/// "fall back to another credential".
/// </param>
public sealed record ProviderServiceBinding(
    string Endpoint,
    Func<CancellationToken, Task<string?>> GetCredentialAsync)
{
    /// <summary>
    /// Extra request headers the provider's service requires besides the credential (for example a
    /// host or toolset selector). Callers send them verbatim to <see cref="Endpoint"/> only, and never
    /// let them replace the credential header. Empty when the service needs none.
    /// </summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = ReadOnlyDictionary<string, string>.Empty;
}
