using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Copilot.Headers;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Diagnostics;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;
using BotNexus.Agent.Providers.Core.Utilities;
using BotNexus.Gateway.Abstractions.Security;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.Copilot.Responses;

/// <summary>
/// GitHub Copilot Responses provider. Wire transport selection remains private to this provider;
/// callers always consume the same normalized <see cref="LlmStream"/> events.
/// </summary>
public sealed class CopilotResponsesProvider : IApiProvider
{
    private readonly HttpClient _httpClient;
    private readonly ICopilotHeaderSink? _headerSink;
    private readonly ILogger<CopilotResponsesProvider> _logger;
    private readonly Func<ICopilotResponsesWebSocketTransport> _webSocketFactory;

    /// <summary>
    /// Optional secret redactor applied to a non-2xx error body before it is interpolated into an
    /// exception message that the agent loop persists as the session-visible <c>ErrorMessage</c>
    /// (#2881). Null is a deliberate no-op so no existing construction site breaks.
    /// </summary>
    private readonly ISecretRedactor? _secretRedactor;

    // Sessions whose saved history Copilot rejected for connection-scoped item identities. Later
    // requests in such a session strip identities up front instead of paying a rejected round trip
    // on every turn and tool round. Process-local: after a restart a session recovers once more.
    private readonly ConcurrentDictionary<string, byte> _staleIdentitySessions = new(StringComparer.Ordinal);

    /// <summary>Creates the Copilot Responses provider with the production WebSocket adapter.</summary>
    public CopilotResponsesProvider(
        HttpClient httpClient,
        ILogger<CopilotResponsesProvider> logger,
        ISecretRedactor? secretRedactor = null,
        ICopilotHeaderSink? headerSink = null)
        : this(httpClient, logger, static () => new CopilotResponsesWebSocketTransport(), secretRedactor, headerSink)
    {
    }

    internal CopilotResponsesProvider(
        HttpClient httpClient,
        ILogger<CopilotResponsesProvider> logger,
        ICopilotResponsesWebSocketTransport webSocket,
        ISecretRedactor? secretRedactor = null,
        ICopilotHeaderSink? headerSink = null)
        : this(httpClient, logger, () => webSocket, secretRedactor, headerSink)
    {
    }

