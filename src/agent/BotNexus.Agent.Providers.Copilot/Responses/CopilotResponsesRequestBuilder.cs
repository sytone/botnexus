using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Utilities;

namespace BotNexus.Agent.Providers.Copilot.Responses;

/// <summary>
/// Builds the JSON request body for the GitHub Copilot Responses API. Mirrors the
/// <see cref="BotNexus.Agent.Providers.Anthropic.AnthropicRequestBuilder"/> pattern: this type owns
/// the payload-assembly logic, while the (not-yet-extracted) message/tool conversion is supplied as
/// delegates so it can continue to live on the provider until a later refactor step relocates it to a
/// dedicated converter (#1403 step 1/6 — pure move + delegation, no behavior change).
/// </summary>
internal static class CopilotResponsesRequestBuilder
{
    internal static JsonObject Build(
        LlmModel model,
        string? systemContext,
        IReadOnlyList<Message> messages,
        IReadOnlyList<Tool>? tools,
        StreamOptions? options,
        Func<IReadOnlyList<Message>, LlmModel, JsonArray> convertMessages,
        Func<IReadOnlyList<Tool>, JsonArray> convertTools)
    {
        var input = convertMessages(messages, model);
        var usesInstructions = BotNexus.Agent.Providers.Core.Registry.ModelFamilyVersion.ContainsFamilyToken(model.Id, "mai");
        var systemPrompt = systemContext;
        if (systemPrompt is not null && !usesInstructions)
        {
            if (BotNexus.Agent.Providers.Core.Registry.ModelFamilyVersion.ContainsFamilyToken(model.Id, "gpt"))
            {
                var text = new JsonObject { ["type"] = "input_text", ["text"] = systemPrompt.SanitizeSurrogates() };
                if ((options?.CacheRetention ?? CacheRetention.Short) != CacheRetention.None)
                    text["prompt_cache_breakpoint"] = new JsonObject { ["mode"] = "explicit" };
                input.Insert(0, new JsonObject { ["role"] = "system", ["content"] = new JsonArray(text) });
            }
            else
            {
                input.Insert(0, new JsonObject
                {
                    ["role"] = model.Reasoning ? "developer" : "system",
                    ["content"] = systemPrompt.SanitizeSurrogates()
                });
            }
        }
        var payload = new JsonObject
        {
            ["model"] = model.Id,
            ["stream"] = true,
            ["store"] = false,
            ["input"] = input
        };
        if (usesInstructions && systemPrompt is not null)
            payload["instructions"] = systemPrompt.SanitizeSurrogates();
        if (options is CopilotResponsesOptions { Verbosity: not null } verbosityOptions)
        {
            if (verbosityOptions.Verbosity is not ("low" or "medium" or "high"))
                throw new InvalidOperationException("Copilot response verbosity is unsupported.");
            payload["text"] = new JsonObject { ["verbosity"] = verbosityOptions.Verbosity };
        }
        if (options?.MaxTokens is not null)
            payload["max_output_tokens"] = options.MaxTokens.Value;
        if (options?.Temperature is not null)
            payload["temperature"] = options.Temperature.Value;
        if (options is CopilotResponsesOptions { ServiceTier: not null } responsesOptions)
            payload["service_tier"] = responsesOptions.ServiceTier;
        if (options?.CacheRetention != CacheRetention.None && !string.IsNullOrWhiteSpace(options?.SessionId))
            payload["prompt_cache_key"] = options.SessionId;
        var promptCacheRetention = GetPromptCacheRetention(model.BaseUrl, options?.CacheRetention ?? CacheRetention.Short);
        if (!string.IsNullOrWhiteSpace(promptCacheRetention))
            payload["prompt_cache_retention"] = promptCacheRetention;
        if (tools is { Count: > 0 })
            payload["tools"] = convertTools(tools);
        if (model.Reasoning && !CopilotThinkingPolicy.IsDisabled(model))
        {
            var effort = options is CopilotResponsesOptions { ReasoningEffort: not null } ro
                ? CopilotThinkingPolicy.SelectEffort(model, ro.ReasoningEffort) : null;
            var summary = options is CopilotResponsesOptions { ReasoningSummary: not null } rs ? rs.ReasoningSummary : null;
            if (effort is not null || summary is not null)
            {
                payload["reasoning"] = new JsonObject
                {
                    ["effort"] = effort ?? "medium",
                    ["summary"] = summary ?? "auto"
                };
                payload["include"] = new JsonArray { "reasoning.encrypted_content" };
            }
            // The legacy OpenAI provider falls back to {effort:"none"} when the caller
            // does not request reasoning for a reasoning-capable model. Copilot has
            // never emitted that fallback, so the carve-out drops it.
        }
        if (options?.ToolChoiceMode == BotNexus.Agent.Providers.Core.ToolChoice.None)
        {
            payload.Remove("tools");
            payload["tool_choice"] = "none";
        }

        return payload;
    }

    /// <summary>
    /// Removes replayed connection-scoped item identities from a final request payload so Copilot
    /// can accept saved history on a new connection. Text, encrypted reasoning and tool call/result
    /// correlations are kept; unsigned reasoning is dropped because it is only replayable by identity.
    /// </summary>
    internal static void ResetItemIdentities(JsonObject payload)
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

    private static string? GetPromptCacheRetention(string baseUrl, CacheRetention retention)
    {
        if (retention != CacheRetention.Long)
            return null;

        return baseUrl.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase) ? "24h" : null;
    }
}
