using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Copilot.Headers;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.Utilities;

namespace BotNexus.Agent.Providers.Copilot.Fusion;

/// <summary>
/// Stamps the Fusion routing session onto concrete Copilot requests. Only a live
/// <see cref="CopilotFusionLease"/> bound to the prepared invocation may supply the header;
/// a caller-supplied value is rejected so no request can claim a routing session it was not issued.
/// </summary>
internal static class CopilotFusionSession
{
    public const string HeaderName = "Copilot-Session-Token";
    public const string CallRoleHeaderName = "X-Copilot-Fusion-Call-Role";

    public static void RejectCallerToken(StreamOptions? options)
    {
        if (options?.Headers?.Keys.Any(IsSessionHeader) == true)
            throw new ProviderPreparationException();
    }

    public static void ValidateImageInput(LlmModel model, Context context, StreamOptions? options)
    {
        if (options?.PreparedInvocation?.GetLiveLease<CopilotFusionLease>() is not null
            && CopilotHeaders.HasVisionInput(context.Messages) && !ImageModalityGuard.SupportsImages(model))
            throw new ProviderPreparationException();
    }

    public static void ValidateSession(StreamOptions? options) => _ = Resolve(options);

    public static void Apply(HttpRequestMessage request, StreamOptions? options)
    {
        request.Headers.Remove(HeaderName);
        request.Headers.Remove(CallRoleHeaderName);
        if (options?.Headers is not null)
        {
            foreach (var key in options.Headers.Keys.Where(IsSessionHeader).ToList())
                options.Headers.Remove(key);
        }
        if (Resolve(options) is not { } session)
            return;
        var binding = options?.PreparedInvocation ?? throw new ProviderPreparationException();
        var lease = binding.GetLiveLease<CopilotFusionLease>() ?? throw new ProviderPreparationException();
        request.Options.Set(BotNexus.Agent.Providers.Core.Resilience.TransientHttpRetryHandler.AttemptLifetime,
            new BotNexus.Agent.Providers.Core.Resilience.ProviderAttemptLifetime(binding.Ended, lease.Ended, lease.CreateDeadline));
        request.Options.Set(BotNexus.Agent.Providers.Core.Resilience.TransientHttpRetryHandler.ValidateAttempt,
            () => ValidateSession(options));
        request.Headers.TryAddWithoutValidation(HeaderName, session.Token);
        if (session.Role is not null)
            request.Headers.TryAddWithoutValidation(CallRoleHeaderName, session.Role);
    }

    public static void Apply(IDictionary<string, string> headers, StreamOptions? options)
    {
        foreach (var key in headers.Keys.Where(IsSessionHeader).ToList())
            headers.Remove(key);
        if (Resolve(options) is not { } session)
            return;
        headers[HeaderName] = session.Token;
        if (session.Role is not null)
            headers[CallRoleHeaderName] = session.Role;
    }

    private static bool IsSessionHeader(string key)
        => string.Equals(key, HeaderName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, CallRoleHeaderName, StringComparison.OrdinalIgnoreCase);

    // A Fusion-prepared run whose lease has expired must not fall back to an unattributed request.
    private static (string Token, string? Role)? Resolve(StreamOptions? options)
    {
        if (options?.PreparedInvocation is not { } invocation || invocation.GetLiveLease<CopilotFusionLease>() is not { } lease)
            return null;
        return lease.TryGetSessionToken(out var token) ? (token, lease.CallRole) : throw new ProviderPreparationException();
    }
}
