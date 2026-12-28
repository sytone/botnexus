using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// Resolves the bearer credential a Copilot transport presents. Ambient environment tokens
/// (<c>COPILOT_GITHUB_TOKEN</c>, <c>GH_TOKEN</c>, <c>GITHUB_TOKEN</c>) are github.com credentials, so
/// they are never admitted for a model whose endpoint is on a GHE.com tenant (#4789). When the host
/// resolves no credential for a tenant instance, for example after a host mismatch, the request
/// fails for lack of a key instead of carrying an unrelated token to the tenant.
/// </summary>
internal static class CopilotCredentialPolicy
{
    /// <summary>
    /// Returns the declared credential, or the ambient one only when the model endpoint is not on a
    /// GHE.com tenant. github.com instances keep the existing <see cref="ProviderCredentialResolver"/> policy.
    /// </summary>
    public static ResolvedProviderCredential Resolve(LlmModel model, string? declaredApiKey, ILogger? logger)
        => declaredApiKey is null && DeniesAmbient(model)
            ? new ResolvedProviderCredential(string.Empty, CredentialSource.None)
            : ProviderCredentialResolver.Resolve(model.Provider, declaredApiKey, logger);

    /// <summary>
    /// Returns options whose credential is an explicit blank declaration when none was supplied for
    /// a tenant model, so a shared stream engine that resolves credentials itself cannot reach the
    /// ambient fallback. Any other options are returned unchanged.
    /// </summary>
    public static StreamOptions? WithoutAmbientFallback(LlmModel model, StreamOptions? options)
        => options?.ApiKey is null && DeniesAmbient(model)
            ? (options ?? new StreamOptions()) with { ApiKey = string.Empty }
            : options;

    // Only suppresses a fallback; it never grants trust. Authority binding itself comes from the
    // instance's registered authority, not from this URL check.
    private static bool DeniesAmbient(LlmModel model) => IsTenantEndpoint(model.BaseUrl);

    // Shared with CopilotExecutionAuthority: a github.com credential never goes to a tenant endpoint.
    internal static bool IsTenantEndpoint(string? baseUrl)
        => Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            && (uri.Host.EndsWith(".ghe.com", StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Host, "ghe.com", StringComparison.OrdinalIgnoreCase));
}
