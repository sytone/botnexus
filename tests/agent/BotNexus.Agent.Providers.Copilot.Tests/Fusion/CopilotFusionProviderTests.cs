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

    private static readonly LlmModel Standard = CopilotFusionProvider.CreateModel(CopilotFusionProvider.StandardModelId, "github-copilot", BaseUrl, [Concrete]);
    private static readonly LlmModel High = CopilotFusionProvider.CreateModel(CopilotFusionProvider.HighModelId, "github-copilot", BaseUrl, [Concrete]);
    private static readonly LlmModel Max = CopilotFusionProvider.CreateModel(CopilotFusionProvider.MaxModelId, "github-copilot", BaseUrl, [Concrete]);

    [Theory]
    [InlineData(CopilotFusionProvider.HighModelId, "hydrafusion")]
    [InlineData(CopilotFusionProvider.MaxModelId, "hydrafusion-max")]
    public async Task ResolveAsync_Hydrafusion_PostsPlanLikeTheCopilotAppAndLeasesGenerationRole(string modelId, string fusionMode)
    {
        HttpRequestMessage? captured = null;
        JsonObject? body = null;
        using var handler = new Handler(async request =>
        {
            captured = request;
            body = JsonNode.Parse(await request.Content.ShouldNotBeNull().ReadAsStringAsync())?.AsObject();
            return Ok(Plan(fusionMode));
        });
        using var http = new HttpClient(handler);
        var selected = modelId == CopilotFusionProvider.HighModelId ? High : Max;

        var resolution = await CreateProvider(http, AdapterModel).ResolveAsync(
            Request(new Context("system", [new UserMessage("Refactor the router.", 1)]), selected), CancellationToken.None);

        resolution.Model.Id.ShouldBe("mai-code-2-flash");
        resolution.ToString().ShouldNotContain(SessionToken);
        using var inference = new RecordingHandler();
        using var inferenceHttp = new HttpClient(inference);
        await SendThroughAdapterAsync(inferenceHttp, resolution);
        inference.SessionToken.ShouldBe(SessionToken);
        inference.CallRole.ShouldBe("generation");

        var request = captured.ShouldNotBeNull();
        request.RequestUri.ShouldBe(new Uri(BaseUrl + "/model/fusion"));
        request.Headers.GetValues("X-GitHub-Api-Version").ShouldHaveSingleItem().ShouldBe("2026-08-01");
        request.Headers.GetValues("X-Interaction-Type").ShouldHaveSingleItem().ShouldBe("conversation-agent");
        request.Headers.GetValues("Openai-Intent").ShouldHaveSingleItem().ShouldBe("conversation-agent");
        request.Headers.GetValues("X-Request-Id").ShouldHaveSingleItem().ShouldMatch("^fusion-[0-9a-f-]{36}:route$");

        var json = body.ShouldNotBeNull();
        json["prompt"]?.GetValue<string>().ShouldBe("Refactor the router.");
        json["fusion_mode"]?.GetValue<string>().ShouldBe(fusionMode);
        json["plan_version"]?.GetValue<string>().ShouldBe("2");
    }

    [Theory]
    [InlineData("multi-step")]
    [InlineData("unknown-role")]
    [InlineData("no-steps")]
    [InlineData("mode-mismatch")]
    [InlineData("missing-session")]
    [InlineData("expired")]
    [InlineData("unregistered-model")]
    public async Task ResolveAsync_UnsupportedHydrafusionPlan_DeniesWithoutLeakingToken(string mutation)
    {
        var plan = JsonNode.Parse(Plan("hydrafusion")).ShouldBeOfType<JsonObject>();
        var steps = plan["steps"].ShouldBeOfType<JsonArray>();
        switch (mutation)
        {
            case "multi-step": steps.Add(new JsonObject { ["role"] = "review", ["model_id"] = "mai-code-2-flash" }); break;
            case "unknown-role": steps[0].ShouldBeOfType<JsonObject>()["role"] = "review"; break;
            case "no-steps": steps.Clear(); break;
            case "mode-mismatch": plan["fusion_mode"] = "hydrafusion-max"; break;
            case "missing-session": plan.Remove("session"); break;
            case "expired": plan["session"].ShouldBeOfType<JsonObject>()["expires_at"] = Now.ToUnixTimeSeconds() - 1; break;
            case "unregistered-model": steps[0].ShouldBeOfType<JsonObject>()["model_id"] = "unknown-model"; break;
        }
        using var handler = new Handler(_ => Task.FromResult(Ok(plan.ToJsonString())));
        using var http = new HttpClient(handler);

        var error = await Should.ThrowAsync<ProviderPreparationException>(() => CreateProvider(http).ResolveAsync(
            Request(new Context("system", [new UserMessage("hello", 1)]), High), CancellationToken.None));
        error.ToString().ShouldNotContain(SessionToken);
        handler.Count.ShouldBe(1);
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
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task ResolveAsync_HttpFailure_DeniesWithoutBody(HttpStatusCode status)
    {
        using var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("PRIVATE-MARKER") }));
        using var http = new HttpClient(handler);
        var error = await Should.ThrowAsync<ProviderPreparationException>(() =>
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

        var eligible = CopilotModelDiscoveryProvider.ProjectModels(new CopilotMetadataResponse(models, [CopilotFusionProvider.StandardModelId]), BaseUrl, "work-copilot");
        var standard = eligible.Single(model => model.Api == CopilotFusionProvider.FusionApi);
        var concrete = eligible.Single(model => model.Api != CopilotFusionProvider.FusionApi);
        standard.Id.ShouldBe(CopilotFusionProvider.StandardModelId);
        standard.Provider.ShouldBe("work-copilot");
        standard.BaseUrl.ShouldBe(concrete.BaseUrl);
        standard.ContextWindow.ShouldBe(concrete.ContextWindow);
        standard.MaxTokens.ShouldBe(concrete.MaxTokens);

        CopilotModelDiscoveryProvider.ProjectModels(new CopilotMetadataResponse(models, []), BaseUrl)
            .ShouldNotContain(model => model.Api == CopilotFusionProvider.FusionApi);
        CopilotModelDiscoveryProvider.ProjectModels(new CopilotMetadataResponse(new CopilotModelsResponse { Object = "list", Data = [] }, [CopilotFusionProvider.StandardModelId]), BaseUrl)
            .ShouldBeEmpty();
    }

    [Theory]
    [InlineData("github-copilot-messages", true, null)]
    [InlineData("github-copilot-responses", true, null)]
    [InlineData("github-copilot-completions", true, null)]
    [InlineData("github-copilot-messages", true, "generation")]
    [InlineData("github-copilot-responses", true, "generation")]
    [InlineData("github-copilot-completions", true, "generation")]
    [InlineData("github-copilot-messages", false, null)]
    [InlineData("github-copilot-responses", false, null)]
    [InlineData("github-copilot-completions", false, null)]
    public async Task ConcreteAdapters_SendSessionTokenOnlyUnderFusionLease(string api, bool fusion, string? role)
    {
        var model = AdapterModel with { Api = api };
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        IProviderExecutionLease lease = fusion
            ? new CopilotFusionLease(SessionToken, DateTimeOffset.UtcNow.AddHours(1), TimeProvider.System, role)
            : new PlainLease();

        await SendThroughAdapterAsync(http, new ProviderModelResolution(model, lease));

        handler.Sends.ShouldBe(1);
        handler.SessionToken.ShouldBe(fusion ? SessionToken : null);
        handler.CallRole.ShouldBe(role);
    }

    private static readonly LlmModel AdapterModel = Concrete with { Reasoning = false, ContextWindow = 4096, MaxTokens = 1024 };

    private static async Task SendThroughAdapterAsync(HttpClient http, ProviderModelResolution resolution)
    {
        var model = resolution.Model;
        IApiProvider provider = model.Api switch
        {
            "github-copilot-messages" => new CopilotMessagesProvider(http),
            "github-copilot-responses" => new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance),
            _ => new CopilotCompletionsProvider(http, NullLogger<CopilotCompletionsProvider>.Instance)
        };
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

        _ = await provider.StreamSimple(model, context, options).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ResolveAsync_CascadePlanWithFlagDisabled_Denies()
    {
        using var handler = new Handler(_ => Task.FromResult(Ok(CascadePlan("draft", "escalation", "repair"))));
        using var http = new HttpClient(handler);

        await Should.ThrowAsync<ProviderPreparationException>(() => CreateProvider(http, AdapterModel).ResolveAsync(
            Request(new Context("system", [new UserMessage("hello", 1)]), High), CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveAsync_CascadePlanWithFlagEnabled_RunsEachStepUnderItsRoleAndSharedSession(bool withRepair)
    {
        string[] roles = withRepair ? ["draft", "escalation", "repair"] : ["draft", "escalation"];
        using var handler = new Handler(_ => Task.FromResult(Ok(CascadePlan(roles))));
        using var http = new HttpClient(handler);

        var resolution = await CreateProvider(http, AdapterModel, cascade: true).ResolveAsync(
            Request(new Context("system", [new UserMessage("Refactor the router.", 1)]), High), CancellationToken.None);

        resolution.Model.Id.ShouldBe("mai-code-2-flash");
        using var inference = new RecordingHandler();
        using var inferenceHttp = new HttpClient(inference);
        var models = await SendPlanThroughAdapterAsync(inferenceHttp, resolution);
        inference.CallRoles.ShouldBe(roles);
        inference.SessionToken.ShouldBe(SessionToken);
        models.ShouldBe(withRepair
            ? ["mai-code-2-flash", "escalation-model", "repair-model"]
            : ["mai-code-2-flash", "escalation-model"]);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("draft", "repair")]
    [InlineData("escalation", "draft")]
    [InlineData("draft", "escalation", "escalation")]
    [InlineData("draft", "escalation", "repair", "repair")]
    [InlineData("generation", "escalation")]
    public async Task ResolveAsync_UnsupportedCascadeShapeWithFlagEnabled_Denies(params string[] roles)
    {
        using var handler = new Handler(_ => Task.FromResult(Ok(CascadePlan(roles))));
        using var http = new HttpClient(handler);

        await Should.ThrowAsync<ProviderPreparationException>(() => CreateProvider(http, AdapterModel, cascade: true).ResolveAsync(
            Request(new Context("system", [new UserMessage("hello", 1)]), High), CancellationToken.None));
    }

    [Fact]
    public async Task ResolveAsync_CascadeWithUnregisteredPhaseModel_DeniesAndEndsSession()
    {
        var plan = JsonNode.Parse(CascadePlan("draft", "escalation")).ShouldBeOfType<JsonObject>();
        plan["steps"].ShouldBeOfType<JsonArray>()[1].ShouldBeOfType<JsonObject>()["model_id"] = "unknown-model";
        using var handler = new Handler(_ => Task.FromResult(Ok(plan.ToJsonString())));
        using var http = new HttpClient(handler);

        var error = await Should.ThrowAsync<ProviderPreparationException>(() => CreateProvider(http, AdapterModel, cascade: true).ResolveAsync(
            Request(new Context("system", [new UserMessage("hello", 1)]), High), CancellationToken.None));
        error.ToString().ShouldNotContain(SessionToken);
    }

    [Fact]
    public void Lease_StepViewSharesOwnerLifetimeAndCannotEndIt()
    {
        var time = new ManualTime(Now);
        var owner = new CopilotFusionLease(SessionToken, Now.AddMinutes(5), time, "draft");
        var step = owner.ForStep("escalation");

        step.CallRole.ShouldBe("escalation");
        step.TryGetSessionToken(out var token).ShouldBeTrue();
        token.ShouldBe(SessionToken);
        step.Dispose();
        owner.TryGetSessionToken(out _).ShouldBeTrue();
        owner.Dispose();
        step.TryGetSessionToken(out _).ShouldBeFalse();
    }

    private static async Task<List<string>> SendPlanThroughAdapterAsync(HttpClient http, ProviderModelResolution resolution)
    {
        var provider = new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance);
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        using var run = ProviderInvocationRun.Create();
        var context = new Context("synthetic prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity(resolution.Model.Provider, new object(), "g", BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        var model = resolution.Model;
        var models = new List<string>();
        while (true)
        {
            models.Add(model.Id);
            var options = new SimpleStreamOptions
            {
                MaxTokens = 512, ContextWindow = 2048, ApiKey = "synthetic", AccountIdentity = account,
                PreparedInvocation = invocation, PreparedRequest = invocation.CreateRequest(context, generation)
            };
            _ = await provider.StreamSimple(model, context, options).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (!invocation.TryGetNextPhase(out var phase, out var next))
                return models;
            invocation = invocation.BindPhase(run, phase, context, generation, execution, (_, _) => ValueTask.CompletedTask);
            model = next;
        }
    }

    [Theory]
    [InlineData("Copilot-Session-Token")]
    [InlineData("x-copilot-fusion-call-role")]
    public void ConcreteAdapters_RejectCallerSuppliedFusionHeaders(string header)
    {
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var model = Concrete with { Api = "github-copilot-responses" };
        var options = new StreamOptions { ApiKey = "synthetic", Headers = new Dictionary<string, string> { [header] = "forged" } };

        Should.Throw<ProviderPreparationException>(() =>
            new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance).Stream(model, new Context("system", []), options));
        handler.Sends.ShouldBe(0);
    }

    private static CopilotFusionProvider CreateProvider(HttpClient http, LlmModel? concrete = null, bool cascade = false)
    {
        var target = concrete ?? Concrete;
        return new(http, (provider, id) => provider == target.Provider && id == target.Id ? target
            : provider == target.Provider && id is "escalation-model" or "repair-model" ? target with { Id = id }
            : provider == Standard.Provider && id == Standard.Id ? Standard : null,
            NullLogger<CopilotFusionProvider>.Instance, new ManualTime(Now), () => Task.FromResult(cascade));
    }

    private static string CascadePlan(params string[] roles)
    {
        var plan = JsonNode.Parse(Plan("hydrafusion")).ShouldBeOfType<JsonObject>();
        plan["fusion_pattern"] = "cascade";
        var steps = new JsonArray();
        foreach (var role in roles)
        {
            steps.Add(new JsonObject
            {
                ["role"] = role,
                ["model_id"] = role switch { "escalation" => "escalation-model", "repair" => "repair-model", _ => "mai-code-2-flash" }
            });
        }
        plan["steps"] = steps;
        return plan.ToJsonString();
    }

    private static ProviderModelResolutionRequest Request(Context context, LlmModel? selected = null) => new(selected ?? Standard, context,
        new GenerationOptions { MaxTokens = 1024 }, new ProviderExecutionOptions { ApiKey = "synthetic-key" });

    private static string Plan(string fusionMode) => $$$"""
        {"fusion_mode":"{{{fusionMode}}}","fusion_pattern":"solo","plan_version":"2","policy_version":"synthetic-policy",
         "matched_rule":"synthetic-rule","hydra_scores":{"code_gen":0.1,"debugging":0.1,"reasoning":0.1,"tool_use":0.1},
         "context_window":2,"steps":[{"role":"generation","model_id":"mai-code-2-flash"}],
         "session":{"token":"{{{SessionToken}}}","expires_at":{{{Now.ToUnixTimeSeconds() + 3600}}}}}
        """;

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
        public string? CallRole { get; private set; }
        public List<string?> CallRoles { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            SessionToken = request.Headers.TryGetValues("Copilot-Session-Token", out var values) ? values.Single() : null;
            CallRole = request.Headers.TryGetValues("X-Copilot-Fusion-Call-Role", out var roles) ? roles.Single() : null;
            CallRoles.Add(CallRole);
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
