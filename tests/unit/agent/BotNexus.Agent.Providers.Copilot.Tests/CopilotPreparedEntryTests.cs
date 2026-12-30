using BotNexus.Agent.Providers.Copilot.Completions;
using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Copilot.Responses;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging.Abstractions;
namespace BotNexus.Agent.Providers.Copilot.Tests;
public sealed class CopilotPreparedEntryTests
{
    [Theory]
    [InlineData("github-copilot-messages")]
    [InlineData("github-copilot-responses")]
    [InlineData("github-copilot-completions")]
    public void ResolverOnlyOrigin_DirectAndSimpleRejectBeforeHttp(string api)
    {
        var model = new LlmModel("synthetic-model", "Synthetic", api, "synthetic", "https://api.individual.githubcopilot.com", false, ["text"], new ModelCost(0,0,0,0), 4096, 1024);
        using var handler = new Handler();
        using var http = new HttpClient(handler);
        IApiProvider provider = api switch
        {
            "github-copilot-messages" => new CopilotMessagesProvider(http),
            "github-copilot-responses" => new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance),
            _ => new CopilotCompletionsProvider(http, NullLogger<CopilotCompletionsProvider>.Instance)
        };
        var resolution = new ProviderModelResolution(model, new Lease());
        var copied = resolution.Model with { Name = "forwarded descriptor" };
        var context = new Context("synthetic prompt", [], []);
        Should.Throw<ProviderPreparationException>(() => provider.Stream(copied, context, new StreamOptions
        {
            ApiKey = "synthetic", Headers = new() { ["Copilot-Session-Token"] = "forged" }, Metadata = new() { ["approved"] = true }
        }));
        Should.Throw<ProviderPreparationException>(() => provider.StreamSimple(copied, context, new SimpleStreamOptions { ApiKey = "synthetic" }));
        handler.Sends.ShouldBe(0);
    }
    [Theory]
    [InlineData("github-copilot-messages")]
    [InlineData("github-copilot-responses")]
    [InlineData("github-copilot-completions")]
    public async Task ValidPreparedSimple_ThreeAdapterCopiesRetainPairedIntent(string api)
    {
        var model = new LlmModel("synthetic-model", "Synthetic", api, "synthetic", "https://api.individual.githubcopilot.com", false, ["text"], new ModelCost(0,0,0,0), 4096, 1024);
        using var handler = new PositiveHandler();
        using var http = new HttpClient(handler);
        IApiProvider provider = api switch
        {
            "github-copilot-messages" => new CopilotMessagesProvider(http),
            "github-copilot-responses" => new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance),
            _ => new CopilotCompletionsProvider(http, NullLogger<CopilotCompletionsProvider>.Instance)
        };
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        var resolution = new ProviderModelResolution(model, new Lease());
        using var run = ProviderInvocationRun.Create();
        var context = new Context("synthetic prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048, Reasoning = ThinkingLevel.Low };
        var account = new ProviderAccountIdentity("synthetic", new object(), "g", model.BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        using var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        var request = invocation.CreateRequest(context, generation);
        var options = new SimpleStreamOptions { MaxTokens = 512, ContextWindow = 2048, Reasoning = ThinkingLevel.Low,
            ApiKey = "synthetic", AccountIdentity = account, PreparedInvocation = invocation, PreparedRequest = request };
        _ = await provider.StreamSimple(resolution.Model, context, options).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
        handler.Sends.ShouldBe(1);
    }

    [Fact]
    public async Task StaleItemIdentityRecovery_BindingDisposedDuringFirstAttempt_FailsClosedWithoutRetry()
    {
        const string api = "github-copilot-responses";
        var model = new LlmModel("synthetic-model", "Synthetic", api, "synthetic", "https://api.individual.githubcopilot.com", false, ["text"], new ModelCost(0,0,0,0), 4096, 1024);
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        var resolution = new ProviderModelResolution(model, new Lease());
        using var run = ProviderInvocationRun.Create();
        var context = new Context("synthetic prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity("synthetic", new object(), "g", model.BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        var request = invocation.CreateRequest(context, generation);
        using var handler = new StaleIdentityHandler(invocation.Dispose);
        using var http = new HttpClient(handler);
        var provider = new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance);
        var options = new StreamOptions { MaxTokens = 512, ContextWindow = 2048, ApiKey = "synthetic",
            AccountIdentity = account, PreparedInvocation = invocation, PreparedRequest = request };

        await Should.ThrowAsync<ProviderPreparationException>(
            () => provider.Stream(resolution.Model, context, options).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        handler.Sends.ShouldBe(1);
    }

    [Fact]
    public async Task StaleItemIdentityRecovery_FusionBindingEndsDuringRecoveryPayloadHook_SendsNoUnattributedRetry()
    {
        const string api = "github-copilot-responses";
        const string sessionToken = "synthetic-fusion-session";
        var model = new LlmModel("synthetic-model", "Synthetic", api, "synthetic", "https://api.individual.githubcopilot.com", false, ["text"], new ModelCost(0,0,0,0), 4096, 1024);
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        var resolution = new ProviderModelResolution(model,
            new BotNexus.Agent.Providers.Copilot.Fusion.CopilotFusionLease(sessionToken, DateTimeOffset.UtcNow.AddHours(1), TimeProvider.System));
        using var run = ProviderInvocationRun.Create();
        var context = new Context("synthetic prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity("synthetic", new object(), "g", model.BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        var request = invocation.CreateRequest(context, generation);
        using var handler = new StaleIdentityHandler(() => { });
        using var http = new HttpClient(handler);
        var provider = new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance);
        var payloadCalls = 0;
        var options = new StreamOptions { MaxTokens = 512, ContextWindow = 2048, ApiKey = "synthetic",
            AccountIdentity = account, PreparedInvocation = invocation, PreparedRequest = request,
            // The recovery's entry check has already passed when its payload hook runs, so ending the
            // binding here is the window in which the retry could lose its routing token.
            OnPayload = (payload, _) =>
            {
                if (++payloadCalls == 2)
                    invocation.Dispose();
                return Task.FromResult<object?>(payload);
            } };

        var result = await provider.Stream(resolution.Model, context, options).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));

        payloadCalls.ShouldBe(2);
        result.StopReason.ShouldBe(StopReason.Error);
        handler.Sends.ShouldBe(1);
        handler.SessionTokens.ShouldBe([sessionToken]);
    }

    private sealed class StaleIdentityHandler(Action onSend) : HttpMessageHandler
    {
        public int Sends { get; private set; }
        public List<string?> SessionTokens { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            SessionTokens.Add(request.Headers.TryGetValues("Copilot-Session-Token", out var values) ? values.Single() : null);
            onSend();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "event: error\ndata: {\"type\":\"error\",\"error\":{\"code\":\"bad_request\",\"message\":\"input item ID does not belong to this connection\"}}\n\n",
                    System.Text.Encoding.UTF8, "text/event-stream")
            });
        }
    }

    private sealed class PositiveHandler : HttpMessageHandler
    {
        public int Sends { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent("data: [DONE]\n\n", System.Text.Encoding.UTF8, "text/event-stream") });
        }
    }

    private sealed class Lease : IProviderExecutionLease
    {
        public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void Dispose() { }
    }
    private sealed class Handler : HttpMessageHandler
    {
        public int Sends { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Sends++; throw new InvalidOperationException("No network allowed"); }
    }
}
