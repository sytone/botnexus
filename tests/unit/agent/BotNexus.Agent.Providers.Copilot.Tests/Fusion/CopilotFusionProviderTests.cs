using BotNexus.Agent.Providers.Core.Streaming;
using BotNexus.Agent.Providers.Core.Resilience;
using System.Net;
using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Copilot.Completions;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Fusion;
using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Copilot.Responses;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Logging;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Copilot.Tests.Fusion;

public sealed class CopilotFusionProviderTests
{
    [Fact]
    public void FusionPlan_DoesNotPrintOrSerializeSessionToken()
    {
        var plan = new CopilotFusionProvider.FusionPlan(SessionToken, Now, "single", [("generation", Concrete.Id)]);
        plan.ToString().ShouldNotContain(SessionToken);
        System.Text.Json.JsonSerializer.Serialize(plan).ShouldNotContain(SessionToken);
    }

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
    [InlineData(CopilotFusionProvider.HighModelId, "hydrafusion")]
    [InlineData(CopilotFusionProvider.MaxModelId, "hydrafusion-max")]
    public async Task ResolveAsync_ImageRequestRejectsTextOnlyPlanModel(string modelId, string mode)
    {
        var textOnly = Concrete with { Input = ["text"] };
        using var handler = new Handler(_ => Task.FromResult(Ok(Plan(mode))));
        using var http = new HttpClient(handler);
        var selected = modelId == CopilotFusionProvider.HighModelId ? High : Max;
        var context = new Context("system", [
            new UserMessage(new UserMessageContent([
                new TextContent("Describe this image."),
                new ImageContent("AAAA", "image/png")
            ]), 1)
        ]);

        await Should.ThrowAsync<ProviderPreparationException>(() =>
            CreateProvider(http, textOnly).ResolveAsync(
                Request(context, selected), CancellationToken.None));

        handler.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(CopilotFusionProvider.StandardModelId, "balance", false)]
    [InlineData(CopilotFusionProvider.HighModelId, "hydrafusion", false)]
    [InlineData(CopilotFusionProvider.MaxModelId, "hydrafusion-max", false)]
    [InlineData(CopilotFusionProvider.HighModelId, "hydrafusion", true)]
    [InlineData(CopilotFusionProvider.MaxModelId, "hydrafusion-max", true)]
    public async Task ResolveAsync_PriorImageWithTextFollowup_RejectsTextOnlyModel(
        string modelId, string mode, bool toolImage)
    {
        JsonObject? routeBody = null;
        using var handler = new Handler(async request =>
        {
            routeBody = JsonNode.Parse(await request.Content.ShouldNotBeNull().ReadAsStringAsync())?.AsObject();
            return Ok(modelId == CopilotFusionProvider.StandardModelId ? Route() : Plan(mode));
        });
        using var http = new HttpClient(handler);
        Message earlier = toolImage
            ? new ToolResultMessage("call", "tool", [new ImageContent("AAAA", "image/png")], false, 1)
            : new UserMessage(new UserMessageContent([new TextContent("describe"), new ImageContent("AAAA", "image/png")]), 1);
        var context = new Context("system", [earlier, new UserMessage("follow up", 2)]);
        var selected = modelId switch
        {
            CopilotFusionProvider.StandardModelId => Standard,
            CopilotFusionProvider.HighModelId => High,
            _ => Max
        };

        await Should.ThrowAsync<ProviderPreparationException>(() =>
            CreateProvider(http).ResolveAsync(Request(context, selected), CancellationToken.None));

        routeBody.ShouldNotBeNull()["prompt"]?.GetValue<string>().ShouldBe("follow up");
        if (modelId == CopilotFusionProvider.StandardModelId)
            routeBody["has_image"]?.GetValue<bool>().ShouldBe(false);

        var vision = Concrete with { Input = ["text", "image"] };
        var resolution = await CreateProvider(http, vision).ResolveAsync(Request(context, selected), CancellationToken.None);
        resolution.Model.Input.ShouldContain("image");
    }

