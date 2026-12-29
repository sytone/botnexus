using System.Text.Json;
using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Utilities;

namespace BotNexus.Agent.Providers.Core.Streaming;

/// <summary>
/// Converts BotNexus messages into the OpenAI-style Chat Completions <c>messages</c> array.
/// Mirrors the <c>AnthropicMessageConverter</c> pattern: this type owns the message-shaping
/// logic (system/developer role selection, user/assistant/tool-result conversion, image attachment
/// promotion, and tool-call-id normalization) previously inlined on
/// the OpenAI and GitHub Copilot completions providers (both emit the identical wire body). Unifying it
/// here (#1540, follow-up to #1377/#1408) removes the per-provider duplicate copies; the byte-identical
/// OpenAI/Copilot request bodies are guarded by <c>CopilotCompletionsProviderParityTests</c>.
/// </summary>
/// <remarks>
/// Build one per transport: the tool-call id limits are captured once so converting a request costs
/// no DI lookup.
/// </remarks>
public sealed class CompletionsMessageConverter
{
    private readonly IToolCallIdLengthLimit[] _toolCallIdLimits;
    private readonly Func<string, LlmModel, string, string> _normalizeForeignToolCallId;

    /// <summary>
    /// Creates a converter that shortens carried-over tool-call ids to the limits the provider
    /// packages declare; an empty set leaves foreign ids at their original length.
    /// </summary>
    /// <param name="toolCallIdLimits">Every registered <see cref="IToolCallIdLengthLimit"/>.</param>
    public CompletionsMessageConverter(IEnumerable<IToolCallIdLengthLimit> toolCallIdLimits)
    {
        ArgumentNullException.ThrowIfNull(toolCallIdLimits);
        _toolCallIdLimits = toolCallIdLimits.ToArray();
        _normalizeForeignToolCallId = NormalizeToolCallId;
    }

