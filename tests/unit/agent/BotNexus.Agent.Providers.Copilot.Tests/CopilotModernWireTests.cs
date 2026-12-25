using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Copilot.Responses;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Copilot.Tests;

public sealed class CopilotModernWireTests
{
    private const string HostText = "  Exact BotNexus host text\r\nSecond line\nRésumé 🚢\n  ";

    [Theory]
    [InlineData("claude-haiku-5.5", true, "[\"low\",\"medium\"]", "adaptive", "low")]
    [InlineData("claude-opus-4.6", false, "[\"low\",\"medium\"]", "enabled", null)]
    [InlineData("claude-opus-4.6", true, "[]", null, null)]
    [InlineData("claude-opus-4.6", true, "false", null, null)]
    public async Task Messages_Simple_UsesAdvertisedCapabilitiesAndPreservesTaskBounds(
        string id, bool adaptive, string efforts, string? expectedType, string? expectedEffort)
    {
        var model = Model(id, "github-copilot-messages", adaptive, efforts);
        using var handler = new Handler(messages: true);
        using var http = new HttpClient(handler);
        var provider = new CopilotMessagesProvider(http);
        var result = await provider.StreamSimple(model, Context(), new SimpleStreamOptions
        {
            ApiKey = "synthetic-token", Reasoning = ThinkingLevel.Low, MaxTokens = 3072,
            ToolChoiceMode = ToolChoice.None
        }).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
        result.StopReason.ShouldNotBe(StopReason.Error);
        var body = handler.Body.ShouldNotBeNull();
        body["max_tokens"].ShouldNotBeNull().GetValue<int>().ShouldBe(3072);
        body["system"].ShouldBeOfType<JsonArray>()[0].ShouldBeOfType<JsonObject>()["text"].ShouldNotBeNull().GetValue<string>().ShouldBe(HostText);
        body["tools"].ShouldBeNull();
        body["tool_choice"].ShouldBeOfType<JsonObject>()["type"].ShouldNotBeNull().GetValue<string>().ShouldBe("none");
        if (expectedType is null)
        {
            body["thinking"].ShouldBeNull();
            body["output_config"].ShouldBeNull();
        }
        else
        {
            var thinking = body["thinking"].ShouldBeOfType<JsonObject>();
            thinking["type"].ShouldNotBeNull().GetValue<string>().ShouldBe(expectedType);
            if (expectedType == "adaptive")
            {
                thinking["display"].ShouldNotBeNull().GetValue<string>().ShouldBe("summarized");
                thinking["block_binding"].ShouldBeOfType<JsonObject>()["prefix_mismatch_behavior"].ShouldNotBeNull().GetValue<string>().ShouldBe("drop_block");
                body["output_config"].ShouldBeOfType<JsonObject>()["effort"].ShouldNotBeNull().GetValue<string>().ShouldBe(expectedEffort);
                handler.Headers["anthropic-beta"].ShouldContain("thinking-binding-controls-2026-08-01");
                handler.Headers["anthropic-beta"].ShouldNotContain("interleaved-thinking-2025-05-14");
            }
            else
            {
                thinking["budget_tokens"].ShouldNotBeNull().GetValue<int>().ShouldBeLessThan(3072);
                body["output_config"].ShouldBeNull();
            }
        }
        handler.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Messages_Direct_AdvertisedEffortClampsAndDoesNotTrustName()
    {
        var model = Model("claude-haiku-5.5", "github-copilot-messages", true, "[\"low\",\"medium\"]");
        using var handler = new Handler(messages: true);
        using var http = new HttpClient(handler);
        var provider = new CopilotMessagesProvider(http);
        _ = await provider.Stream(model, Context(), new CopilotMessagesOptions
        {
            ApiKey = "synthetic-token", ThinkingEnabled = true, Effort = "high", MaxTokens = 3072
        }).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var body = handler.Body.ShouldNotBeNull();
        body["thinking"].ShouldBeOfType<JsonObject>()["type"].ShouldNotBeNull().GetValue<string>().ShouldBe("adaptive");
        body["output_config"].ShouldBeOfType<JsonObject>()["effort"].ShouldNotBeNull().GetValue<string>().ShouldBe("medium");
        body["max_tokens"].ShouldNotBeNull().GetValue<int>().ShouldBe(3072);
    }

    [Theory]
    [InlineData("gpt-6.1", false, "[\"low\",\"medium\"]")]
    [InlineData("mai-model", true, "[\"low\",\"medium\"]")]
    public async Task Responses_Direct_PreservesHostTextInModelSpecificLayout(string id, bool instructions, string efforts)
    {
        var model = Model(id, "github-copilot-responses", null, efforts);
        using var handler = new Handler(messages: false);
        using var http = new HttpClient(handler);
        var provider = new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance);
        _ = await provider.Stream(model, Context(), new CopilotResponsesOptions
        {
            ApiKey = "synthetic-token", MaxTokens = 3072, ToolChoiceMode = ToolChoice.None,
            ReasoningEffort = "high", Verbosity = "low"
        }).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var body = handler.Body.ShouldNotBeNull();
        var input = body["input"].ShouldBeOfType<JsonArray>();
        if (instructions)
        {
            body["instructions"].ShouldNotBeNull().GetValue<string>().ShouldBe(HostText);
            input[0].ShouldBeOfType<JsonObject>()["role"].ShouldNotBeNull().GetValue<string>().ShouldBe("user");
        }
        else
        {
            body["instructions"].ShouldBeNull();
            var system = input[0].ShouldBeOfType<JsonObject>();
            system["role"].ShouldNotBeNull().GetValue<string>().ShouldBe("system");
            var text = system["content"].ShouldBeOfType<JsonArray>()[0].ShouldBeOfType<JsonObject>();
            text["type"].ShouldNotBeNull().GetValue<string>().ShouldBe("input_text");
            text["text"].ShouldNotBeNull().GetValue<string>().ShouldBe(HostText);
            text["prompt_cache_breakpoint"].ShouldBeOfType<JsonObject>()
                .ToJsonString().ShouldBe("""{"mode":"explicit"}""");
        }
        body["text"].ShouldBeOfType<JsonObject>()["verbosity"].ShouldNotBeNull().GetValue<string>().ShouldBe("low");
        body["reasoning"].ShouldBeOfType<JsonObject>()["effort"].ShouldNotBeNull().GetValue<string>().ShouldBe("medium");
        body["max_output_tokens"].ShouldNotBeNull().GetValue<int>().ShouldBe(3072);
        body["tools"].ShouldBeNull();
        body["tool_choice"].ShouldNotBeNull().GetValue<string>().ShouldBe("none");
        input.ToJsonString().ShouldContain("Real user input");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("false")]
    [InlineData("[\"unknown\"]")]
    public async Task Responses_ExplicitDisabledEffort_RemovesCallerReasoning(string efforts)
    {
        var model = Model("gpt-6.1", "github-copilot-responses", null, efforts) with { Reasoning = true };
        using var handler = new Handler(messages: false);
        using var http = new HttpClient(handler);
        var provider = new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance);
        _ = await provider.Stream(model, Context(), new CopilotResponsesOptions
        {
            ApiKey = "synthetic-token", ReasoningEffort = "high", MaxTokens = 3072, CacheRetention = CacheRetention.None
        }).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var body = handler.Body.ShouldNotBeNull();
        body["reasoning"].ShouldBeNull();
        body["include"].ShouldBeNull();
        body.ToJsonString().ShouldNotContain("prompt_cache_breakpoint");
        body["text"].ShouldBeNull();
    }

    [Fact]
    public async Task Responses_Simple_MaiAdvertisedEffortIsUsed()
    {
        var model = Model("mai-model", "github-copilot-responses", null, "[\"low\",\"medium\"]");
        using var handler = new Handler(messages: false);
        using var http = new HttpClient(handler);
        var provider = new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance);
        _ = await provider.StreamSimple(model, Context(), new SimpleStreamOptions { ApiKey = "synthetic-token", Reasoning = ThinkingLevel.High, MaxTokens = 3072 })
            .GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var body = handler.Body.ShouldNotBeNull();
        body["instructions"].ShouldNotBeNull().GetValue<string>().ShouldBe(HostText);
        body["reasoning"].ShouldBeOfType<JsonObject>()["effort"].ShouldNotBeNull().GetValue<string>().ShouldBe("medium");
        body["max_output_tokens"].ShouldNotBeNull().GetValue<int>().ShouldBe(3072);
    }

    [Fact]
    public async Task Messages_AbsentCapabilities_RetainsLegacyAdaptiveFallback()
    {
        var model = new LlmModel("claude-sonnet-4.6", "Legacy fixture", "github-copilot-messages", "legacy-wire-control",
            "https://api.individual.githubcopilot.com", true, ["text"], new ModelCost(0, 0, 0, 0), 28000, 8192);
        using var handler = new Handler(messages: true);
        using var http = new HttpClient(handler);
        _ = await new CopilotMessagesProvider(http).StreamSimple(model, Context(),
            new SimpleStreamOptions { ApiKey = "synthetic-token", Reasoning = ThinkingLevel.Low, MaxTokens = 3072 })
            .GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var body = handler.Body.ShouldNotBeNull();
        body["thinking"].ShouldBeOfType<JsonObject>()["type"].ShouldNotBeNull().GetValue<string>().ShouldBe("adaptive");
        body["max_tokens"].ShouldNotBeNull().GetValue<int>().ShouldBe(3072);
        body["output_config"].ShouldBeOfType<JsonObject>()["effort"].ShouldNotBeNull().GetValue<string>().ShouldBe("low");
    }

    [Fact]
    public async Task Responses_WhitespaceOnlyHostText_IsNotDropped()
    {
        var model = Model("gpt-6.1", "github-copilot-responses", null, "[\"low\"]");
        using var handler = new Handler(messages: false);
        using var http = new HttpClient(handler);
        var provider = new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance);
        _ = await provider.Stream(model, Context() with { SystemContext = "  \r\n" },
            new CopilotResponsesOptions { ApiKey = "synthetic-token", MaxTokens = 3072 })
            .GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
        handler.Body.ShouldNotBeNull()["input"].ShouldBeOfType<JsonArray>()[0].ShouldBeOfType<JsonObject>()["content"]
            .ShouldBeOfType<JsonArray>()[0].ShouldBeOfType<JsonObject>()["text"].ShouldNotBeNull().GetValue<string>().ShouldBe("  \r\n");
    }

    private static LlmModel Model(string id, string api, bool? adaptive, string efforts)
    {
        var info = JsonSerializer.Deserialize<CopilotModelInfo>("{\"id\":\"" + id + "\",\"capabilities\":{\"supports\":{\"reasoning_effort\":" + efforts + "},\"limits\":{\"max_prompt_tokens\":28000,\"max_output_tokens\":8192}},\"supported_endpoints\":[\"" + (api.EndsWith("messages", StringComparison.Ordinal) ? "/v1/messages" : "/responses") + "\"]}").ShouldNotBeNull();
        info.Capabilities.ShouldNotBeNull().Supports.ShouldNotBeNull().AdaptiveThinking = adaptive;
        return CopilotModelDiscoveryProvider.MapToLlmModel(info).ShouldNotBeNull();
    }

    private static Context Context() => new(HostText,
        [new UserMessage(new UserMessageContent("Real user input"), 1_700_000_000_000L)],
        [new Tool("synthetic_tool", "Synthetic tool only", JsonSerializer.SerializeToElement(new { type = "object", properties = new { } }))]);

    private sealed class Handler(bool messages) : HttpMessageHandler
    {
        public JsonObject? Body { get; private set; }
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Count { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            var content = request.Content.ShouldNotBeNull();
            Body = JsonNode.Parse(await content.ReadAsStringAsync(cancellationToken)).ShouldBeOfType<JsonObject>();
            foreach (var header in request.Headers) Headers[header.Key] = string.Join(",", header.Value);
            var sse = messages
                ? "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"synthetic-message\"}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n"
                : "event: response.completed\ndata: {\"response\":{\"id\":\"synthetic-response\",\"status\":\"completed\"}}\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
        }
    }
}
