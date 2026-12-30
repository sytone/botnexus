using System.Net;
using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Copilot.Completions;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Fusion;
using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Copilot.Responses;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Copilot.Tests.Fusion;

public sealed class CopilotFusionProviderTests
{
    private const string BaseUrl = "https://api.individual.githubcopilot.com";
    private const string SessionToken = "synthetic-fusion-session";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_797_700_000);

    private static readonly LlmModel Concrete = new("mai-code-2-flash", "MAI Code 2 Flash", "github-copilot-responses",
        "github-copilot", BaseUrl, true, ["text"], new ModelCost(0, 0, 0, 0), 200_000, 32_000);

    private static readonly LlmModel Standard = CopilotFusionProvider.CreateStandardModel("github-copilot", BaseUrl, [Concrete]);

    [Theory]
    [InlineData("github-copilot-responses", true)]
    [InlineData("github-copilot-messages", true)]
    [InlineData("github-copilot-completions", true)]
    [InlineData(CopilotFusionProvider.FusionApi, false)]
    [InlineData("openai-responses", false)]
    public void AdmitsConcrete_AcceptsOnlyCopilotWireApis(string api, bool admitted)
    {
        using var http = new HttpClient();

        CreateProvider(http).AdmitsConcrete(Concrete with { Api = api }).ShouldBe(admitted);
    }

    [Fact]
    public async Task ResolveAsync_PostsAutoLikeTheCopilotAppAndReturnsRegisteredConcrete()
    {
        HttpRequestMessage? captured = null;
        JsonObject? body = null;
        using var handler = new Handler(async request =>
        {
            captured = request;
            body = JsonNode.Parse(await request.Content.ShouldNotBeNull().ReadAsStringAsync())?.AsObject();
            return Ok(Route());
        });
        using var http = new HttpClient(handler);
        var context = new Context("system", [
            new UserMessage("first question", 1),
            new UserMessage("List the files and summarise.", 2),
            new UserMessage("host capacity section", 3) { IsRequestOnlyContext = true }
        ]);

        var resolution = await CreateProvider(http).ResolveAsync(Request(context), CancellationToken.None);

        resolution.Model.Id.ShouldBe("mai-code-2-flash");
        resolution.Model.Api.ShouldBe("github-copilot-responses");
        resolution.ToString().ShouldNotContain(SessionToken);

        var request = captured.ShouldNotBeNull();
        request.Method.ShouldBe(HttpMethod.Post);
        request.RequestUri.ShouldBe(new Uri(BaseUrl + "/auto"));
        request.Headers.Authorization.ShouldNotBeNull().Parameter.ShouldBe("synthetic-key");
        request.Headers.GetValues("Copilot-Integration-Id").ShouldHaveSingleItem().ShouldBe("copilot-developer-app");
        request.Headers.GetValues("Editor-Version").ShouldHaveSingleItem().ShouldBe("github/autopilot/1.8.0");
        request.Headers.GetValues("X-GitHub-Api-Version").ShouldHaveSingleItem().ShouldBe("2026-08-01");
        request.Headers.GetValues("X-Initiator").ShouldHaveSingleItem().ShouldBe("user");
        request.Headers.GetValues("Openai-Intent").ShouldHaveSingleItem().ShouldBe("conversation-agent");

        var json = body.ShouldNotBeNull();
        json["prompt"]?.GetValue<string>().ShouldBe("List the files and summarise.");
        json["tier"]?.GetValue<string>().ShouldBe("balance");
        json["fusion"]?.GetValue<bool>().ShouldBe(true);
        json["has_image"]?.GetValue<bool>().ShouldBe(false);
        json["multi_turn"]?["routing_intent"]?.GetValue<string>().ShouldBe("anchor");
        json["multi_turn"]?["turns_since_anchor"]?.GetValue<int>().ShouldBe(0);
    }

    [Theory]
    [InlineData("missing-token")]
    [InlineData("blank-token")]
    [InlineData("missing-selected")]
    [InlineData("unregistered-model")]
    [InlineData("fusion-selected")]
    [InlineData("expired")]
    [InlineData("missing-expiry")]
    [InlineData("not-json")]
    public async Task ResolveAsync_IncompatibleRoute_DeniesWithoutLeakingToken(string mutation)
    {
        var route = JsonNode.Parse(Route()).ShouldBeOfType<JsonObject>();
        var payload = mutation switch
        {
            "missing-token" => Remove(route, "session_token"),
            "blank-token" => Set(route, "session_token", " "),
            "missing-selected" => Remove(route, "selected_model"),
            "unregistered-model" => SetSelected(route, "unknown-model"),
            "fusion-selected" => SetSelected(route, CopilotFusionProvider.StandardModelId),
            "expired" => Set(route, "expires_at", Now.ToUnixTimeSeconds() - 1),
            "missing-expiry" => Remove(route, "expires_at"),
            _ => "{" + SessionToken
        };
        using var handler = new Handler(_ => Task.FromResult(Ok(payload)));
        using var http = new HttpClient(handler);

        var error = await Should.ThrowAsync<ProviderPreparationException>(() =>
            CreateProvider(http).ResolveAsync(Request(new Context("system", [new UserMessage("hello", 1)])), CancellationToken.None));
        error.ToString().ShouldNotContain(SessionToken);
        handler.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ResolveAsync_HttpPolicyFailure_DeniesWithoutBody(HttpStatusCode status)
    {
        using var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("PRIVATE-MARKER") }));
        using var http = new HttpClient(handler);
        var error = await Should.ThrowAsync<ProviderPreparationException>(() =>
            CreateProvider(http).ResolveAsync(Request(new Context("system", [new UserMessage("hello", 1)])), CancellationToken.None));
        error.ToString().ShouldNotContain("PRIVATE-MARKER");
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task ResolveAsync_TransientHttpFailure_IsRetryableWithoutBody(HttpStatusCode status)
    {
        using var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("PRIVATE-MARKER") }));
        using var http = new HttpClient(handler);
        var error = await Should.ThrowAsync<ProviderTransientPreparationException>(() =>
            CreateProvider(http).ResolveAsync(Request(new Context("system", [new UserMessage("hello", 1)])), CancellationToken.None));
        error.ToString().ShouldNotContain("PRIVATE-MARKER");
    }

    [Fact]
    public async Task ResolveAsync_CancelledOrUnsupportedEndpointOrNoPrompt_SendsNothing()
    {
        using var handler = new Handler(_ => Task.FromResult(Ok(Route())));
        using var http = new HttpClient(handler);
        var provider = CreateProvider(http);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            provider.ResolveAsync(Request(new Context("system", [new UserMessage("hello", 1)])), cancellation.Token));
        await Should.ThrowAsync<ProviderPreparationException>(() => provider.ResolveAsync(
            Request(new Context("system", [new UserMessage("hello", 1)])) with { SelectedModel = Standard with { BaseUrl = "https://example.com" } },
            CancellationToken.None));
        await Should.ThrowAsync<ProviderPreparationException>(() =>
            provider.ResolveAsync(Request(new Context("system", [])), CancellationToken.None));
        handler.Count.ShouldBe(0);
    }

    [Fact]
    public void Stream_SyntheticSelectionCannotInfer()
    {
        using var handler = new Handler(_ => Task.FromResult(Ok(Route())));
        using var http = new HttpClient(handler);
        var provider = CreateProvider(http);
        Should.Throw<ProviderPreparationException>(() => provider.Stream(Standard, new Context("system", [])));
        Should.Throw<ProviderPreparationException>(() => provider.StreamSimple(Standard, new Context("system", [])));
        handler.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Lease_ExpiresAndDisposes_FailClosed()
    {
        var time = new ManualTime(Now);
        using var lease = new CopilotFusionLease(SessionToken, Now.AddMinutes(5), time);
        await lease.ValidateAsync(null, CancellationToken.None);
        lease.ToString().ShouldNotContain(SessionToken);

        time.Advance(TimeSpan.FromMinutes(5));
        await Should.ThrowAsync<ProviderPreparationException>(async () => await lease.ValidateAsync(null, CancellationToken.None));

        var disposed = new CopilotFusionLease(SessionToken, Now.AddMinutes(5), new ManualTime(Now));
        disposed.Dispose();
        await Should.ThrowAsync<ProviderPreparationException>(async () => await disposed.ValidateAsync(null, CancellationToken.None));
    }

    [Fact]
    public void Discovery_ProjectsStandardOnlyWhenTierEligibleAndModelsExist()
    {
        var models = new CopilotModelsResponse
        {
            Object = "list",
            Data = [new CopilotModelInfo { Id = "gpt-5.4", SupportedEndpoints = ["/responses"] }]
        };

        var eligible = CopilotModelDiscoveryProvider.ProjectModels(new CopilotMetadataResponse(models, true), BaseUrl, "work-copilot");
        var standard = eligible.Single(model => model.Api == CopilotFusionProvider.FusionApi);
        var concrete = eligible.Single(model => model.Api != CopilotFusionProvider.FusionApi);
        standard.Id.ShouldBe(CopilotFusionProvider.StandardModelId);
        standard.Provider.ShouldBe("work-copilot");
        standard.BaseUrl.ShouldBe(concrete.BaseUrl);
        standard.ContextWindow.ShouldBe(concrete.ContextWindow);
        standard.MaxTokens.ShouldBe(concrete.MaxTokens);

        CopilotModelDiscoveryProvider.ProjectModels(new CopilotMetadataResponse(models, false), BaseUrl)
            .ShouldNotContain(model => model.Api == CopilotFusionProvider.FusionApi);
        CopilotModelDiscoveryProvider.ProjectModels(new CopilotMetadataResponse(new CopilotModelsResponse { Object = "list", Data = [] }, true), BaseUrl)
            .ShouldBeEmpty();
    }

    [Theory]
    [InlineData("github-copilot-messages", true)]
    [InlineData("github-copilot-responses", true)]
    [InlineData("github-copilot-completions", true)]
    [InlineData("github-copilot-messages", false)]
    [InlineData("github-copilot-responses", false)]
    [InlineData("github-copilot-completions", false)]
    public async Task ConcreteAdapters_SendSessionTokenOnlyUnderFusionLease(string api, bool fusion)
    {
        var model = Concrete with { Api = api, Reasoning = false, ContextWindow = 4096, MaxTokens = 1024 };
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        IApiProvider provider = api switch
        {
            "github-copilot-messages" => new CopilotMessagesProvider(http),
            "github-copilot-responses" => new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance),
            _ => new CopilotCompletionsProvider(http, NullLogger<CopilotCompletionsProvider>.Instance)
        };
        IProviderExecutionLease lease = fusion
            ? new CopilotFusionLease(SessionToken, DateTimeOffset.UtcNow.AddHours(1), TimeProvider.System)
            : new PlainLease();
        var resolution = new ProviderModelResolution(model, lease);
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        using var run = ProviderInvocationRun.Create();
        var context = new Context("synthetic prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity(model.Provider, new object(), "g", BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        using var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        var options = new SimpleStreamOptions
        {
            MaxTokens = 512, ContextWindow = 2048, ApiKey = "synthetic", AccountIdentity = account,
            PreparedInvocation = invocation, PreparedRequest = invocation.CreateRequest(context, generation)
        };

        _ = await provider.StreamSimple(resolution.Model, context, options).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));

        handler.Sends.ShouldBe(1);
        handler.SessionToken.ShouldBe(fusion ? SessionToken : null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SessionHeader_BindingEndedBeforeSend_FailsClosedOnlyForFusionLease(bool fusion)
    {
        var model = Concrete with { Reasoning = false, ContextWindow = 4096, MaxTokens = 1024 };
        IProviderExecutionLease lease = fusion
            ? new CopilotFusionLease(SessionToken, DateTimeOffset.UtcNow.AddHours(1), TimeProvider.System)
            : new PlainLease();
        var resolution = new ProviderModelResolution(model, lease);
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        using var run = ProviderInvocationRun.Create();
        var context = new Context("synthetic prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity(model.Provider, new object(), "g", BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        var options = new StreamOptions
        {
            MaxTokens = 512, ContextWindow = 2048, ApiKey = "synthetic", AccountIdentity = account,
            PreparedInvocation = invocation, PreparedRequest = invocation.CreateRequest(context, generation)
        };

        // The binding can end between the entry guard and the send (for example during an asynchronous
        // payload hook). A Fusion-routed request must then fail rather than go out without its token.
        invocation.Dispose();
        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/responses");
        var headers = new Dictionary<string, string>();

        if (fusion)
        {
            Should.Throw<ProviderPreparationException>(() => CopilotFusionSession.Apply(request, options));
            Should.Throw<ProviderPreparationException>(() => CopilotFusionSession.Apply(headers, options));
        }
        else
        {
            CopilotFusionSession.Apply(request, options);
            CopilotFusionSession.Apply(headers, options);
        }

        request.Headers.Contains(CopilotFusionSession.HeaderName).ShouldBeFalse();
        headers.ShouldNotContainKey(CopilotFusionSession.HeaderName);
    }

    private static CopilotFusionProvider CreateProvider(HttpClient http)
        => new(http, static (provider, id) => provider == Concrete.Provider && id == Concrete.Id ? Concrete
            : provider == Standard.Provider && id == Standard.Id ? Standard : null,
            NullLogger<CopilotFusionProvider>.Instance, new ManualTime(Now));

    private static ProviderModelResolutionRequest Request(Context context) => new(Standard, context,
        new GenerationOptions { MaxTokens = 1024 }, new ProviderExecutionOptions { ApiKey = "synthetic-key" });

    private static string Route() => $$"""
        {"session_token":"{{SessionToken}}","tier":"balance","expires_at":{{Now.ToUnixTimeSeconds() + 3600}},
         "selected_model":{"id":"mai-code-2-flash","name":"MAI Code 2 Flash","supported_endpoints":["/responses","ws:/responses"]},
         "selection_reason":"Copilot Fusion selected MAI Code 2 Flash since the task has low complexity."}
        """;

    private static string Remove(JsonObject route, string name)
    {
        route.Remove(name);
        return route.ToJsonString();
    }

    private static string Set(JsonObject route, string name, JsonNode value)
    {
        route[name] = value;
        return route.ToJsonString();
    }

    private static string SetSelected(JsonObject route, string id)
    {
        route["selected_model"].ShouldBeOfType<JsonObject>()["id"] = id;
        return route.ToJsonString();
    }

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Count++;
            return respond(request);
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public int Sends { get; private set; }
        public string? SessionToken { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            SessionToken = request.Headers.TryGetValues("Copilot-Session-Token", out var values) ? values.Single() : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("data: [DONE]\n\n", System.Text.Encoding.UTF8, "text/event-stream") });
        }
    }

    private sealed class PlainLease : IProviderExecutionLease
    {
        public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
