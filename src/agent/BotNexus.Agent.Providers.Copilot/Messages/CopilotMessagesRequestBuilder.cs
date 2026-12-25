using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Utilities;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BotNexus.Agent.Providers.Copilot.Messages;

/// <summary>
/// Builds the JSON request body for the GitHub Copilot Anthropic-Messages-compatible
/// API from a <see cref="Context"/> and <see cref="StreamOptions"/>. Owned by the
/// Copilot provider; behaviour is byte-identical to the Anthropic builder for the
/// Copilot transport (no claude-cli OAuth system-prompt prefix).
/// </summary>
internal static class CopilotMessagesRequestBuilder
{
    internal static JsonObject BuildRequestBody(
        LlmModel model,
        Context context,
        StreamOptions? options,
        CopilotMessagesOptions? copilotOpts,
        Func<string, bool> isAdaptiveThinkingModel)
    {
        var messages = CopilotMessagesMessageConverter.ConvertMessages(context.Messages, model);
        CopilotMessagesMessageConverter.ApplyLastUserMessageCacheControl(
            messages,
            options?.CacheRetention ?? CacheRetention.Short,
            model.BaseUrl);

        var body = new JsonObject
        {
            ["model"] = model.Id,
            ["messages"] = ToNode(messages),
            ["max_tokens"] = options?.MaxTokens ?? (model.MaxTokens / 3),
            ["stream"] = true
        };

        if (context.SystemContext is { } systemContext)
        {
            var cacheControl = CopilotMessagesMessageConverter.BuildCacheControl(
                options?.CacheRetention ?? CacheRetention.Short,
                model.BaseUrl);

            body["system"] = ToNode(new object[]
            {
                new Dictionary<string, object?>
                {
                    ["type"] = "text",
                    ["text"] = systemContext.SanitizeSurrogates(),
                    ["cache_control"] = cacheControl
                }
            });
        }

        if (context.Tools is { Count: > 0 } tools)
        {
            body["tools"] = ToNode(tools.Select(t => new Dictionary<string, object?>
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["input_schema"] = CopilotMessagesMessageConverter.NormalizeToolSchema(t.Parameters)
            }).ToList());
        }

        if (options?.Metadata is { } metadata &&
            metadata.TryGetValue("user_id", out var rawUserId) &&
            rawUserId is string userId &&
            !string.IsNullOrWhiteSpace(userId))
        {
            body["metadata"] = ToNode(new Dictionary<string, object?>
            {
                ["user_id"] = userId
            });
        }

        if (copilotOpts?.ToolChoice is { } toolChoice)
        {
            body["tool_choice"] = BuildToolChoiceNode(toolChoice);
        }

        if (model.Reasoning && !CopilotThinkingPolicy.IsDisabled(model) && copilotOpts?.ThinkingEnabled == true)
        {
            if (CopilotThinkingPolicy.IsAdaptive(model))
            {
                body["thinking"] = BuildAdaptiveThinking();
                if (CopilotThinkingPolicy.SelectEffort(model, copilotOpts.Effort ?? "low") is { } effort)
                    body["output_config"] = ToNode(new Dictionary<string, object?> { ["effort"] = effort });
            }
            else if (copilotOpts.ThinkingBudgetTokens is { } budget)
            {
                body["thinking"] = ToNode(new Dictionary<string, object?>
                {
                    ["type"] = "enabled",
                    ["budget_tokens"] = budget
                });
            }
            else
            {
                body["thinking"] = ToNode(new Dictionary<string, object?>
                {
                    ["type"] = "enabled",
                    ["budget_tokens"] = 1024
                });
            }
        }
        else if (model.Reasoning && !CopilotThinkingPolicy.IsDisabled(model) && copilotOpts?.ThinkingEnabled == false)
        {
            // Adaptive thinking models (Opus 4.6, Sonnet 4.6) do not support
            // thinking: {type: disabled} — the API returns an empty response.
            // Instead, use adaptive mode with minimal effort so the model still
            // produces output text without expensive reasoning.
            if (CopilotThinkingPolicy.IsAdaptive(model))
            {
                body["thinking"] = BuildAdaptiveThinking();
                if (CopilotThinkingPolicy.SelectEffort(model, "low") is { } effort)
                    body["output_config"] = ToNode(new Dictionary<string, object?> { ["effort"] = effort });
            }
            else
            {
                body["thinking"] = ToNode(new Dictionary<string, object?> { ["type"] = "disabled" });
            }
        }

        if (options?.Temperature.HasValue == true && copilotOpts?.ThinkingEnabled != true)
            body["temperature"] = options.Temperature.Value;

        if (options?.ToolChoiceMode == BotNexus.Agent.Providers.Core.ToolChoice.None)
        {
            body.Remove("tools");
            body["tool_choice"] = new JsonObject { ["type"] = "none" };
        }

        return body;
    }

    private static JsonObject BuildAdaptiveThinking() => new()
    {
        ["type"] = "adaptive",
        ["display"] = "summarized",
        ["block_binding"] = new JsonObject { ["prefix_mismatch_behavior"] = "drop_block" }
    };

    private static JsonNode? ToNode<T>(T value)
    {
        var element = JsonSerializer.SerializeToElement(value);
        return JsonNode.Parse(element.GetRawText());
    }

    private static JsonNode? BuildToolChoiceNode(object toolChoice)
    {
        if (toolChoice is JsonNode node)
        {
            return node.DeepClone();
        }

        if (toolChoice is JsonElement element)
        {
            return JsonNode.Parse(element.GetRawText());
        }

        if (toolChoice is IDictionary<string, object?> dictionary)
        {
            return ToNode(dictionary);
        }

        if (toolChoice is IReadOnlyDictionary<string, object?> readOnlyDictionary)
        {
            return ToNode(readOnlyDictionary);
        }

        var choice = toolChoice as string ?? toolChoice.ToString() ?? string.Empty;
        return ToNode(choice switch
        {
            "auto" => new Dictionary<string, object?> { ["type"] = "auto" },
            "any" => new Dictionary<string, object?> { ["type"] = "any" },
            "none" => new Dictionary<string, object?> { ["type"] = "none" },
            _ => new Dictionary<string, object?> { ["type"] = "tool", ["name"] = choice }
        });
    }
}