    [Theory]
    [InlineData("\"steps\":", "\"steps\":[],")]
    [InlineData("\"role\":", "\"role\":\"review\",")]
    [InlineData("\"token\":", "\"token\":\"ambiguous\",")]
    [InlineData("\"plan_version\":\"2\"", "\"plan_version\":\"3\",")]
    public async Task ResolveAsync_DuplicatePlanField_RejectsAmbiguousResponse(string field, string prefix)
    {
        var body = Plan("hydrafusion").Replace(field, prefix + field, StringComparison.Ordinal);
        using var handler = new Handler(_ => Task.FromResult(Ok(body)));
        using var http = new HttpClient(handler);
        var error = await Should.ThrowAsync<ProviderPreparationException>(() => CreateProvider(http).ResolveAsync(
            Request(new Context("system", [new UserMessage("hello", 1)]), High), CancellationToken.None));
        error.ToString().ShouldNotContain(SessionToken);
        handler.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("multi-step")]
    [InlineData("unknown-role")]
    [InlineData("no-steps")]
    [InlineData("version-mismatch")]
    [InlineData("version-null")]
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
            case "version-mismatch": plan["plan_version"] = "3"; break;
            case "version-null": plan["plan_version"] = null; break;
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

    [Theory]
    [InlineData(CopilotFusionProvider.HighModelId, "hydrafusion")]
    [InlineData(CopilotFusionProvider.MaxModelId, "hydrafusion-max")]
    public async Task ResolveAsync_Hydrafusion_RejectsTextOnlyModelForImage(string modelId, string mode)
    {
        using var handler = new Handler(_ => Task.FromResult(Ok(Plan(mode))));
        using var http = new HttpClient(handler);
        var imageContext = new Context("system", [
            new UserMessage(new UserMessageContent([new TextContent("describe"), new ImageContent("aW1hZ2U=", "image/png")]), 1)
        ]);
        var selected = modelId == CopilotFusionProvider.HighModelId ? High : Max;

        await Should.ThrowAsync<ProviderPreparationException>(() =>
            CreateProvider(http).ResolveAsync(Request(imageContext, selected), CancellationToken.None));

        var vision = Concrete with { Input = ["text", "image"] };
        var resolution = await CreateProvider(http, vision).ResolveAsync(Request(imageContext, selected), CancellationToken.None);
        resolution.Model.Input.ShouldContain("image");
    }

    [Theory]
    [InlineData("solo", "solo")]
    [InlineData("cascade", "cascade")]
    [InlineData("private-data\nforged-entry", "unknown")]
    public async Task ResolveAsync_UnsupportedPlan_LogsOnlyKnownPattern(string pattern, string expected)
    {
        var plan = JsonNode.Parse(Plan("hydrafusion")).ShouldBeOfType<JsonObject>();
        plan["fusion_pattern"] = pattern;
        plan["steps"].ShouldBeOfType<JsonArray>().Clear();
        using var handler = new Handler(_ => Task.FromResult(Ok(plan.ToJsonString())));
        using var http = new HttpClient(handler);
        var logger = new RecordingLogger<CopilotFusionProvider>();
        var provider = new CopilotFusionProvider(http, (_, _) => Concrete, logger, new ManualTime(Now));

        await Should.ThrowAsync<ProviderPreparationException>(() =>
            provider.ResolveAsync(Request(new Context("system", [new UserMessage("hello", 1)]), High), CancellationToken.None));

        var warning = logger.Messages.ShouldHaveSingleItem();
        warning.ShouldContain($"-step {expected} plan");
        warning.ShouldNotContain("private-data");
        warning.ShouldNotContain("forged-entry");
    }

    [Theory]
    [InlineData(CopilotFusionProvider.StandardModelId, false)]
    [InlineData(CopilotFusionProvider.HighModelId, false)]
    [InlineData(CopilotFusionProvider.HighModelId, true)]
    public async Task ResolveAsync_LoggingPipeline_DoesNotLogRoutingResponse(string modelId, bool failure)
    {
        var logger = new RecordingLogger<ProviderLoggingHandler>();
        using var logging = new ProviderLoggingHandler(logger, text => text, () => true)
        {
            InnerHandler = new Handler(_ => Task.FromResult(failure
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("PRIVATE-RESPONSE") }
                : Ok(modelId == CopilotFusionProvider.StandardModelId ? Route() : Plan("hydrafusion"))))
        };
        using var http = new HttpClient(logging);
        var selected = modelId == CopilotFusionProvider.StandardModelId ? Standard : High;
        var operation = () => CreateProvider(http).ResolveAsync(
            Request(new Context("system", [new UserMessage("hello", 1)]), selected), CancellationToken.None);

        if (failure)
            await Should.ThrowAsync<ProviderPreparationException>(operation);
        else
            _ = await operation();