    /// <summary>
    /// Builds the OpenAI Chat Completions <c>messages</c> array for the given prompt, model, and
    /// transcript. Supplied to the per-provider Completions request builder as the
    /// message-conversion delegate (the OpenAI and Copilot builders both pass this method).
    /// </summary>
    public JsonArray Convert(
        string? systemContext,
        LlmModel model,
        IReadOnlyList<Message> messages,
        ChatCompletionsCompat compat)
    {
        var result = new JsonArray();
        var transformedMessages = MessageTransformer.TransformMessages(
            messages,
            model,
            _normalizeForeignToolCallId);
        string? lastRole = null;

        if (systemContext is not null)
        {
            var role = model.Reasoning && compat.SupportsDeveloperRole != false ? "developer" : "system";
            result.Add(new JsonObject { ["role"] = role, ["content"] = systemContext.SanitizeSurrogates() });
        }

        for (var i = 0; i < transformedMessages.Count; i++)
        {
            var message = transformedMessages[i];
            if (compat.RequiresAssistantAfterToolResult == true &&
                lastRole == "toolResult" &&
                message is UserMessage)
            {
                result.Add(new JsonObject { ["role"] = "assistant", ["content"] = "I have processed the tool results." });
            }

            switch (message)
            {
                case UserMessage user:
                {
                    var userMessage = ConvertUserMessage(user, model);
                    if (userMessage is not null)
                        result.Add(userMessage);
                    lastRole = "user";
                    break;
                }

                case AssistantMessage assistant:
                    var assistantMessage = ConvertAssistantMessage(assistant, compat, model);
                    if (assistantMessage is not null)
                    {
                        result.Add(assistantMessage);
                        lastRole = "assistant";
                    }
                    break;

                case ToolResultMessage toolResult:
                {
                    var imageBlocks = new JsonArray();
                    var j = i;
                    for (; j < transformedMessages.Count && transformedMessages[j] is ToolResultMessage; j++)
                    {
                        var tr = (ToolResultMessage)transformedMessages[j];
                        result.Add(ConvertToolResultMessage(tr, compat, model));

                        var trImages = tr.Content.OfType<ImageContent>().ToList();
                        if (trImages.Count > 0 &&
                            ImageModalityGuard.AllowImages(model, trImages.Count, "completions.tool-result"))
                        {
                            foreach (var image in trImages)
                            {
                                imageBlocks.Add(new JsonObject
                                {
                                    ["type"] = "image_url",
                                    ["image_url"] = new JsonObject
                                    {
                                        ["url"] = $"data:{image.MimeType};base64,{image.Data}"
                                    }
                                });
                            }
                        }
                    }

                    i = j - 1;
                    if (imageBlocks.Count > 0)
                    {
                        if (compat.RequiresAssistantAfterToolResult == true)
                        {
                            result.Add(new JsonObject
                            {
                                ["role"] = "assistant",
                                ["content"] = "I have processed the tool results."
                            });
                        }

                        var userContent = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = "Attached image(s) from tool result:" }
                        };
                        foreach (var image in imageBlocks)
                            userContent.Add(image?.DeepClone());

                        result.Add(new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = userContent
                        });
                        lastRole = "user";
                    }
                    else
                    {
                        lastRole = "toolResult";
                    }

                    break;
                }
            }
        }

        return result;
    }

    private string NormalizeToolCallId(string id, LlmModel sourceModel, string targetProviderId)
    {
        if (sourceModel.IsMistralFamily())
            return id.NormalizeMistralToolCallId();

        if (id.Contains('|'))
        {
            var callId = id.Split('|', 2)[0];
            return callId.NormalizeToolCallId(40);
        }

        var maxLength = MaxToolCallIdLength(targetProviderId);
        return maxLength is { } limit && id.Length > limit ? id[..limit] : id;
    }

    // The shortest declared limit wins, so the outcome never depends on registration order.
    private int? MaxToolCallIdLength(string targetProviderId)
    {
        int? shortest = null;
        foreach (var limit in _toolCallIdLimits)
        {
            if (limit.MaxLengthFor(targetProviderId) is { } length && (shortest is null || length < shortest))
                shortest = length;
        }

        return shortest;
    }

    private static JsonObject? ConvertUserMessage(UserMessage user, LlmModel model)
    {
        var droppedImageCount = user.Content.IsText
            ? 0
            : user.Content.Blocks!.Count(b => b is ImageContent);
        var supportsImages = ImageModalityGuard.AllowImages(
            model,
            droppedImageCount,
            "completions.user");

        if (user.Content.IsText)
            return new JsonObject
            {
                ["role"] = "user",
                ["content"] = (user.Content.Text ?? string.Empty).SanitizeSurrogates()
            };

        var contentArray = new JsonArray();
        foreach (var block in user.Content.Blocks!)
        {
            switch (block)
            {
                case TextContent text:
                    contentArray.Add(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = text.Text.SanitizeSurrogates()
                    });
                    break;

                case ImageContent image when supportsImages:
                    contentArray.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject
                        {
                            ["url"] = $"data:{image.MimeType};base64,{image.Data}"
                        }
                    });
                    break;
            }
        }

        // #2485 AC4: the drop must be visible to the USER, not only in the log. Substitute an
        // in-band text part for the removed images so the agent can explain the absence instead of
        // silently answering as though no attachment was ever sent.
        if (!supportsImages)
        {
            var notice = ImageModalityGuard.BuildDropNotice(model, droppedImageCount);
            if (notice is not null)
                contentArray.Add(new JsonObject { ["type"] = "text", ["text"] = notice });
        }

        if (contentArray.Count == 0)
            return null;

        return new JsonObject { ["role"] = "user", ["content"] = contentArray };
    }

    private JsonObject? ConvertAssistantMessage(AssistantMessage assistant, ChatCompletionsCompat compat, LlmModel model)
    {
        var msg = new JsonObject { ["role"] = "assistant" };
        var textParts = new List<string>();
        var thinkingParts = new List<string>();
        var toolCalls = new JsonArray();
        var reasoningDetails = new JsonArray();

        foreach (var block in assistant.Content)
        {
            switch (block)
            {
                case TextContent text:
                    if (!string.IsNullOrWhiteSpace(text.Text))
                        textParts.Add(text.Text.SanitizeSurrogates());
                    break;

                case ThinkingContent thinking:
                    if (string.IsNullOrWhiteSpace(thinking.Thinking))
                        break;

                    if (compat.RequiresThinkingAsText == true)
                    {
                        thinkingParts.Add(thinking.Thinking.SanitizeSurrogates());
                    }
                    else if (!string.IsNullOrWhiteSpace(thinking.ThinkingSignature))
                    {
                        var signature = thinking.ThinkingSignature;
                        msg[signature] = string.Join("\n", assistant.Content.OfType<ThinkingContent>()
                            .Where(t => !string.IsNullOrWhiteSpace(t.Thinking))
                            .Select(t => t.Thinking.SanitizeSurrogates()));
                    }
                    break;

                case ToolCallContent tc:
                    if (!string.IsNullOrWhiteSpace(tc.ThoughtSignature))
                    {
                        try
                        {
                            var parsed = JsonNode.Parse(tc.ThoughtSignature);
                            if (parsed is not null)
                                reasoningDetails.Add(parsed);
                        }
                        catch (JsonException)
                        {
                        }
                    }
                    toolCalls.Add(new JsonObject
                    {
                        ["id"] = NormalizeToolCallId(tc.Id, model, model.Provider),
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = tc.Name,
                            ["arguments"] = JsonSerializer.Serialize(tc.Arguments)
                        }
                    });
                    break;
            }
        }

        if (thinkingParts.Count > 0)
            textParts.Insert(0, string.Join("\n\n", thinkingParts));

        var textContent = textParts.Count > 0 ? string.Join("", textParts) : null;
        if (string.IsNullOrWhiteSpace(textContent) && toolCalls.Count == 0)
            return null;

        msg["content"] = string.IsNullOrWhiteSpace(textContent) ? null : JsonValue.Create(textContent);

        if (toolCalls.Count > 0)
            msg["tool_calls"] = toolCalls;
        if (reasoningDetails.Count > 0)
            msg["reasoning_details"] = reasoningDetails;

        return msg;
    }

    private JsonObject ConvertToolResultMessage(
        ToolResultMessage toolResult, ChatCompletionsCompat compat, LlmModel model)
    {
        var content = string.Join("\n", toolResult.Content
            .OfType<TextContent>()
            .Select(t => t.Text.SanitizeSurrogates()));

        var msg = new JsonObject
        {
            ["role"] = "tool",
            ["tool_call_id"] = NormalizeToolCallId(toolResult.ToolCallId, model, model.Provider),
            ["content"] = string.IsNullOrWhiteSpace(content) ? "(see attached image)" : content
        };

        if (compat.RequiresToolResultName == true)
            msg["name"] = toolResult.ToolName;

        return msg;
    }
}

