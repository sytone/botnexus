using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.Diagnostics;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;
using BotNexus.Agent.Providers.Core.Utilities;

namespace BotNexus.Agent.Providers.OpenAICompat;

/// <summary>
/// Provider for OpenAI-compatible APIs (Ollama, vLLM, LM Studio, SGLang, etc.).
/// Uses raw HttpClient — no external SDK dependency.
/// </summary>
public sealed class OpenAICompatProvider(HttpClient httpClient) : IApiProvider
{
    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    private static readonly OpenAIStreamProcessor StreamProcessor = new();
    // Total / per-frame caps for the untrusted SSE success body. Mirrors the merged Copilot guard
    // (#1668) so all transports agree on a legitimate body size; bounds an unbounded body or a
    // single never-terminating data: line before it can exhaust memory (#1685). 16 MiB / 8 MiB.
    private const long MaxResponseBytes = BoundedHttpContent.DefaultMaxResponseBytes;
    private const long MaxFrameBytes = 8L * 1024 * 1024;
    // Error bodies are far smaller than success streams; cap them tighter so a hostile non-2xx body
    // cannot be buffered into a string before the throw.
    private const long ErrorBodyLimitBytes = 64L * 1024;

    public string Api => "openai-compat";

    /// <summary>
    /// The OpenAI-compatible endpoint prepends a <c>system</c>-role message to the message list
    /// (see <c>BuildMessages</c> in this file). This is also the api that serves GitHub Models
    /// (<c>GitHubModelsProvider</c> registers every model with <c>Api: "openai-compat"</c> rather
    /// than registering a provider of its own), so this declaration is GitHub Models' declaration
    /// too. No leaked-tool-call recovery: the #1709 markup leak was observed on the Copilot
    /// transports, not here (#2432).
    /// </summary>
    public ProviderCapabilities Capabilities { get; } = new(
        RecoversLeakedToolCallMarkup: false,
        SystemContextPlacement: SystemContextPlacement.FirstMessage);

    public LlmStream Stream(LlmModel model, Context context, StreamOptions? options = null)
    {
        var stream = new LlmStream();
        var ct = options?.CancellationToken ?? CancellationToken.None;

        _ = Task.Run(async () =>
        {
            using var activity = ProviderDiagnostics.Source.StartActivity("provider.openai-compat.stream", ActivityKind.Client);
            activity?.SetTag("botnexus.provider.name", model.Provider);
            activity?.SetTag("botnexus.model", model.Id);
            activity?.SetTag("botnexus.model.api", model.Api);

            try
            {
                await StreamCoreAsync(model, context, options, stream);
                activity?.SetStatus(ActivityStatusCode.Ok);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Cancellation is normalized as ErrorEvent(StopReason.Aborted) across every producer
                // (#3292). This provider had NO cancellation arm at all, so a user cancellation fell
                // through to the general catch below and was reported as StopReason.Error - the same
                // reason a 500 or a malformed body produces. That collapse was found by the
                // conformance assertion added in #3292, not by the original audit.
                var abortedMessage = CreateAbortedMessage(model);
                stream.Push(new ErrorEvent(StopReason.Aborted, abortedMessage));
                stream.End(abortedMessage);
                activity?.SetStatus(ActivityStatusCode.Error, "Operation canceled");
            }
            catch (ProviderTransientFinishReasonException ex)
            {
                // #3567: same reasoning as the Completions engine -- a transport-level finish reason
                // has to arrive at AgentLoopRunner as an exception, or the retry lane never sees it.
                stream.EndFaulted(ex);
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            }
            catch (Exception ex)
            {
                var errorMessage = CreateErrorMessage(model, ex.Message);
                stream.Push(new ErrorEvent(StopReason.Error, errorMessage));
                stream.End(errorMessage);
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            }
        });

        return stream;
    }

    public LlmStream StreamSimple(LlmModel model, Context context, SimpleStreamOptions? options = null)
    {
        var credential = ProviderCredentialResolver.Resolve(model.Provider, options?.ApiKey, null);
        var apiKey = credential.Value;
        var baseOptions = SimpleOptionsHelper.BuildBaseOptions(model, options, apiKey);

        // Apply reasoning effort if supported
        if (options?.Reasoning is not null)
        {
            var compat = CompatDetector.Detect(model);
            if (compat.SupportsReasoningEffort != false && compat.ReasoningEffortMap is not null)
            {
                var compatOptions = new OpenAICompatOptions
                {
                    Temperature = baseOptions.Temperature,
                    ToolChoiceMode = baseOptions.ToolChoiceMode,
                    MaxTokens = baseOptions.MaxTokens,
                    CancellationToken = baseOptions.CancellationToken,
                    ApiKey = baseOptions.ApiKey,
                    Transport = baseOptions.Transport,
                    CacheRetention = baseOptions.CacheRetention,
                    SessionId = baseOptions.SessionId,
                    OnPayload = baseOptions.OnPayload,
                    Headers = baseOptions.Headers,
                    MaxRetryDelayMs = baseOptions.MaxRetryDelayMs,
                    Metadata = baseOptions.Metadata,
                    ReasoningEffort = compat.ReasoningEffortMap.TryGetValue(options.Reasoning.Value, out var effort)
                        ? effort
                        : "medium",
                };
                return Stream(model, context, compatOptions);
            }
        }

        return Stream(model, context, baseOptions);
    }