        logger.Messages.Count.ShouldBeGreaterThanOrEqualTo(2);
        logger.Messages.ShouldContain(message => message.Contains("Routing response body suppressed"));
        logger.Messages.ShouldAllBe(message => !message.Contains(SessionToken) && !message.Contains("PRIVATE-RESPONSE"));
    }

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

    [Theory]
    [InlineData("github-copilot-messages", true, false)]
    [InlineData("github-copilot-responses", true, false)]
    [InlineData("github-copilot-completions", true, false)]
    [InlineData("github-copilot-messages", true, true)]
    [InlineData("github-copilot-responses", true, true)]
    [InlineData("github-copilot-completions", true, true)]
    [InlineData("github-copilot-messages", false, false)]
    [InlineData("github-copilot-responses", false, false)]
    [InlineData("github-copilot-completions", false, false)]
    public async Task ConcreteAdapters_ValidateLaterToolImageForFusion(string api, bool fusion, bool vision)
    {
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        IApiProvider provider = api switch
        {
            "github-copilot-messages" => new CopilotMessagesProvider(http),
            "github-copilot-responses" => new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance),
            _ => new CopilotCompletionsProvider(http, NullLogger<CopilotCompletionsProvider>.Instance)
        };
        IProviderExecutionLease lease = fusion
            ? new CopilotFusionLease(SessionToken, DateTimeOffset.UtcNow.AddHours(1), TimeProvider.System, "generation")
            : new PlainLease();
        var resolution = new ProviderModelResolution(AdapterModel with { Api = api, Input = vision ? ["text", "image"] : ["text"] }, lease);
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        using var run = ProviderInvocationRun.Create();
        var initial = new Context("synthetic prompt", [new UserMessage("hello", 1)], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity(resolution.Model.Provider, new object(), "g", BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        using var invocation = client.BindPreparedInvocation(resolution, run, initial, generation, execution, (_, _) => ValueTask.CompletedTask);
        SimpleStreamOptions Options(Context context) => new()
        {
            MaxTokens = 512, ContextWindow = 2048, ApiKey = "synthetic", AccountIdentity = account,
            PreparedInvocation = invocation, PreparedRequest = invocation.CreateRequest(context, generation)
        };

        _ = await provider.StreamSimple(resolution.Model, initial, Options(initial)).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
        handler.Sends.ShouldBe(1);
        var later = new Context("synthetic prompt", [
            new UserMessage("hello", 1),
            new AssistantMessage([new ToolCallContent("call", "tool", new Dictionary<string, object?>())],
                api, resolution.Model.Provider, resolution.Model.Id, Usage.Empty(), StopReason.ToolUse, null, null, 2),
            new ToolResultMessage("call", "tool", [new ImageContent("AAAA", "image/png")], false, 3)
        ], []);

        if (fusion && !vision)
        {
            var changed = resolution.Model with { Input = ["text", "image"] };
            Should.Throw<ProviderPreparationException>(() => provider.StreamSimple(changed, later, Options(later)));
            Should.Throw<ProviderPreparationException>(() => provider.StreamSimple(resolution.Model, later, Options(later)));
            handler.Sends.ShouldBe(1);
        }
        else
        {
            _ = await provider.StreamSimple(resolution.Model, later, Options(later)).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
            handler.Sends.ShouldBe(2);
            if (vision)
            {
                var payload = JsonNode.Parse(handler.Body.ShouldNotBeNull()).ShouldNotBeNull();
                if (api == "github-copilot-messages")
                {
                    var result = payload["messages"].ShouldNotBeNull().AsArray()
                        .SelectMany(message => message?["content"] is JsonArray blocks ? blocks : [])
                        .Single(block => (string?)block?["type"] == "tool_result");
                    var image = result.ShouldNotBeNull()["content"].ShouldNotBeNull().AsArray()
                        .Single(block => (string?)block?["type"] == "image").ShouldNotBeNull();
                    ((string?)image["source"]?["media_type"]).ShouldBe("image/png");
                    ((string?)image["source"]?["data"]).ShouldBe("AAAA");
                }
                else if (api == "github-copilot-responses")
                {
                    var result = payload["input"].ShouldNotBeNull().AsArray()
                        .Single(item => (string?)item?["type"] == "function_call_output").ShouldNotBeNull();
                    var image = result["output"].ShouldNotBeNull().AsArray()
                        .Single(block => (string?)block?["type"] == "input_image").ShouldNotBeNull();
                    ((string?)image["image_url"]).ShouldBe("data:image/png;base64,AAAA");
                }
                else
                {
                    var image = payload["messages"].ShouldNotBeNull().AsArray()
                        .SelectMany(message => message?["content"] is JsonArray blocks ? blocks : [])
                        .Single(block => (string?)block?["type"] == "image_url").ShouldNotBeNull();
                    ((string?)image["image_url"]?["url"]).ShouldBe("data:image/png;base64,AAAA");
                }
            }
        }
    }

    [Fact]
    public async Task Fusion_ForwardingFault_CancelsProducerAndPreservesFailure()
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifetime = new ProviderAttemptLifetime(default, default, () => new CancellationTokenSource());
        var failure = new ProviderPreparationException();
        var error = await Should.ThrowAsync<ProviderPreparationException>(() => lifetime.RunAsync<bool>(default, token =>
        {
            token.Register(() => stopped.TrySetResult());
            throw failure;
        }));
        error.ShouldBeSameAs(failure);
        stopped.Task.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fusion_InterruptedDelta_PreservesDeliveredTextAndUsage(bool expire)
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now);
        var resolution = new ProviderModelResolution(AdapterModel,
            new CopilotFusionLease(SessionToken, Now.AddMinutes(1), clock, "generation"));
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        using var run = ProviderInvocationRun.Create();
        var context = new Context("synthetic prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity(resolution.Model.Provider, new object(), "g", BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        using var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        using var caller = new CancellationTokenSource();
        var options = new CopilotResponsesOptions
        {
            PreparedInvocation = invocation, PreparedRequest = invocation.CreateRequest(context, generation),
            CancellationToken = caller.Token, AccountIdentity = account
        };
        var source = new LlmStream();
        var output = CopilotFusionSession.Stream(AdapterModel, options, _ => source);
        var partial = new AssistantMessage([new TextContent("visible"), new ToolCallContent("pending", "tool", [])],
            AdapterModel.Api, AdapterModel.Provider, AdapterModel.Id, Usage.Empty() with { Output = 7 },
            StopReason.Stop, null, "response-1", 123);
        source.Push(new TextDeltaEvent(0, "visible", partial));
        await using var events = output.GetAsyncEnumerator();
        (await events.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3))).ShouldBeTrue();
        events.Current.ShouldBeOfType<TextDeltaEvent>();
        var completed = new ToolCallContent("completed", "tool", []);
        source.Push(new ToolCallEndEvent(2, completed, partial with { Content = [.. partial.Content, completed] }));
        (await events.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3))).ShouldBeTrue();
        events.Current.ShouldBeOfType<ToolCallEndEvent>();
        if (expire) clock.Advance(TimeSpan.FromMinutes(1)); else caller.Cancel();
        var final = await output.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(3));
        final.StopReason.ShouldBe(expire ? StopReason.Error : StopReason.Aborted);
        final.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContent>().Text.ShouldBe("visible");
        final.Usage.Output.ShouldBe(7);
        final.ResponseId.ShouldBe("response-1");
    }

    [Fact]
    public void Fusion_LongDeadline_RemainsLiveUntilActualExpiry()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now);
        using var lease = new CopilotFusionLease(SessionToken, Now.AddDays(100), clock);
        using var deadline = lease.CreateDeadline();
        clock.Advance(TimeSpan.FromDays(99));
        deadline.IsCancellationRequested.ShouldBeFalse();
        clock.Advance(TimeSpan.FromDays(1));
        deadline.IsCancellationRequested.ShouldBeTrue();
    }

    [Theory]
    [InlineData("send", true)]
    [InlineData("receive", false)]
    [InlineData("github-copilot-messages", true)]
    [InlineData("github-copilot-completions", false)]
    [InlineData("github-copilot-responses", true)]
    public async Task Fusion_PendingStream_EndsAsPreparationFailure(string stage, bool expire)
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now);
        var socketStage = stage is "send" or "receive";
        var model = socketStage ? AdapterModel : AdapterModel with { Api = stage };
        var resolution = new ProviderModelResolution(model,
            new CopilotFusionLease(SessionToken, Now.AddMinutes(1), clock, "generation"));
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        using var run = ProviderInvocationRun.Create();
        var context = new Context("synthetic prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity(resolution.Model.Provider, new object(), "g", BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        using var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        var gate = new PendingRead();
        using var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(gate) { Headers = { ContentType = new("text/event-stream") } }
        }));
        using var http = new HttpClient(handler);
        var socket = new PendingSocket(gate, stage);
        IApiProvider provider = stage switch
        {
            "github-copilot-messages" => new CopilotMessagesProvider(http),
            "github-copilot-completions" => new CopilotCompletionsProvider(http, NullLogger<CopilotCompletionsProvider>.Instance),
            _ => new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance, socket)
        };
        var options = new CopilotResponsesOptions
        {
            MaxTokens = 512, ContextWindow = 2048, ApiKey = "synthetic", AccountIdentity = account,
            PreparedInvocation = invocation, PreparedRequest = invocation.CreateRequest(context, generation),
            TransportPreference = socketStage ? CopilotResponsesTransportPreference.WebSocket : CopilotResponsesTransportPreference.Sse
        };
        var pending = provider.Stream(model, context, options).GetResultAsync();
        await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (expire) clock.Advance(TimeSpan.FromMinutes(1)); else invocation.Dispose();
        try
        {
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(3));
            result.StopReason.ShouldBe(StopReason.Error);
            result.ErrorMessage.ShouldBe(new ProviderPreparationException().Message);
            handler.Count.ShouldBe(socketStage ? 0 : 1);
            await gate.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { gate.Release.TrySetResult(); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Fusion_MessagesOpenBlock_PreservesDeliveredDeltas(bool expire, bool mixed)
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now);
        var model = AdapterModel with { Api = "github-copilot-messages" };
        var resolution = new ProviderModelResolution(model,
            new CopilotFusionLease(SessionToken, Now.AddMinutes(1), clock, "generation"));
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        using var run = ProviderInvocationRun.Create();
        var context = new Context("synthetic prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity(resolution.Model.Provider, new object(), "g", BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        using var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        var gate = new PendingRead();
        using var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(gate) { Headers = { ContentType = new("text/event-stream") } }
        }));
        using var http = new HttpClient(handler);
        var frames = """
            event: message_start
            data: {"message":{"id":"msg-1","usage":{"input_tokens":7}}}

            event: content_block_start
            data: {"index":0,"content_block":{"type":"text","text":""}}

            event: content_block_delta
            data: {"index":0,"delta":{"type":"text_delta","text":"vis"}}

            event: content_block_delta
            data: {"index":0,"delta":{"type":"text_delta","text":"ible"}}

            """;
        if (mixed)
        {
            frames = frames.Replace("\"index\":0", "\"index\":1", StringComparison.Ordinal)
                .Replace("event: content_block_start", """
                    event: content_block_start
                    data: {"index":0,"content_block":{"type":"tool_use","id":"open","name":"tool","input":{}}}

                    event: content_block_start
                    """, StringComparison.Ordinal);
            frames += """

                event: content_block_start
                data: {"index":2,"content_block":{"type":"text","text":""}}

                event: content_block_delta
                data: {"index":2,"delta":{"type":"text_delta","text":" second"}}

                event: content_block_stop
                data: {"index":2}

                """;
        }
        gate.Write(System.Text.Encoding.UTF8.GetBytes(frames));
        gate.Position = 0;
        using var caller = new CancellationTokenSource();
        var options = new CopilotResponsesOptions
        {
            MaxTokens = 512, ContextWindow = 2048, ApiKey = "synthetic", AccountIdentity = account,
            PreparedInvocation = invocation, PreparedRequest = invocation.CreateRequest(context, generation),
            CancellationToken = caller.Token
        };
        var output = new CopilotMessagesProvider(http).Stream(model, context, options);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var delivered = string.Empty;
            await foreach (var evt in output.WithCancellation(timeout.Token))
            {
                if (evt is TextDeltaEvent delta) delivered += delta.Delta;
                if (mixed ? evt is TextEndEvent { ContentIndex: 2 } : delivered == "visible") break;
            }
            delivered.ShouldBe(mixed ? "visible second" : "visible");
            if (expire) clock.Advance(TimeSpan.FromMinutes(1)); else caller.Cancel();
            var final = await output.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(3));
            final.StopReason.ShouldBe(expire ? StopReason.Error : StopReason.Aborted);
            if (mixed)
                final.Content.Select(block => block.ShouldBeOfType<TextContent>().Text).ShouldBe(["visible", " second"]);
            else
                final.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContent>().Text.ShouldBe(delivered);
            final.Usage.Input.ShouldBe(7);
            final.ResponseId.ShouldBe("msg-1");
        }
        finally { gate.Release.TrySetResult(); }
    }

    private sealed class PendingRead : MemoryStream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task BlockAsync(CancellationToken token)
        {
            Started.TrySetResult();
            try { await Release.Task.WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                throw;
            }
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return base.Read(buffer.Span);
            await BlockAsync(cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class PendingSocket(PendingRead gate, string stage) : ICopilotResponsesWebSocketTransport
    {
        public CopilotResponsesCloseFrame? LastClose => null;
        public ValueTask ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask SendAsync(string payload, CancellationToken cancellationToken) =>
            stage == "send" ? new ValueTask(gate.BlockAsync(cancellationToken)) : ValueTask.CompletedTask;
        public async ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken)
        {
            await gate.BlockAsync(cancellationToken);
            return null;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("run")]
    [InlineData("invocation")]
    [InlineData("expiry")]
    [InlineData("live")]
    public async Task ResponsesWebSocket_ValidatesLeaseAfterHandshake(string ended)
    {
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var clock = new ManualTime(Now);
        var resolution = new ProviderModelResolution(AdapterModel,
            new CopilotFusionLease(SessionToken, Now.AddMinutes(1), clock, "generation"));
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        using var run = ProviderInvocationRun.Create();
        var context = new Context("synthetic prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity(resolution.Model.Provider, new object(), "g", BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        using var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        var socket = new HandshakeSocket(() =>
        {
            if (ended == "run") run.Dispose();
            else if (ended == "invocation") invocation.Dispose();
            else if (ended == "expiry") clock.Advance(TimeSpan.FromMinutes(1));
        });
        var options = new CopilotResponsesOptions
        {
            MaxTokens = 512, ContextWindow = 2048, ApiKey = "synthetic", AccountIdentity = account,
            PreparedInvocation = invocation, PreparedRequest = invocation.CreateRequest(context, generation),
            TransportPreference = CopilotResponsesTransportPreference.WebSocket
        };

        var result = await new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance, socket)
            .Stream(resolution.Model, context, options).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));

        result.StopReason.ShouldBe(ended == "live" ? StopReason.Stop : StopReason.Error);
        socket.Connects.ShouldBe(1);
        socket.Sends.ShouldBe(ended == "live" ? 1 : 0);
        handler.Sends.ShouldBe(0);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("binding")]
    [InlineData("expiry")]
    [InlineData("lease")]
    [InlineData("live")]
    public async Task Fusion_QueuedTransport_CancelsOnlyEndedLifetime(string end)
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now);
        using var lease = new CopilotFusionLease(SessionToken, Now.AddMinutes(1), time, "generation");
        var resolution = new ProviderModelResolution(AdapterModel, lease);
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        using var run = ProviderInvocationRun.Create();
        var context = new Context("synthetic prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity(resolution.Model.Provider, new object(), "g", BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        using var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        using var wire = new QueuedTransport();
        using var http = new HttpClient(new BotNexus.Agent.Providers.Core.Resilience.TransientHttpRetryHandler { InnerHandler = wire });
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/");
        CopilotFusionSession.Apply(request, new SimpleStreamOptions { PreparedInvocation = invocation });
        var pending = http.SendAsync(request);
        var token = await wire.Queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        token.IsCancellationRequested.ShouldBeFalse();
        switch (end)
        {
            case "run": run.Dispose(); break;
            case "binding": invocation.Dispose(); break;
            case "expiry": time.Advance(TimeSpan.FromMinutes(1)); break;
            case "lease": lease.Dispose(); break;
        }
        wire.Release.TrySetResult();
        if (end == "live")
        {
            using var response = await pending;
            wire.Sends.ShouldBe(1);
        }
        else
        {
            await Should.ThrowAsync<ProviderPreparationException>(() => pending);
            token.IsCancellationRequested.ShouldBeTrue();
            wire.Sends.ShouldBe(0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fusion_ThrowingCancellationCallback_DoesNotStrandOtherQueuedBindings(bool expire)
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now);
        using var lease = new CopilotFusionLease(SessionToken, Now.AddMinutes(1), time, "generation");
        var resolution = new ProviderModelResolution(AdapterModel, lease);
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        using var run = ProviderInvocationRun.Create();
        var context = new Context("synthetic prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity(resolution.Model.Provider, new object(), "g", BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        using var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        using var wire = new QueuedTransport();
        using var http = new HttpClient(new BotNexus.Agent.Providers.Core.Resilience.TransientHttpRetryHandler { InnerHandler = wire });
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/");
        CopilotFusionSession.Apply(request, new SimpleStreamOptions { PreparedInvocation = invocation });
        using var secondLease = new CopilotFusionLease(SessionToken, Now.AddMinutes(1), time, "generation");
        var secondResolution = new ProviderModelResolution(AdapterModel, secondLease);
        using var second = client.BindPreparedInvocation(secondResolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        using var otherWire = new QueuedTransport();
        using var otherHttp = new HttpClient(new BotNexus.Agent.Providers.Core.Resilience.TransientHttpRetryHandler { InnerHandler = otherWire });
        using var otherRequest = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid/");
        CopilotFusionSession.Apply(otherRequest, new SimpleStreamOptions { PreparedInvocation = second });
        var firstSend = http.SendAsync(request);
        var otherSend = otherHttp.SendAsync(otherRequest);
        var firstToken = await wire.Queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var otherToken = await otherWire.Queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var registration = firstToken.Register(() => throw new InvalidOperationException("synthetic callback"));
        using var leaseRegistration = lease.Ended.Register(() => throw new InvalidOperationException("synthetic lease callback"));

        if (expire)
            time.Advance(TimeSpan.FromMinutes(1));
        else
            run.Dispose();

        firstToken.IsCancellationRequested.ShouldBeTrue();
        otherToken.IsCancellationRequested.ShouldBeTrue();
        run.Dispose();
        lease.Ended.IsCancellationRequested.ShouldBeTrue();
        secondLease.Ended.IsCancellationRequested.ShouldBeTrue();
        await Should.ThrowAsync<ProviderPreparationException>(() => firstSend.WaitAsync(TimeSpan.FromSeconds(5)));
        await Should.ThrowAsync<ProviderPreparationException>(() => otherSend.WaitAsync(TimeSpan.FromSeconds(5)));
        wire.Sends.ShouldBe(0);
        otherWire.Sends.ShouldBe(0);
    }

    private sealed class QueuedTransport : HttpMessageHandler
    {
        public TaskCompletionSource<CancellationToken> Queued { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Sends { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Queued.SetResult(cancellationToken);
            await Release.Task.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Sends++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResponsesSse_EndedBindingDuringPayloadCallback_DoesNotSend(bool disposeRun)
    {
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var resolution = new ProviderModelResolution(AdapterModel,
            new CopilotFusionLease(SessionToken, DateTimeOffset.UtcNow.AddHours(1), TimeProvider.System, "generation"));
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        using var run = ProviderInvocationRun.Create();
        var context = new Context("synthetic prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity(resolution.Model.Provider, new object(), "g", BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = "synthetic" };
        using var invocation = client.BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        var callbackInvoked = false;
        var options = new SimpleStreamOptions
        {
            MaxTokens = 512, ContextWindow = 2048, ApiKey = "synthetic", AccountIdentity = account,
            PreparedInvocation = invocation, PreparedRequest = invocation.CreateRequest(context, generation),
            OnPayload = (payload, _) =>
            {
                callbackInvoked = true;
                if (disposeRun) run.Dispose(); else invocation.Dispose();
                return Task.FromResult<object?>(payload);
            }
        };

        _ = await new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance)
            .StreamSimple(resolution.Model, context, options).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));

        callbackInvoked.ShouldBeTrue();
        handler.Sends.ShouldBe(0);
    }

    [Fact]
    public async Task ConcreteAdapter_ProviderLoggingRedactsFusionSessionHeader()
    {
        var logger = new RecordingLogger<ProviderLoggingHandler>();
        using var recording = new RecordingHandler();
        using var logging = new ProviderLoggingHandler(logger, text => text, () => true) { InnerHandler = recording };
        using var http = new HttpClient(logging);
        var lease = new CopilotFusionLease(SessionToken, DateTimeOffset.UtcNow.AddHours(1), TimeProvider.System, "generation");

        _ = await SendThroughAdapterAsync(http, new ProviderModelResolution(AdapterModel, lease));

        recording.SessionToken.ShouldBe(SessionToken);
        var requestLog = logger.Messages.Single(message => message.Contains("Provider HTTP request"));
        requestLog.ShouldContain("[REDACTED]");
        requestLog.ShouldNotContain(SessionToken);
    }

    private static readonly LlmModel AdapterModel = Concrete with { Reasoning = false, ContextWindow = 4096, MaxTokens = 1024 };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcreteAdapter_RetryRequiresLiveFusionLease(bool endLease)
    {
        using var lease = new CopilotFusionLease(SessionToken, DateTimeOffset.UtcNow.AddHours(1), TimeProvider.System, "generation");
        using var wire = new Handler(request =>
        {
            request.Headers.GetValues(CopilotFusionSession.HeaderName).Single().ShouldBe(SessionToken);
            if (endLease) lease.Dispose();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });
        using var retry = new BotNexus.Agent.Providers.Core.Resilience.TransientHttpRetryHandler(
            maxRetries: 1, baseDelay: TimeSpan.FromMilliseconds(1)) { InnerHandler = wire };
        using var http = new HttpClient(retry);
        var result = await SendThroughAdapterAsync(http, new ProviderModelResolution(AdapterModel, lease));
        result.StopReason.ShouldBe(StopReason.Error);
        wire.Count.ShouldBe(endLease ? 1 : 2);
    }

    private static async Task<AssistantMessage> SendThroughAdapterAsync(HttpClient http, ProviderModelResolution resolution,
        Dictionary<string, string>? headers = null, Func<object, LlmModel, Task<object?>>? onPayload = null)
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
            PreparedInvocation = invocation, PreparedRequest = invocation.CreateRequest(context, generation),
            Headers = headers, OnPayload = onPayload
        };

        return await provider.StreamSimple(model, context, options).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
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

    [Theory]
    [InlineData("Copilot-Session-Token")]
    [InlineData("x-copilot-fusion-call-role")]
    public async Task ResponsesSse_RemovesHeadersInjectedByPayloadCallback(string header)
    {
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var headers = new Dictionary<string, string>();
        var callbackInvoked = false;
        var options = new StreamOptions
        {
            ApiKey = "synthetic",
            Headers = headers,
            OnPayload = (payload, _) =>
            {
                callbackInvoked = true;
                headers[header] = "forged";
                return Task.FromResult<object?>(payload);
            }
        };

        _ = await new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance)
            .Stream(AdapterModel, new Context("system", []), options).GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));

        callbackInvoked.ShouldBeTrue();
        handler.Sends.ShouldBe(1);
        handler.SessionToken.ShouldBeNull();
        handler.CallRole.ShouldBeNull();
    }

    [Theory]
    [InlineData("Copilot-Session-Token")]
    [InlineData("x-copilot-fusion-call-role")]
    public async Task ResponsesSse_RemovesHeadersInjectedByPayloadCallbackWithLease(string header)
    {
        using var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var headers = new Dictionary<string, string>();
        var callbackInvoked = false;
        var lease = new CopilotFusionLease(SessionToken, DateTimeOffset.UtcNow.AddHours(1), TimeProvider.System, "generation");

        _ = await SendThroughAdapterAsync(http, new ProviderModelResolution(AdapterModel, lease), headers,
            (payload, _) =>
            {
                callbackInvoked = true;
                headers[header] = "forged";
                return Task.FromResult<object?>(payload);
            });

        callbackInvoked.ShouldBeTrue();
        handler.Sends.ShouldBe(1);
        handler.SessionToken.ShouldBe(SessionToken);
        handler.CallRole.ShouldBe("generation");
    }

    [Theory]
    [InlineData("Copilot-Session-Token")]
    [InlineData("x-copilot-fusion-call-role")]
    public void FusionSessionApply_RemovesReservedHeadersAddedByPayloadCallback(string header)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.individual.githubcopilot.com/responses");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [header] = "forged"
        };
        var options = new StreamOptions { Headers = headers };

        CopilotFusionSession.Apply(request, options);

        headers.ShouldNotContainKey(header);
        request.Headers.Contains(header).ShouldBeFalse();
    }

    private static CopilotFusionProvider CreateProvider(HttpClient http, LlmModel? concrete = null)
    {
        var target = concrete ?? Concrete;
        return new(http, (provider, id) => provider == target.Provider && id == target.Id ? target
            : provider == Standard.Provider && id == Standard.Id ? Standard : null,
            NullLogger<CopilotFusionProvider>.Instance, new ManualTime(Now));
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
        public string? Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            SessionToken = request.Headers.TryGetValues("Copilot-Session-Token", out var values) ? values.Single() : null;
            CallRole = request.Headers.TryGetValues("X-Copilot-Fusion-Call-Role", out var roles) ? roles.Single() : null;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("data: [DONE]\n\n", System.Text.Encoding.UTF8, "text/event-stream") };
        }
    }

    private sealed class HandshakeSocket(Action onConnect) : ICopilotResponsesWebSocketTransport
    {
        public int Connects { get; private set; }
        public int Sends { get; private set; }
        public CopilotResponsesCloseFrame? LastClose => null;
        public ValueTask ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            Connects++;
            onConnect();
            return ValueTask.CompletedTask;
        }
        public ValueTask SendAsync(string payload, CancellationToken cancellationToken)
        {
            Sends++;
            return ValueTask.CompletedTask;
        }
        public ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>("{\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"status\":\"completed\"}}");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