    private CopilotResponsesProvider(
        HttpClient httpClient,
        ILogger<CopilotResponsesProvider> logger,
        Func<ICopilotResponsesWebSocketTransport> webSocketFactory,
        ISecretRedactor? secretRedactor, ICopilotHeaderSink? headerSink)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _webSocketFactory = webSocketFactory;
        _secretRedactor = secretRedactor;
        _headerSink = headerSink;
    }

    /// <inheritdoc />
    public string Api => "github-copilot-responses";

    /// <summary>
    /// OpenAI-shaped responses over the Copilot transport: system prompt as the first message.
    /// Leaked-tool-call recovery is DECLARED for the same reason as the Completions transport --
    /// Copilot discovery may route the #1709 model here, and #2170 is what happens when a Copilot
    /// fix covers only the transport that happened to be selected on the day (#2432).
    /// </summary>
    public ProviderCapabilities Capabilities { get; } = new(
        RecoversLeakedToolCallMarkup: true,
        SystemContextPlacement: SystemContextPlacement.FirstMessage);

    /// <inheritdoc />
    public LlmStream Stream(LlmModel model, Context context, StreamOptions? options = null)
    {
        BotNexus.Agent.Providers.Core.ProviderExecution.ProviderInvocationGuard.Validate(model, context, options);
        CopilotExecutionAuthority.EnsureEndpointMatches(model, options);
        Fusion.CopilotFusionSession.RejectCallerToken(options);
        options = CopilotCredentialPolicy.WithoutAmbientFallback(model, options);
        var capture = CopilotHeaderCapture.Begin(_headerSink, model, options);
        var output = new LlmStream();
        _ = Task.Run(() => StreamWithItemIdentityRecoveryAsync(output, model, context, options, capture));
        return output;
    }

    private LlmStream StreamAttempt(LlmModel model, Context context, StreamOptions? options, CopilotHeaderCapture capture)
    {
        var preference = options is CopilotResponsesOptions copilotOptions
            ? copilotOptions.TransportPreference
            : CopilotResponsesTransportPreference.Auto;
        var selected = CopilotResponsesTransportPolicy.Select(model, preference);
        if (selected == CopilotResponsesWireTransport.Sse)
            return StreamSse(model, context, options, capture);

        var output = new LlmStream();
        // Do not pass the request token to Task.Run: an already-cancelled token would prevent the
        // producer from starting and leave consumers waiting forever for a terminal event.
        _ = Task.Run(() => StreamWebSocketWithSafeFallbackAsync(output, model, context, options, capture));
        return output;
    }

    private async Task StreamWithItemIdentityRecoveryAsync(
        LlmStream output, LlmModel model, Context context, StreamOptions? options, CopilotHeaderCapture capture)
    {
        var semanticOutput = false;
        // Only the StartEvent is held before the first semantic output, so an abandoned attempt never
        // leaks a second StartEvent into the turn. Warnings are position-neutral and pass straight
        // through: nothing accumulates however many non-semantic events the first attempt produces.
        StartEvent? heldStart = null;
        var identitiesStripped = !string.IsNullOrEmpty(options?.SessionId) && _staleIdentitySessions.ContainsKey(options.SessionId);
        try
        {
            var recover = false;
            if (identitiesStripped)
                _logger.LogDebug("Copilot Responses session previously rejected item identities; sending {Model} request without them", model.Id);
            await foreach (var evt in StreamAttempt(model, context, identitiesStripped ? WithoutItemIdentities(options) : options, capture))
            {
                semanticOutput |= IsSemantic(evt);
                // A request already sent without identities would be resent unchanged, so its rejection
                // is terminal rather than another recovery.
                if (!identitiesStripped && !semanticOutput && evt is ErrorEvent { Reason: StopReason.Error } error &&
                    error.Error.Content.Count == 0 && IsItemIdentityRejection(error.Error.ErrorMessage))
                {
                    recover = true;
                    continue;
                }

                if (!semanticOutput && evt is StartEvent start)
                {
                    heldStart = start;
                    continue;
                }

                if (heldStart is not null && evt is not WarningEvent)
                {
                    output.Push(heldStart);
                    heldStart = null;
                }
                output.Push(evt);
            }

            if (!recover)
            {
                if (heldStart is not null)
                    output.Push(heldStart);
                return;
            }

            RememberStaleIdentities(options);
            (options?.CancellationToken ?? CancellationToken.None).ThrowIfCancellationRequested();
            // The retry is a new send: fail closed if the prepared binding or its run ended while the
            // first attempt was in flight, rather than sending without the binding's routing header.
            BotNexus.Agent.Providers.Core.ProviderExecution.ProviderInvocationGuard.Validate(model, context, options);
            _logger.LogWarning(
                "Copilot Responses rejected connection-scoped item identities for {Model}; "
                + "retrying once over SSE without replayed item identities",
                model.Id);
            // Only the wire representation changes. The saved conversation and tool call/result
            // correlations remain intact, and this direct SSE attempt cannot recurse into recovery.
            await ForwardAsync(StreamSse(model, context, WithoutItemIdentities(options), capture),
                output, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ResponsesStreamEngine.EmitAborted(output, Api, model);
        }
        catch (Exception ex)
        {
            // Preserve typed provider failures for the agent loop's existing recovery policy.
            output.EndFaulted(ex);
        }
    }

    /// <inheritdoc />
    public LlmStream StreamSimple(LlmModel model, Context context, SimpleStreamOptions? options = null)
    {
        BotNexus.Agent.Providers.Core.ProviderExecution.ProviderInvocationGuard.Validate(model, context, options);
        CopilotExecutionAuthority.EnsureEndpointMatches(model, options);
        var credential = CopilotCredentialPolicy.Resolve(model, options?.ApiKey, _logger);
        var apiKey = credential.Value;
        var reasoning = ModelRegistry.SupportsExtraHigh(model) ? options?.Reasoning : SimpleOptionsHelper.ClampReasoning(options?.Reasoning);
        var responsesOptions = new CopilotResponsesOptions
        {
            ApiKey = apiKey,
            ContextWindow = options?.ContextWindow,
            Reasoning = options?.Reasoning,
            ThinkingBudgets = options?.ThinkingBudgets,
            AccountIdentity = options?.AccountIdentity,
            PreparedInvocation = options?.PreparedInvocation,
            PreparedRequest = options?.PreparedRequest,
            Temperature = options?.Temperature,
            ToolChoiceMode = options?.ToolChoiceMode,
            MaxTokens = options?.MaxTokens,
            CancellationToken = options?.CancellationToken ?? CancellationToken.None,
            Transport = options?.Transport ?? Transport.Sse,
            CacheRetention = options?.CacheRetention ?? CacheRetention.Short,
            SessionId = options?.SessionId,
            OnPayload = options?.OnPayload,
            Headers = options?.Headers,
            MaxRetryDelayMs = options?.MaxRetryDelayMs ?? 60000,
            Metadata = options?.Metadata
        };
        if (reasoning is not null && model.Reasoning)
            responsesOptions.ReasoningEffort = CopilotThinkingPolicy.SelectEffort(model, MapThinkingLevel(model, reasoning.Value));
        return Stream(model, context, responsesOptions);
    }

    private async Task StreamWebSocketWithSafeFallbackAsync(
        LlmStream output,
        LlmModel model,
        Context context,
        StreamOptions? options, CopilotHeaderCapture capture)
    {
        using var activity = ProviderDiagnostics.Source.StartActivity("provider.copilot-responses.stream", ActivityKind.Client);
        var descriptor = CopilotResolvedModelDescriptors.Get(model);
        activity?.SetTag("botnexus.provider.transport.advertised", string.Join(',', descriptor.AdvertisedEndpoints ?? []));
        activity?.SetTag("botnexus.provider.transport.selected", "websocket");
        _logger.LogDebug(
            "Copilot Responses transport selected {Transport} for {Model}; advertised endpoints: {AdvertisedEndpoints}",
            "websocket", model.Id, string.Join(", ", descriptor.AdvertisedEndpoints ?? []));

        var semanticOutput = false;
        AssistantMessage? partial = null;
        try
        {
            await using var socket = _webSocketFactory();
            var credential = CopilotCredentialPolicy.Resolve(model, options?.ApiKey, _logger);
        var apiKey = credential.Value;
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException($"No API key for {model.Provider}. Set credentials before using model '{model.Id}'.");

            var messages = MessageTransformer.TransformMessages(context.Messages, model);
            var payload = CopilotResponsesRequestBuilder.Build(
                model, context.SystemContext, messages, context.Tools, options,
                ResponsesMessageConverter.ConvertMessages, ResponsesMessageConverter.ConvertTools);
            if (options?.OnPayload is not null && await options.OnPayload(payload, model).ConfigureAwait(false) is JsonObject modified)
                payload = modified;
            payload.Remove("stream");
            payload["type"] = "response.create";

            var headers = BuildHeaders(model, context.Messages, options, apiKey);
            var uri = new UriBuilder(model.BaseUrl.TrimEnd('/') + "/responses")
            {
                Scheme = model.BaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws"
            }.Uri;
            try
            {
                await socket.ConnectAsync(uri, headers, options?.CancellationToken ?? CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                capture.Observe(() => socket.ResponseHeaders);
            }
            payload.EnforceToolFree(options?.ToolChoiceMode);
            await socket.SendAsync(payload.ToJsonString(), options?.CancellationToken ?? CancellationToken.None).ConfigureAwait(false);

            var normalized = new LlmStream();
            Exception? parseFailure = null;
            var receivedTerminalEvent = false;
            var parseTask = Task.Run(async () =>
            {
                try
                {
                    await ResponsesStreamParser.ParseEventsAsync(
                        normalized,
                        async ct =>
                        {
                            var json = await socket.ReceiveAsync(ct).ConfigureAwait(false);
                            if (json is null)
                            {
                                if (!receivedTerminalEvent)
                                {
                                    // #3366: attribute the close instead of emitting one fixed message for
                                    // every cause. A 1009 and a 1011 must not read identically in the log.
                                    var close = socket.LastClose;
                                    var detail = close is null ? "no close frame was observed" : close.Describe();
                                    throw new CopilotResponsesWebSocketClosedException(
                                        close,
                                        $"Copilot Responses WebSocket closed before a terminal response event ({detail}).");
                                }

                                return null;
                            }

                            using var document = JsonDocument.Parse(json);
                            var type = document.RootElement.TryGetProperty("type", out var typeElement)
                                ? typeElement.GetString() ?? "message"
                                : "message";
                            receivedTerminalEvent = type is "response.completed" or "response.done" or "response.failed" or "error";
                            return new ResponsesEvent(type, json);
                        },
                        model, options, Api, _logger,
                        static (stream, failedModel, message, content) => ResponsesStreamEngine.EmitError(stream, "github-copilot-responses", failedModel, message, content),
                        static root => Telemetry.CopilotUsageActivity.TryParseAndEmit(root, Activity.Current),
                        static value => value is CopilotResponsesOptions responseOptions ? responseOptions.ServiceTier : null,
                        options?.CancellationToken ?? CancellationToken.None,
                        _secretRedactor).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    parseFailure = ex;
                    // The parse died before any terminal event, so there is no final message to
                    // report. Say that explicitly (#3293) rather than completing the channel with a
                    // pending result task, which would strand any awaiter of GetResultAsync.
                    //
                    // #3382: the overload keys off TOKEN STATE, not exception type. A cancelled turn
                    // ends the result task as cancelled - nothing is left unobserved for the
                    // finalizer thread to escalate into an [FTL] breadcrumb on a healthy gateway. A
                    // parse fault with no cancellation requested still fails the stream exactly as
                    // before, so this is a guard rather than a blanket swallow.
                    var parseDiagnostic = ProviderHttpErrorHelper.RedactDiagnosticText(ex.Message, _secretRedactor);
                    normalized.EndWithoutResult(
                        $"Copilot Responses stream parse failed: {parseDiagnostic}",
                        options?.CancellationToken ?? CancellationToken.None);
                }
            });

            await foreach (var evt in normalized.WithCancellation(options?.CancellationToken ?? CancellationToken.None))
            {
                semanticOutput |= IsSemantic(evt);
                partial = GetPartial(evt) ?? partial;
                output.Push(evt);
            }
            await parseTask.ConfigureAwait(false);
            if (parseFailure is not null)
                throw parseFailure;
            activity?.SetStatus(ActivityStatusCode.Ok);
        }
        catch (Exception ex) when (TryClassifyAuthFailure(ex) is int authStatus && !semanticOutput)
        {
            // #3674: an auth failure is TERMINAL, not transport degradation. SSE would present the
            // same rejected credential to the same provider, so the fallback is guaranteed to fail -
            // it only buys a second round trip, a misleading transport-health WRN as the first signal
            // of a credential problem, and a delayed terminal error. Short-circuit instead.
            var failure = new ProviderAuthenticationException(
                ProviderAuthenticationException.BuildMessage("Copilot Responses", authStatus, string.Empty, _secretRedactor),
                authStatus,
                "Copilot Responses");
            activity?.SetTag("botnexus.provider.transport.fallback", "none");
            activity?.SetTag("botnexus.provider.transport.auth_failure_status", authStatus);
            var authDiagnostic = ProviderHttpErrorHelper.RedactDiagnosticText(ex.Message, _secretRedactor);
            _logger.LogError(
                "Copilot Responses WebSocket handshake was rejected with HTTP {StatusCode} for {Model}; "
                + "this is an authentication failure, so the SSE fallback is suppressed. Failure: {Failure}",
                authStatus, model.Id, authDiagnostic);
            ResponsesStreamEngine.EmitError(output, Api, model, failure.Message, partial?.Content);
            activity?.SetStatus(ActivityStatusCode.Error, failure.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !semanticOutput)
        {
            activity?.SetTag("botnexus.provider.transport.fallback", "sse");
            activity?.SetTag("botnexus.provider.transport.fallback_reason", DescribeFallbackReason(ex));
            var fallbackDiagnostic = ProviderHttpErrorHelper.RedactDiagnosticText(ex.Message, _secretRedactor);
            _logger.LogWarning(
                "Copilot Responses WebSocket failed before semantic output for {Model}; falling back to SSE. Failure: {Failure}",
                model.Id, fallbackDiagnostic);
            await ForwardAsync(StreamSse(model, context, options, capture), output, options?.CancellationToken ?? CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ResponsesStreamEngine.EmitAborted(output, Api, model);
        }
        catch (Exception ex)
        {
            var diagnostic = ProviderHttpErrorHelper.RedactDiagnosticText(ex.Message, _secretRedactor);
            _logger.LogError(
                "Copilot Responses WebSocket failed after semantic output for {Model}; SSE replay is suppressed. Failure: {Failure}",
                model.Id, diagnostic);
            ResponsesStreamEngine.EmitError(output, Api, model, diagnostic, partial?.Content);
            activity?.SetStatus(ActivityStatusCode.Error, diagnostic);
        }
    }

    /// <summary>
    /// Returns the HTTP status when <paramref name="ex"/> is a WebSocket handshake rejection that means
    /// the credential was refused (401/403), or <see langword="null"/> for every other failure.
    /// </summary>
    /// <remarks>
    /// #3674. This is the control-flow counterpart to <see cref="DescribeFallbackReason"/>: #3366 added
    /// classification but attached it only as a telemetry tag, so nothing ever <em>decided</em> on it.
    /// The check keys off the typed status carried by
    /// <see cref="CopilotResponsesWebSocketHandshakeException"/>, not off the exception's message, so a
    /// runtime wording change cannot silently re-route auth failures back into the SSE fallback.
    /// <see cref="OperationCanceledException"/> is excluded explicitly: a cancelled turn must keep
    /// reaching its own handler and must never be reported as an auth failure.
    /// </remarks>
    private static int? TryClassifyAuthFailure(Exception ex)
    {
        if (ex is OperationCanceledException)
            return null;
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is CopilotResponsesWebSocketHandshakeException handshake
                && CopilotResponsesHandshakeStatus.IsAuthFailure(handshake.StatusCode))
            {
                return handshake.StatusCode;
            }
        }

        return null;
    }

    /// <summary>
    /// Describes why the WebSocket transport gave up. A server close carries its numeric close code so
    /// telemetry can distinguish a payload-size close from a capacity or policy close (#3366); any other
    /// failure falls back to the CLR exception type name as before.
    /// </summary>
    private static string DescribeFallbackReason(Exception ex)
        => ex is CopilotResponsesWebSocketClosedException closed
            ? $"{nameof(CopilotResponsesWebSocketClosedException)}:{closed.Close?.Code?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}"
            : ex.GetType().Name;

    private static bool IsSemantic(AssistantMessageEvent evt) => evt is
        TextStartEvent or TextDeltaEvent or ThinkingStartEvent or ThinkingDeltaEvent or
        ToolCallStartEvent or ToolCallDeltaEvent;

    private static AssistantMessage? GetPartial(AssistantMessageEvent evt) => evt switch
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
        _ => null
    };

    private static async Task ForwardAsync(LlmStream source, LlmStream destination, CancellationToken cancellationToken)
    {
        await foreach (var evt in source.WithCancellation(cancellationToken))
            destination.Push(evt);
    }

    private static IReadOnlyDictionary<string, string> BuildHeaders(
        LlmModel model,
        IReadOnlyList<Message> messages,
        StreamOptions? options,
        string apiKey)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = $"Bearer {apiKey}",
            ["Accept"] = "application/json",
            ["Content-Type"] = "application/json"
        };
        if (model.Headers is not null)
            foreach (var (key, value) in model.Headers) headers[key] = value;
        var hasImages = CopilotHeaders.HasVisionInput(messages);
        var headerOptions = CopilotInteractionId.WithResolvedInteractionId((options as CopilotResponsesOptions)?.HeaderOptions);
        foreach (var (key, value) in CopilotHeaders.BuildDynamicHeaders(messages, hasImages, CopilotClientPolicy.InferenceOptions(headerOptions))) headers[key] = value;
        if (options?.Headers is not null)
            foreach (var (key, value) in options.Headers) headers[key] = value;
        foreach (var (key, value) in CopilotClientPolicy.CreateHeaders(CopilotClientPolicy.InferenceVersion, headerOptions)) headers[key] = value;
        Fusion.CopilotFusionSession.Apply(headers, options);
        return headers;
    }

    private LlmStream StreamSse(LlmModel model, Context context, StreamOptions? options, CopilotHeaderCapture capture)
        => ResponsesStreamEngine.StreamAsync(BuildProfile(_logger, _secretRedactor, capture),
            _httpClient, _logger, model, context, options);

    private const string ItemIdentityRejection = "input item ID does not belong to this connection";

    // Bounds the stale-session set. Clearing on overflow is safe: an evicted session that still carries
    // rejected identities pays at most one more rejected round trip before it is remembered again.
    private const int MaxStaleIdentitySessions = 4096;

    private void RememberStaleIdentities(StreamOptions? options)
    {
        if (string.IsNullOrEmpty(options?.SessionId))
            return;
        if (_staleIdentitySessions.Count >= MaxStaleIdentitySessions)
            _staleIdentitySessions.Clear();
        _staleIdentitySessions.TryAdd(options.SessionId, 0);
    }

    // Recovery keys off the structured failure, not a phrase anywhere in a diagnostic: in-band errors
    // are formatted "<code>: <message>" by the parser, and HTTP failures carry "HTTP <status>: <body>".
    // An unrelated failure (for example a 429 whose body echoes the phrase) must surface unchanged.
    private static bool IsItemIdentityRejection(string? errorMessage)
    {
        if (errorMessage is null)
            return false;
        if (errorMessage.StartsWith("bad_request: ", StringComparison.Ordinal))
            return errorMessage.Contains(ItemIdentityRejection, StringComparison.OrdinalIgnoreCase);

        const string httpPrefix = "HTTP 400: ";
        if (!errorMessage.StartsWith(httpPrefix, StringComparison.Ordinal))
            return false;
        try
        {
            using var document = JsonDocument.Parse(errorMessage[httpPrefix.Length..]);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                && code.GetString() == "bad_request"
                && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                && message.GetString()?.Contains(ItemIdentityRejection, StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // Item identities are stripped from the FINAL payload, after the caller's OnPayload hook, so a
    // hook that reinstates or replaces saved input items cannot put stale identities back on the wire.
    private static StreamOptions WithoutItemIdentities(StreamOptions? options)
    {
        var onPayload = options?.OnPayload;
        Func<object, LlmModel, Task<object?>> reset = async (payload, payloadModel) =>
        {
            var final = (onPayload is null ? null : await onPayload(payload, payloadModel).ConfigureAwait(false)) as JsonObject
                ?? (JsonObject)payload;
            ResetItemIdentities(final);
            return final;
        };
        return options is null ? new StreamOptions { OnPayload = reset } : options with { OnPayload = reset };
    }

    // Removes replayed connection-scoped item identities so Copilot accepts saved history on a new
    // connection. Text, encrypted reasoning and tool call/result correlations are kept; unsigned
    // reasoning is dropped because it is only replayable through its server-side identity.
    private static void ResetItemIdentities(JsonObject payload)
    {
        if (payload["input"] is not JsonArray input)
            return;

        for (var index = input.Count - 1; index >= 0; index--)
        {
            if (input[index] is not JsonObject item)
                continue;

            if (item["type"] is JsonValue type && type.TryGetValue<string>(out var typeName) && typeName == "reasoning" &&
                !(item["encrypted_content"] is JsonValue encrypted && encrypted.TryGetValue<string>(out var content) &&
                  !string.IsNullOrWhiteSpace(content)))
            {
                input.RemoveAt(index);
                continue;
            }

            item.Remove("id");
        }
    }

    private static ResponsesTransportProfile BuildProfile(
        ILogger logger, ISecretRedactor? secretRedactor, CopilotHeaderCapture capture) => new(
        Api: "github-copilot-responses",
        ActivityName: "provider.copilot-responses.stream",
        BuildPayload: (model, systemContext, messages, tools, options) =>
            CopilotResponsesRequestBuilder.Build(model, systemContext, messages, tools, options,
                ResponsesMessageConverter.ConvertMessages, ResponsesMessageConverter.ConvertTools),
        Parse: (stream, reader, model, options, api, emitError, ct) =>
            ResponsesStreamParser.ParseAsync(stream, reader, model, options, api, logger, emitError,
                static root => Telemetry.CopilotUsageActivity.TryParseAndEmit(root, Activity.Current),
                static value => value is CopilotResponsesOptions responseOptions ? responseOptions.ServiceTier : null,
                ct, secretRedactor),
        DecorateHeaders: static (request, _, messages, options) =>
        {
            var hasImages = CopilotHeaders.HasVisionInput(messages);
            var headerOptions = CopilotInteractionId.WithResolvedInteractionId((options as CopilotResponsesOptions)?.HeaderOptions);
            foreach (var (key, value) in CopilotHeaders.BuildDynamicHeaders(messages, hasImages, CopilotClientPolicy.InferenceOptions(headerOptions)))
                request.Headers.TryAddWithoutValidation(key, value);
            CopilotClientPolicy.Apply(request, CopilotClientPolicy.InferenceVersion, headerOptions);
            Fusion.CopilotFusionSession.Apply(request, options);
        },
        ThrowForError: static (response, errorBody, redactor) =>
            ProviderHttpErrorHelper.ThrowForFailedResponse(response, errorBody, "Copilot Responses", redactor),
        OnResponseHeaders: response => { capture.Observe(response); CopilotResponseHeaders.EmitToActivity(response, Activity.Current); },
        SecretRedactor: secretRedactor);

    internal static string MapThinkingLevel(LlmModel model, ThinkingLevel level)
    {
        if (level == ThinkingLevel.Minimal &&
            ModelFamilyVersion.IsAtLeast(model.Id, "gpt", major: 6))
            return "none";

        return level switch
        {
            ThinkingLevel.Minimal => "minimal",
            ThinkingLevel.Low => "low",
            ThinkingLevel.Medium => "medium",
            ThinkingLevel.High => "high",
            ThinkingLevel.ExtraHigh => "xhigh",
            ThinkingLevel.Max => "max",
            _ => "medium"
        };
    }
}
