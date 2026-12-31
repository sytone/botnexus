using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Core.Diagnostics;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Utilities;
using BotNexus.Gateway.Abstractions.Security;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.Core.Streaming;

/// <summary>
/// Shared streaming engine for the OpenAI and Copilot Responses providers.
/// <para>
/// The two Responses providers were ~97% character-identical god-classes. Their only genuine
/// behavioral deltas are captured by <see cref="ResponsesTransportProfile"/>:
/// (a) always-on vs conditional dynamic-header decoration,
/// (b) Copilot response-header telemetry,
/// (c) Copilot's stricter HTTP error projection,
/// plus the project-internal request builder / stream parser supplied as delegates. Everything else —
/// the request loop, message/tool conversion (via <see cref="ResponsesMessageConverter"/>), and the
/// error/abort emit shapes — lives here once (step 6/6 of #1377). Each provider collapses to a thin
/// shell that constructs a profile and calls <see cref="StreamAsync"/>.
/// </para>
/// <para>
/// The reasoning <c>{ effort: "none" }</c> fallback delta is encapsulated inside each provider's own
/// request builder (a <c>model.Provider == "github-copilot"</c> check), not here.
/// </para>
/// </summary>
public static class ResponsesStreamEngine
{
    // Total / per-frame caps for the untrusted SSE success body. Mirrors the merged Copilot guard
    // (#1668) so all engines agree on a legitimate body size; bounds an unbounded body or a single
    // never-terminating data: line before it can exhaust memory (#1685). 16 MiB total / 8 MiB frame.
    private const long MaxResponseBytes = BoundedHttpContent.DefaultMaxResponseBytes;
    private const long MaxFrameBytes = 8L * 1024 * 1024;
    // Error bodies are far smaller than success streams; cap them tighter so a hostile non-2xx body
    // cannot be buffered into a string before the throw.
    private const long ErrorBodyLimitBytes = 64L * 1024;
    /// <summary>
    /// Builds the canonical Responses <see cref="LlmStream"/> for a provider: starts the activity
    /// span, runs the request loop on a background task, and routes cancellation/errors to the shared
    /// abort/error emit shapes. Mirrors the (now-removed) per-provider <c>Stream</c> body.
    /// </summary>
    public static LlmStream StreamAsync(
        ResponsesTransportProfile profile,
        HttpClient httpClient,
        ILogger logger,
        LlmModel model,
        Context context,
        StreamOptions? options)
        => StreamAsync(profile, httpClient, logger, model, context, options, TaskScheduler.Default);

    // Per-call scheduling allows cancellation before dispatch to be exercised without changing
    // the process-wide thread pool or affecting other streams.
    internal static LlmStream StreamAsync(
        ResponsesTransportProfile profile,
        HttpClient httpClient,
        ILogger logger,
        LlmModel model,
        Context context,
        StreamOptions? options,
        TaskScheduler producerScheduler)
    {
        var stream = new LlmStream();
        _ = ProduceAsync(profile, httpClient, logger, stream, model, context, options, producerScheduler);
        return stream;
    }