    private async Task StreamCoreAsync(
        LlmModel model, Context context, StreamOptions? options, LlmStream stream)
    {
        var compat = CompatDetector.Detect(model);
        var credential = ProviderCredentialResolver.Resolve(model.Provider, options?.ApiKey, null);
        var apiKey = credential.Value;
        var ct = options?.CancellationToken ?? CancellationToken.None;

        var requestBody = BuildRequestBody(model, context, options, compat);

        // Fire onPayload callback if provided
        if (options?.OnPayload is not null)
        {
            var modified = await options.OnPayload(requestBody, model);
            if (modified is JsonObject modifiedObject)
                requestBody = modifiedObject;
        }

        requestBody.EnforceToolFree(options?.ToolChoiceMode, compat.SupportsTools != false);

        var requestJson = requestBody.ToJsonString();
        var url = $"{model.BaseUrl.TrimEnd('/')}/chat/completions";

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(requestJson, Encoding.UTF8, "application/json");

        if (!string.IsNullOrEmpty(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        // Apply model-level headers
        if (model.Headers is not null)
        {
            foreach (var (key, value) in model.Headers)
                request.Headers.TryAddWithoutValidation(key, value);
        }

        // Apply request-level headers
        if (options?.Headers is not null)
        {
            foreach (var (key, value) in options.Headers)
                request.Headers.TryAddWithoutValidation(key, value);
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, ct);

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
            var errorMessage = CreateErrorMessage(
                model,
                OpenAICompatErrorText.DescribeHttpFailure((int)response.StatusCode, errorBody));
            stream.Push(new ErrorEvent(StopReason.Error, errorMessage));
            stream.End(errorMessage);
            return;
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

        await StreamProcessor.ParseCompatAsync(
            stream,
            reader,
            model,
            Api,
            ParseUsage,
            MapStopReason,
            ct);
    }

    private static JsonObject BuildRequestBody(
        LlmModel model, Context context, StreamOptions? options, OpenAICompletionsCompat compat)
    {
        var messages = BuildMessages(context, compat, model);
        var body = new JsonObject
        {
            ["model"] = model.Id,
            ["messages"] = ToNode(messages),
            ["stream"] = true,
        };

        // Max tokens
        var maxTokens = options?.MaxTokens ?? model.MaxTokens;
        body[compat.MaxTokensField] = maxTokens;

        // Temperature
        if (options?.Temperature is not null)
            body["temperature"] = options.Temperature;

        // Store
        if (compat.SupportsStore == true)
            body["store"] = false;

        // Stream options for usage in streaming
        if (compat.SupportsUsageInStreaming != false)
            body["stream_options"] = ToNode(new Dictionary<string, object?> { ["include_usage"] = true });

        // Reasoning effort
        if (options is OpenAICompatOptions compatOpts && compatOpts.ReasoningEffort is not null && compat.SupportsReasoningEffort != false)
            body["reasoning_effort"] = compatOpts.ReasoningEffort;

        // Tool choice
        if (options is OpenAICompatOptions compatOpts2 && compatOpts2.ToolChoice is not null)
            body["tool_choice"] = compatOpts2.ToolChoice;

        // Tools
        if (context.Tools is { Count: > 0 } && compat.SupportsTools != false)
        {
            var tools = new List<object>();
            foreach (var tool in context.Tools)
            {
                var fn = new Dictionary<string, object?>
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = tool.Parameters,
                };

                if (compat.SupportsStrictMode != false)
                    fn["strict"] = true;

                tools.Add(new Dictionary<string, object?>
                {
                    ["type"] = "function",
                    ["function"] = fn,
                });
            }
            body["tools"] = ToNode(tools);
        }
        else if (HasToolHistory(context.Messages) && compat.SupportsTools != false)
        {
            body["tools"] = ToNode(Array.Empty<object>());
        }

        if (options?.ToolChoiceMode == BotNexus.Agent.Providers.Core.ToolChoice.None)
        {
            body.Remove("tools");
            if (compat.SupportsTools != false)
                body["tool_choice"] = "none";
            else
                body.Remove("tool_choice");
        }

        return body;
    }

    private static bool HasToolHistory(IReadOnlyList<Message> messages)
    {
        foreach (var message in messages)
        {
            if (message is ToolResultMessage)
                return true;

            if (message is AssistantMessage assistant &&
                assistant.Content.Any(block => block is ToolCallContent))
            {
                return true;
            }
        }

        return false;
    }

    private static JsonNode? ToNode<T>(T value)
    {
        var element = JsonSerializer.SerializeToElement(value);
        return JsonNode.Parse(element.GetRawText());
    }

    /// <summary>
    /// Maps this transport's <c>finish_reason</c> to a <see cref="StopReason"/>.
    /// </summary>
    /// <remarks>
    /// <c>network_error</c> THROWS <see cref="ProviderTransientFinishReasonException"/> rather than
    /// returning a terminal tuple (#3567): it is a transport failure, and the agent loop's retry lane
    /// only ever inspects exceptions, so the previous <c>(StopReason.Error, ...)</c> mapping ended the
    /// run without spending a single retry attempt. Every other failure-style reason is unchanged and
    /// still terminal on the first occurrence.
    /// </remarks>
    private static (StopReason StopReason, string? ErrorMessage) MapStopReason(string? reason, bool hasToolCalls)
    {
        TransientFinishReasons.ThrowIfTransient(reason);

        return reason switch
        {
            "stop" => (StopReason.Stop, null),
            "end" => (StopReason.Stop, null),
            "length" => (StopReason.Length, null),
            "function_call" => (StopReason.ToolUse, null),
            "tool_calls" => (StopReason.ToolUse, null),
            "content_filter" => (StopReason.Sensitive, "Content filtered by provider"),
            null => hasToolCalls ? (StopReason.ToolUse, null) : (StopReason.Stop, null),
            _ => (StopReason.Error, $"Provider finish_reason: {reason}")
        };
    }

    private static List<Dictionary<string, object?>> BuildMessages(
        Context context, OpenAICompletionsCompat compat, LlmModel model)
    {
        var messages = new List<Dictionary<string, object?>>();
        var supportsImages = ImageModalityGuard.SupportsImages(model);

        // System prompt
        if (!string.IsNullOrEmpty(context.SystemContext))
        {
            var role = compat.SupportsDeveloperRole != false ? "developer" : "system";
            messages.Add(new Dictionary<string, object?>
            {
                ["role"] = role,
                ["content"] = context.SystemContext,
            });
        }

        for (var i = 0; i < context.Messages.Count; i++)
        {
            var msg = context.Messages[i];

            switch (msg)
            {
                case UserMessage user:
                    messages.Add(BuildUserMessage(user, model, supportsImages));
                    break;

                case AssistantMessage assistant:
                    messages.Add(BuildAssistantMessage(assistant, compat, model));
                    break;

                case ToolResultMessage toolResult:
                    messages.Add(BuildToolResultMessage(toolResult, compat, model));

                    // Insert synthetic assistant message after tool result if required
                    if (compat.RequiresAssistantAfterToolResult == true)
                    {
                        var nextIsAssistant = i + 1 < context.Messages.Count
                            && context.Messages[i + 1] is AssistantMessage;
                        if (!nextIsAssistant)
                        {
                            messages.Add(new Dictionary<string, object?>
                            {
                                ["role"] = "assistant",
                                ["content"] = "",
                            });
                        }
                    }
                    break;
            }
        }

        return messages;
    }

    private static Dictionary<string, object?> BuildUserMessage(UserMessage user, LlmModel model, bool supportsImages)
    {
        if (user.Content.IsText)
        {
            return new Dictionary<string, object?>
            {
                ["role"] = "user",
                ["content"] = user.Content.Text,
            };
        }

        // Structured content blocks
        var parts = new List<object>();
        if (user.Content.Blocks is not null)
        {
            var droppedImageCount = user.Content.Blocks.Count(b => b is ImageContent);
            if (!supportsImages)
            {
                ImageModalityGuard.ReportDropped(
                    model,
                    droppedImageCount,
                    "openai-compat.user");
            }

            foreach (var block in user.Content.Blocks)
            {
                switch (block)
                {
                    case TextContent text:
                        parts.Add(new Dictionary<string, object?> { ["type"] = "text", ["text"] = text.Text });
                        break;

                    case ImageContent image when supportsImages:
                        parts.Add(new Dictionary<string, object?>
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new Dictionary<string, object?>
                            {
                                ["url"] = $"data:{image.MimeType};base64,{image.Data}",
                            },
                        });
                        break;

                    case ImageContent:
                        // Server doesn't declare the image modality — dropped, reported above (#2485).
                        break;
                }
            }

            // #2485 AC4: substitute an in-band notice for the removed images so the drop reaches
            // the user through the conversation, not only an operator reading the log.
            if (!supportsImages)
            {
                var notice = ImageModalityGuard.BuildDropNotice(model, droppedImageCount);
                if (notice is not null)
                    parts.Add(new Dictionary<string, object?> { ["type"] = "text", ["text"] = notice });
            }
        }

        return new Dictionary<string, object?>
        {
            ["role"] = "user",
            ["content"] = parts,
        };
    }

