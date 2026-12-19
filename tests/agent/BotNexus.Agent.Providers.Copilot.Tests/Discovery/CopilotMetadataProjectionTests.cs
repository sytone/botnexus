using System.Net;
using System.Text.Json;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Fusion;
using BotNexus.Agent.Providers.Copilot.Headers;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Copilot.Tests.Discovery;

public sealed class CopilotMetadataProjectionTests
{
    [Fact]
    public async Task Discovery_UsesMetaWithoutInvokingTheStandardRouter()
    {
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var provider = new CopilotModelDiscoveryProvider(new CopilotDiscoveryClient(http),
            _ => Task.FromResult<(string?, string?)>(("synthetic-token", "https://api.individual.githubcopilot.com")),
            NullLogger<CopilotModelDiscoveryProvider>.Instance, "synthetic-instance");
        var models = (await provider.DiscoverModelsAsync()).ShouldNotBeNull();
        var model = models.Where(static m => m.Api != CopilotFusionProvider.FusionApi).ShouldHaveSingleItem();
        model.Provider.ShouldBe("synthetic-instance");
        model.Reasoning.ShouldBeTrue();
        model.Api.ShouldBe("github-copilot-messages");
        handler.Paths.ShouldBe(["/meta"]);
    }

    [Theory]
    [InlineData("[\"low\",\"medium\"]", true, false)]
    [InlineData("[\"xhigh\"]", true, true)]
    [InlineData("[]", false, false)]
    [InlineData("false", false, false)]
    [InlineData("[\"unknown\"]", false, false)]
    public void Projection_AdvertisedEffort_OverridesNameFallback(string effort, bool reasoning, bool extraHigh)
    {
        var info = JsonSerializer.Deserialize<CopilotModelInfo>("{\"id\":\"claude-opus-4.6\",\"supported_endpoints\":[\"/v1/messages\"],\"capabilities\":{\"supports\":{\"reasoning_effort\":" + effort + "}}}").ShouldNotBeNull();
        var model = CopilotModelDiscoveryProvider.MapToLlmModel(info).ShouldNotBeNull();
        model.Reasoning.ShouldBe(reasoning);
        model.SupportsExtraHighThinking.ShouldBe(extraHigh);
        CopilotResolvedModelDescriptors.Get(model).ReasoningEffort.ShouldNotBeNull();
    }

    [Fact]
    public void Projection_AdaptiveAndEndpoints_PreserveMissingFalseAndEmpty()
    {
        var model = CopilotModelDiscoveryProvider.MapToLlmModel(new CopilotModelInfo
        {
            Id = "claude-sonnet-4.6",
            Capabilities = new CopilotModelCapabilities { Supports = new CopilotModelSupports { AdaptiveThinking = false, ReasoningEffort = [] } }
        }).ShouldNotBeNull();
        var descriptor = CopilotResolvedModelDescriptors.Get(model);
        descriptor.AdaptiveThinking.ShouldBeFalse();
        descriptor.ReasoningEffort.ShouldNotBeNull().ShouldBeEmpty();
        descriptor.AdvertisedEndpoints.ShouldBeNull();
    }

    [Fact]
    public void ClientPolicy_VersionsAreDistinctAndCorrelationIsRequestScoped()
    {
        CopilotClientPolicy.MetadataVersion.ShouldBe("2026-09-21");
        CopilotClientPolicy.InferenceVersion.ShouldBe("2026-08-01");
        var first = CopilotClientPolicy.CreateHeaders(CopilotClientPolicy.InferenceVersion);
        var second = CopilotClientPolicy.CreateHeaders(CopilotClientPolicy.InferenceVersion);
        first["X-Interaction-Id"].ShouldNotBe(second["X-Interaction-Id"]);
        first["User-Agent"].ShouldEndWith(" term/unknown client/github/autopilot");
        first["Copilot-Integration-Id"].ShouldBe("copilot-developer-app");
        first.ShouldNotContainKey("Editor-Plugin-Version");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri.ShouldNotBeNull().AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"models":{"object":"list","data":[{"id":"synthetic-model","capabilities":{"limits":{"max_context_window_tokens":32000,"max_output_tokens":4096,"max_prompt_tokens":28000},"supports":{"adaptive_thinking":true,"reasoning_effort":["low"]}},"supported_endpoints":["/v1/messages"]}]},"auto":{"default_tier":"balance","tiers":[{"id":"balance","type":"auto","tier_level":"standard","status":{"enabled":true,"tier_picker_enabled":true}}]}}
                    """)
            });
        }
    }
}
