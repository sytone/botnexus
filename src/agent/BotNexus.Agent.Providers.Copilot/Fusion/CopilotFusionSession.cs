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
        var messages = model.Api == "github-copilot-messages" ? new InterruptedMessages() : null;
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
                        messages?.Observe(evt);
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
            var message = partial is null
                ? new AssistantMessage([], model.Api, model.Provider, model.Id, Usage.Empty(),
                    reason, error, null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                : partial with
                {
                    // Even fully streamed calls are never executed on an interrupted turn.
                    Content = messages?.Snapshot() ?? partial.Content.Where(block => block is not ToolCallContent).ToArray(),
                    StopReason = reason,
                    ErrorMessage = error
                };
            output.Push(new ErrorEvent(reason, message));
        }
    }

    // Messages partials append completed blocks in completion order, omitting open text.
    // Preserve the protocol indices and materialize an ordered snapshot only on interruption.
    private sealed class InterruptedMessages
    {
        private readonly Dictionary<int, System.Text.StringBuilder> _open = [];
        private readonly Dictionary<int, ContentBlock> _closed = [];

        public void Observe(AssistantMessageEvent evt)
        {
            switch (evt)
            {
                case TextDeltaEvent delta:
                    if (!_open.TryGetValue(delta.ContentIndex, out var text))
                        _open[delta.ContentIndex] = text = new();
                    text.Append(delta.Delta);
                    break;
                case TextEndEvent end when end.Partial.Content.LastOrDefault() is TextContent completed:
                    _open.Remove(end.ContentIndex);
                    _closed[end.ContentIndex] = completed;
                    break;
                case ThinkingEndEvent thinking when thinking.Partial.Content.LastOrDefault() is ThinkingContent thought:
                    _closed[thinking.ContentIndex] = thought;
                    break;
            }
        }

        public ContentBlock[] Snapshot()
        {
            foreach (var (index, text) in _open)
                _closed.TryAdd(index, new TextContent(text.ToString()));
            return _closed.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray();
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