    private static Dictionary<string, object?> BuildAssistantMessage(
        AssistantMessage assistant, OpenAICompletionsCompat compat, LlmModel model)
    {
        var msg = new Dictionary<string, object?> { ["role"] = "assistant" };

        var textParts = new List<string>();
        var toolCalls = new List<object>();

        foreach (var block in assistant.Content)
        {
            switch (block)
            {
                case TextContent text:
                    textParts.Add(text.Text);
                    break;

                case ThinkingContent thinking when compat.RequiresThinkingAsText == true:
                    textParts.Add($"<thinking>{thinking.Thinking}</thinking>");
                    break;

                case ToolCallContent toolCall:
                    toolCalls.Add(new Dictionary<string, object?>
                    {
                        ["id"] = model.IsMistralFamily()
                            ? toolCall.Id.NormalizeMistralToolCallId()
                            : toolCall.Id,
                        ["type"] = "function",
                        ["function"] = new Dictionary<string, object?>
                        {
                            ["name"] = toolCall.Name,
                            ["arguments"] = JsonSerializer.Serialize(toolCall.Arguments),
                        },
                    });
                    break;
            }
        }

        if (toolCalls.Count > 0)
        {
            msg["tool_calls"] = toolCalls;
            if (textParts.Count > 0)
                msg["content"] = string.Join("\n", textParts);
        }
        else
        {
            msg["content"] = string.Join("\n", textParts);
        }

        return msg;
    }

