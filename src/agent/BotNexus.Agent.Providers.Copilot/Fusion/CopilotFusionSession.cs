using BotNexus.Agent.Providers.Core.Resilience;
using BotNexus.Agent.Providers.Core.Streaming;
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

    // ResponseHeadersRead finishes before the body. Keep the same lifetime through the
    // producer's terminal event, including WebSocket operations and any legitimate fallback.
    public static LlmStream Stream(LlmModel model, StreamOptions? options, Func<StreamOptions?, LlmStream> start)
    {
        if (options?.PreparedInvocation is not { } binding || binding.GetLiveLease<CopilotFusionLease>() is not { } lease)
            return start(options);

        AssistantMessage? partial = null;
        HashSet<string>? completedCalls = null;
        // Messages snapshots contain finalized blocks only. Accumulate open text once,
        // without rebuilding the entire reply for every delta as it streams.
        Dictionary<int, System.Text.StringBuilder>? openText = null;
        var output = new LlmStream();
        _ = ForwardAsync();
        return output;

        async Task ForwardAsync()
        {
            try
            {
                var lifetime = new ProviderAttemptLifetime(binding.Ended, lease.Ended, lease.CreateDeadline);
                await lifetime.RunAsync(options.CancellationToken, async token =>
                {
                    var source = start(options with { CancellationToken = token });
                    await foreach (var evt in source.WithCancellation(token).ConfigureAwait(false))
                    {
                        token.ThrowIfCancellationRequested();
                        ValidateSession(options);
                        partial = GetPartial(evt) ?? partial;
                        if (evt is ToolCallEndEvent end)
                            (completedCalls ??= new(StringComparer.Ordinal)).Add(end.ToolCall.Id);
                        if (model.Api == "github-copilot-messages" && evt is TextDeltaEvent delta)
                        {
                            openText ??= [];
                            if (!openText.TryGetValue(delta.ContentIndex, out var text))
                                openText[delta.ContentIndex] = text = new();
                            text.Append(delta.Delta);
                        }
                        else if (evt is TextEndEvent closed)
                            openText?.Remove(closed.ContentIndex);
                        output.Push(evt);
                        if (evt is DoneEvent or ErrorEvent) return true;
                    }
                    var result = await source.GetResultAsync().WaitAsync(token).ConfigureAwait(false);
                    ValidateSession(options);
                    output.End(result);
                    return true;
                }).ConfigureAwait(false);
            }
            catch (Exception) when (options.CancellationToken.IsCancellationRequested)
            {
                Finish(StopReason.Aborted, null);
            }
            catch (Exception ex) when (ex is ProviderPreparationException
                || binding.Ended.IsCancellationRequested || !lease.TryGetSessionToken(out _))
            {
                Finish(StopReason.Error, new ProviderPreparationException().Message);
            }
            catch (Exception ex)
            {
                output.EndFaulted(ex);
            }
        }

        void Finish(StopReason reason, string? error)
        {
            var content = partial?.Content.Where(block => block is not ToolCallContent call
                || completedCalls?.Contains(call.Id) == true).ToList() ?? [];
            if (openText is not null)
            {
                foreach (var (index, text) in openText.OrderBy(pair => pair.Key))
                    content.Insert(Math.Clamp(index, 0, content.Count), new TextContent(text.ToString()));
            }
            var message = partial is null
                ? new AssistantMessage([], model.Api, model.Provider, model.Id, Usage.Empty(),
                    reason, error, null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                : partial with
                {
                    Content = content,
                    StopReason = reason,
                    ErrorMessage = error
                };
            output.Push(new ErrorEvent(reason, message));
        }
    }

    internal static AssistantMessage? GetPartial(AssistantMessageEvent evt) => evt switch
    {
        StartEvent value => value.Partial,
        TextStartEvent value => value.Partial,
        TextDeltaEvent value => value.Partial,
        TextEndEvent value => value.Partial,
        ThinkingStartEvent value => value.Partial,
        ThinkingDeltaEvent value => value.Partial,
        ThinkingEndEvent value => value.Partial,
        ToolCallStartEvent value => value.Partial,
        ToolCallDeltaEvent value => value.Partial,
        ToolCallEndEvent value => value.Partial,
        WarningEvent value => value.Partial,
        _ => null
    };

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
        request.Options.Set(TransientHttpRetryHandler.AttemptLifetime,
            new ProviderAttemptLifetime(binding.Ended, lease.Ended, lease.CreateDeadline));
        request.Options.Set(TransientHttpRetryHandler.ValidateAttempt,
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
