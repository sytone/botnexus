using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.ProviderExecution;

namespace BotNexus.Agent.Providers.Copilot.Fusion;

/// <summary>
/// Stamps the Fusion routing session onto concrete Copilot requests. Only a live
/// <see cref="CopilotFusionLease"/> bound to the prepared invocation may supply the header;
/// a caller-supplied value is rejected so no request can claim a routing session it was not issued.
/// </summary>
internal static class CopilotFusionSession
{
    public const string HeaderName = "Copilot-Session-Token";

    public static void RejectCallerToken(StreamOptions? options)
    {
        if (options?.Headers?.Keys.Any(static key => string.Equals(key, HeaderName, StringComparison.OrdinalIgnoreCase)) == true)
            throw new ProviderPreparationException();
    }

    public static void Apply(HttpRequestMessage request, StreamOptions? options)
    {
        request.Headers.Remove(HeaderName);
        if (ResolveToken(options) is { } token)
            request.Headers.TryAddWithoutValidation(HeaderName, token);
    }

    public static void Apply(IDictionary<string, string> headers, StreamOptions? options)
    {
        foreach (var key in headers.Keys.Where(static key => string.Equals(key, HeaderName, StringComparison.OrdinalIgnoreCase)).ToList())
            headers.Remove(key);
        if (ResolveToken(options) is { } token)
            headers[HeaderName] = token;
    }

    // A Fusion-prepared run must never fall back to an unattributed request: not when its lease has
    // expired, and not when the binding or run ends between the entry guard and the send (for example
    // during an asynchronous payload hook), which TryGetLease reports exactly like "no lease".
    private static string? ResolveToken(StreamOptions? options)
    {
        if (options?.PreparedInvocation is not { } invocation)
            return null;
        if (!invocation.TryGetLease<CopilotFusionLease>(out var lease))
            return invocation.IsLeasedBy<CopilotFusionLease>() ? throw new ProviderPreparationException() : null;
        return lease.TryGetSessionToken(out var token) ? token : throw new ProviderPreparationException();
    }
}