    private static Dictionary<string, object?> BuildToolResultMessage(
        ToolResultMessage toolResult, OpenAICompletionsCompat compat, LlmModel model)
    {
        var contentText = string.Join("\n", toolResult.Content
            .OfType<TextContent>()
            .Select(t => t.Text));

        var msg = new Dictionary<string, object?>
        {
            ["role"] = "tool",
            ["tool_call_id"] = model.IsMistralFamily()
                ? toolResult.ToolCallId.NormalizeMistralToolCallId()
                : toolResult.ToolCallId,
            ["content"] = contentText,
        };

        if (compat.RequiresToolResultName == true)
            msg["name"] = toolResult.ToolName;

        return msg;
    }

    private static Usage ParseUsage(JsonElement usageProp, Usage usage, LlmModel model)
    {
        var updated = usage;
        if (usageProp.TryGetProperty("prompt_tokens", out var inputTokens))
            updated = updated with { Input = inputTokens.GetInt32() };
        if (usageProp.TryGetProperty("completion_tokens", out var outputTokens))
            updated = updated with { Output = outputTokens.GetInt32() };
        if (usageProp.TryGetProperty("total_tokens", out var totalTokens))
            updated = updated with { TotalTokens = totalTokens.GetInt32() };

        return updated with { Cost = ModelRegistry.CalculateCost(model, updated) };
    }

    /// <summary>
    /// The canonical cancelled-turn message for this provider (#3292). Separate from
    /// <see cref="CreateErrorMessage"/> because a cancelled turn is not a failed one: it carries
    /// <see cref="StopReason.Aborted"/>, and its text is the fixed "Request was cancelled" wording
    /// the shared engines use rather than a transport exception message.
    /// </summary>
    private static AssistantMessage CreateAbortedMessage(LlmModel model)
    {
        return new AssistantMessage(
            Content: [],
            Api: "openai-compat",
            Provider: model.Provider,
            ModelId: model.Id,
            Usage: Usage.Empty(),
            StopReason: StopReason.Aborted,
            ErrorMessage: "Request was cancelled",
            ResponseId: null,
            Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        );
    }

    /// <summary>
    /// Builds the failure message for a turn, naming the provider and the transmitted model id.
    /// </summary>
    /// <remarks>
    /// #3758: the augmentation lives here, not at the call sites, so BOTH the exception path and the
    /// non-success HTTP path are covered and neither can regress independently. The structured
    /// <c>Provider</c>/<c>ModelId</c> fields are untouched - this adds to the rendered text only.
    /// </remarks>
    private static AssistantMessage CreateErrorMessage(LlmModel model, string error)
    {
        var described = OpenAICompatErrorText.Describe(model, error);
        return new AssistantMessage(
            Content: [new TextContent(described)],
            Api: "openai-compat",
            Provider: model.Provider,
            ModelId: model.Id,
            Usage: Usage.Empty(),
            StopReason: StopReason.Error,
            ErrorMessage: described,
            ResponseId: null,
            Timestamp: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        );
    }

}