    /// <summary>Run a fallback transport on the original stream so retries and terminal state have one owner.</summary>
    public static Task ProduceAsync(ResponsesTransportProfile profile, HttpClient httpClient, ILogger logger,
        LlmStream stream, LlmModel model, Context context, StreamOptions? options, TaskScheduler? producerScheduler = null)
    {
        var ct = options?.CancellationToken ?? CancellationToken.None;

        // The producer owns terminal completion even when cancellation precedes dispatch.
        // Only request work is cancelable; scheduling must not bypass the abort handler.
        return Task.Factory.StartNew(async () =>
        {
            using var activity = ProviderDiagnostics.Source.StartActivity(profile.ActivityName, ActivityKind.Client);
            activity?.SetTag("botnexus.provider.name", model.Provider);
            activity?.SetTag("botnexus.model", model.Id);
            activity?.SetTag("botnexus.model.api", model.Api);

            try
            {
                ct.ThrowIfCancellationRequested();
                await StreamCoreAsync(profile, httpClient, logger, stream, model, context, options, ct);
                activity?.SetStatus(ActivityStatusCode.Ok);
            }
            catch (OperationCanceledException)
            {
                EmitAborted(stream, profile.Api, model);
                activity?.SetStatus(ActivityStatusCode.Error, "Operation canceled");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "{Api} stream failed for model {Model}", profile.Api, model.Id);
                EmitError(stream, profile.Api, model, ex.Message);
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            }
        }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, producerScheduler ?? TaskScheduler.Default).Unwrap();
    }

    private static async Task StreamCoreAsync(
        ResponsesTransportProfile profile,
        HttpClient httpClient,
        ILogger logger,
        LlmStream stream,
        LlmModel model,
        Context context,
        StreamOptions? options,
        CancellationToken ct)
    {
        string? apiKey = null;
        if (profile.ResolveApiKey)
        {
            var credential = ProviderCredentialResolver.Resolve(model.Provider, options?.ApiKey, logger);
            apiKey = credential.Value;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new InvalidOperationException(
                    $"No API key for {model.Provider}. Set credentials before using model '{model.Id}'.");
            }
        }

        var messages = MessageTransformer.TransformMessages(context.Messages, model);
        var payload = profile.BuildPayload(model, context.SystemContext, messages, context.Tools, options);

        if (options?.OnPayload is not null)
        {
            var modified = await options.OnPayload(payload, model);
            if (modified is JsonObject obj)
                payload = obj;
        }

        payload.EnforceToolFree(options?.ToolChoiceMode);

        var requestUri = profile.BuildRequestUri?.Invoke(model) ?? new Uri($"{model.BaseUrl.TrimEnd('/')}/responses");
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        if (profile.AuthenticateRequest is null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        if (model.Headers is not null)
        {
            foreach (var (key, value) in model.Headers)
                request.Headers.TryAddWithoutValidation(key, value);
        }

        // Header decoration differs per transport (shared contributors vs provider-owned). The
        // original providers pass the untransformed context.Messages for vision detection here.
        profile.DecorateHeaders(request, model, context.Messages, options);

        if (options?.Headers is not null)
        {
            foreach (var (key, value) in options.Headers)
                request.Headers.TryAddWithoutValidation(key, value);
        }

        if (profile.AuthenticateRequest is not null)
            await profile.AuthenticateRequest(request, ct).ConfigureAwait(false);

        stream.TrackRequest(request);
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        profile.OnResponseHeaders?.Invoke(response);
        if (!response.IsSuccessStatusCode)
        {
            string errorBody;
            try
            {
                errorBody = await BoundedHttpContent.ReadStringWithLimitAsync(
                    response.Content, ErrorBodyLimitBytes, ct);
            }
            catch (ResponseContentTooLargeException)
            {
                errorBody = $"<error body exceeded {ErrorBodyLimitBytes} bytes and was discarded>";
            }
            // #2881: the untrusted provider error body is about to become a persisted, user-visible
            // exception message. Hand the profile's redactor down so ProviderHttpErrorHelper can
            // scrub it at the single choke point. Typed local rather than an inline member access so
            // the redaction seam is visible in this file to reader and fence alike.
            ISecretRedactor? secretRedactor = profile.SecretRedactor;
            profile.ThrowForError(response, errorBody, secretRedactor);
        }

        using var responseStream = await response.Content.ReadAsStreamAsync(ct);
        // Bound the untrusted SSE body before a byte reaches the parser: every byte the StreamReader
        // consumes flows through the ByteCountingStream, so an unbounded body or a never-terminating
        // data: line trips the cap regardless of buffering (#1685). Caller owns the inner stream.
        using var boundedStream = new ByteCountingStream(
            responseStream,
            MaxResponseBytes,
            MaxFrameBytes,
            leaveOpen: true,
            idleTimeout: StreamIdleTimeout.Resolve(options));
        using var reader = new StreamReader(boundedStream, Encoding.UTF8);
        await profile.Parse(
            stream, reader, model, options, profile.Api,
            (s, m, msg, partial) => EmitError(s, profile.Api, m, msg, partial),
            ct);
    }

    /// <summary>
    /// Pushes the canonical error event/end for a failed Responses turn, optionally carrying any
    /// partial content already streamed.
    /// </summary>
    public static void EmitError(
        LlmStream stream,
        string api,
        LlmModel model,
        string errorMessage,
        IReadOnlyList<ContentBlock>? partialContent = null)
    {
        var message = new AssistantMessage(
            Content: partialContent?.ToList() ?? [],
            Api: api,
            Provider: model.Provider,
            ModelId: model.Id,
            Usage: Usage.Empty(),
            StopReason: StopReason.Error,
            ErrorMessage: errorMessage,
            ResponseId: null,
            Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        stream.Push(new ErrorEvent(StopReason.Error, message));
        stream.End(message);
    }

    /// <summary>
    /// Pushes the canonical terminal event/end for a cancelled Responses turn.
    /// <para>
    /// This is an <see cref="ErrorEvent"/>, not a <see cref="DoneEvent"/> (#3292). <c>DoneEvent</c>
    /// is the normal-completion arm of the event union, so <c>DoneEvent(StopReason.Aborted)</c> was
    /// a contradiction: a consumer switching on event type - the documented way to consume this
    /// union - read a user cancellation as a successful turn. <c>AnthropicProvider</c> and
    /// <c>CopilotMessagesProvider</c> already emitted the error shape; this converges on theirs.
    /// The <see cref="StopReason"/> is unchanged, so anything keying off the finish reason (the
    /// agent loop, telemetry outcome mapping, <c>MessageTransformer</c>'s replay filter) is
    /// unaffected.
    /// </para>
    /// </summary>
    public static void EmitAborted(LlmStream stream, string api, LlmModel model)
    {
        var message = new AssistantMessage(
            Content: [],
            Api: api,
            Provider: model.Provider,
            ModelId: model.Id,
            Usage: Usage.Empty(),
            StopReason: StopReason.Aborted,
            ErrorMessage: "Request was cancelled",
            ResponseId: null,
            Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        stream.Push(new ErrorEvent(StopReason.Aborted, message));
        stream.End(message);
    }
}
