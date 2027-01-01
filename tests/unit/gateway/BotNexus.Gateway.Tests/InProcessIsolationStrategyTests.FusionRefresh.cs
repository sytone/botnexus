using System.IO.Abstractions.TestingHelpers;
using System.Net;
using System.Text;
using System.Text.Json;
using BotNexus.Agent.Core.Configuration;
using BotNexus.Agent.Core.ExtensionPoints.Messages;
using BotNexus.Agent.Core.ExtensionPoints.RunCompletion;
using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Copilot.Completions;
using BotNexus.Agent.Providers.Copilot.Fusion;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Authentication;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Providers;
using BotNexus.Gateway.Abstractions.Sessions;
using Moq;
using BotNexus.Gateway.Api.Logging;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Isolation;
using BotNexus.Gateway.Security;
using BotNexus.Gateway.Tests.TestInfrastructure;
using BotNexus.Gateway.Tools;
using BotNexus.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;
using Serilog.Formatting.Json;
using CoreUser = BotNexus.Agent.Core.Types.UserMessage;

namespace BotNexus.Gateway.Tests;

public sealed partial class InProcessIsolationStrategyTests
{
    private const string Instance = "github-copilot";
    private const string Endpoint = "https://api.individual.githubcopilot.com";
    private const string FusionSession = "fusion-refresh-session";
    private const string Original = "synthetic-first-access";
    private const string Fresh = "synthetic-refreshed-access";
    private const string External = "synthetic-competing-access";
    private const string Account = "synthetic-refresh-account";
    private const string RoutingToken = "synthetic-fusion-lease";
    private static readonly LlmModel FusionConcrete = new("gpt-5", "Concrete", "github-copilot-completions",
        Instance, Endpoint, false, ["text"], new ModelCost(0, 0, 0, 0), 64000, 4096);

    [Theory]
    [InlineData("unchanged", 0, RunCompletionStatus.Completed)]
    [InlineData("already-refreshed", 1, RunCompletionStatus.Completed)]
    [InlineData("window", 1, RunCompletionStatus.Completed)]
    [InlineData("account", 1, RunCompletionStatus.Failed)]
    [InlineData("endpoint", 1, RunCompletionStatus.Failed)]
    [InlineData("external", 0, RunCompletionStatus.Failed)]
    [InlineData("equal-token", 0, RunCompletionStatus.Failed)]
    [InlineData("ambiguous", 0, RunCompletionStatus.Failed)]
    [InlineData("owner", 0, RunCompletionStatus.Failed)]
    [InlineData("mode", 0, RunCompletionStatus.Failed)]
    [InlineData("model-policy", 0, RunCompletionStatus.Failed)]
    [InlineData("refresh-failure", 1, RunCompletionStatus.Failed)]
    [InlineData("lost-save", 1, RunCompletionStatus.Failed)]
    [InlineData("owner-during-refresh", 1, RunCompletionStatus.Failed)]
    [InlineData("cancel", 1, RunCompletionStatus.Cancelled)]
    [InlineData("expired-lease", 0, RunCompletionStatus.Failed)]
    public async Task PromptAsync_FusionToolSuccessor_UsesOnlyAuthorizedLiveCredential(
        string scenario, int exchanges, RunCompletionStatus expected)
    {
        using var logs = new FusionLogs();
        using var cancellation = new CancellationTokenSource();
        var credentials = new SignIn(logs, scenario, cancellation);
        var initial = (await credentials.Resolve()).AccountIdentity.ShouldNotBeNull();
        using var wire = new FusionWire();
        using var http = new HttpClient(wire);
        var models = new ModelRegistry();
        var selection = CopilotFusionProvider.CreateStandardModel(Instance, Endpoint, [FusionConcrete]);
        models.Register(Instance, selection);
        models.Register(Instance, FusionConcrete);
        var providers = new ApiProviderRegistry();
        var leaseClock = new ManualTimeProvider(credentials.Clock.GetUtcNow());
        providers.Register(new CopilotFusionProvider(http, models.GetModel, logs.Create<CopilotFusionProvider>(), leaseClock));
        providers.Register(new CopilotCompletionsProvider(http, logs.Create<CopilotCompletionsProvider>()));
        var audit = new Mock<ISessionStore>();
        audit.Setup(store => store.AppendEntriesAsync(It.IsAny<SessionId>(), It.IsAny<IReadOnlyList<SessionEntry>>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new SessionAppendMutationResult(SessionMutationOutcome.Applied, 1));
        using var services = new ServiceCollection().AddSingleton(audit.Object)
            .AddSingleton<IOptionsMonitor<PlatformConfig>>(credentials).BuildServiceProvider();
        var strategy = new InProcessIsolationStrategy(new LlmClient(providers, models), credentials.Manager,
            new HostModelContextBuilder(), new StaticAgentToolFactory(), new TestWorkspaceManager(),
            new DefaultToolRegistry([]), [new TestToolContributor()], new StubMemoryStoreFactory(),
            new StubAgentMemoryFactory(), NoProviderServices.Instance, services, logs.Create<InProcessIsolationStrategy>());
        var descriptor = CreateDescriptor(selection.Id) with
        {
            ApiProvider = Instance, AllowedModelIds = [selection.Id, FusionConcrete.Id]
        };
        await using var handle = await strategy.CreateAsync(descriptor, new AgentExecutionContext { SessionId = SessionId.From(FusionSession) });
        var agent = GetAgent(handle);
        var events = new List<AgentEvent>();
        ProviderExecutionOptions? betweenTurns = null;
        using var subscription = agent.Subscribe(async (evt, _) =>
        {
            events.Add(evt);
            if (evt is not ToolExecutionEndEvent { IsError: false }) return;
            switch (scenario)
            {
                case "unchanged": break;
                case "external": credentials.Replace(External); break;
                case "equal-token": credentials.Replace(Original); break;
                case "ambiguous": credentials.Replace(Original, ambiguous: true); break;
                case "owner": credentials.Provider.Type = "other-provider"; break;
                case "mode": credentials.Provider.Authentication = new ProviderAuthenticationConfig { Type = "unsupported" }; break;
                case "model-policy": credentials.Provider.Models = [selection.Id]; break;
                case "expired-lease": leaseClock.Advance(TimeSpan.FromHours(2)); break;
                default:
                    credentials.EnterRefreshWindow();
                    if (scenario == "already-refreshed") betweenTurns = await credentials.Resolve();
                    break;
            }
        });

        var result = await agent.PromptAsync("Use the contributed tool once.", cancellation.Token);

        var tool = events.OfType<ToolExecutionEndEvent>().ShouldHaveSingleItem();
        tool.ToolName.ShouldBe("contributed_tool");
        tool.IsError.ShouldBeFalse();
        var end = events.OfType<AgentEndEvent>().ShouldHaveSingleItem();
        var run = events.OfType<AgentStartEvent>().ShouldHaveSingleItem().AgentRunId ?? throw new InvalidOperationException();
        tool.AgentRunId.ShouldBe(run);
        end.AgentRunId.ShouldBe(run);
        credentials.Exchanges.Count.ShouldBe(exchanges);
        credentials.Exchanges.ShouldAllBe(x => x.AccessToken == Original && x.RefreshToken == Account
            && x.ExpiresAt == SignIn.Expiry.ToUnixTimeSeconds());
        wire.Requests.Select(r => r.Url).ShouldBe(expected == RunCompletionStatus.Completed
            ? new[] { Endpoint + "/auto", Endpoint + "/chat/completions", Endpoint + "/chat/completions" }
            : new[] { Endpoint + "/auto", Endpoint + "/chat/completions" });
        wire.Requests[0].Key.ShouldBe(Original);
        wire.Requests[1].Key.ShouldBe(Original);
        wire.Requests.Skip(1).ShouldAllBe(r => r.Lease == RoutingToken && r.Model == FusionConcrete.Id);
        end.Completion.Status.ShouldBe(expected);
        logs.AssertClean();
        if (expected == RunCompletionStatus.Completed)
        {
            agent.State.ErrorMessage.ShouldBeNull();
            result.OfType<AssistantAgentMessage>().Last().Content.ShouldContain("finished");
            wire.Requests[2].HasToolResult.ShouldBeTrue();
            wire.Requests[2].Key.ShouldBe(exchanges == 1 ? Fresh : Original);
            if (exchanges == 1)
            {
                credentials.AssertRefreshed(initial);
                var current = (await credentials.Resolve()).AccountIdentity.ShouldNotBeNull();
                current.Generation.ShouldBe(initial.Generation);
                credentials.Manager.IsExecutionIdentityCurrent(Instance, current).ShouldBeTrue();
                credentials.Exchanges.ShouldHaveSingleItem();
                if (scenario == "already-refreshed") betweenTurns.ShouldNotBeNull().ApiKey.ShouldBe(Fresh);
            }
        }
        else
        {
            agent.State.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
            if (scenario == "lost-save") credentials.Stored.Access.ShouldBe(External);
            if (scenario is "owner-during-refresh" or "refresh-failure" or "cancel") credentials.Stored.Access.ShouldBe(Original);
            if (scenario == "account") credentials.Stored.Refresh.ShouldBe("synthetic-other-account");
            if (scenario == "endpoint") credentials.Stored.Endpoint.ShouldBe("https://api.business.githubcopilot.com");
            if (scenario == "model-policy")
            {
                result.OfType<AssistantAgentMessage>().Last().FinishReason.ShouldBe(StopReason.Error);
                logs.AssertDiagnostic(nameof(ProviderPreparationException), "ValidateConcrete", run.Value);
            }
            if (scenario == "cancel") logs.AssertNoFailure();
        }
    }

    private sealed class FusionWire : HttpMessageHandler
    {
        public List<(string? Url, string? Key, string? Lease, string? Model, bool HasToolResult)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content.ShouldNotBeNull().ReadAsStringAsync(cancellationToken));
            var root = body.RootElement;
            var hasResult = root.TryGetProperty("messages", out var messages) && messages.EnumerateArray().Any(message =>
                message.GetProperty("role").GetString() == "tool" && message.GetProperty("tool_call_id").GetString() == "call_one");
            Requests.Add((request.RequestUri?.AbsoluteUri, request.Headers.Authorization?.Parameter,
                request.Headers.TryGetValues("Copilot-Session-Token", out var values) ? values.Single() : null,
                root.TryGetProperty("model", out var model) ? model.GetString() : null, hasResult));
            if (request.RequestUri?.AbsolutePath == "/auto")
            {
                var route = JsonSerializer.Serialize(new { session_token = RoutingToken,
                    expires_at = SignIn.Expiry.AddMinutes(30).ToUnixTimeSeconds(), selected_model = new { id = FusionConcrete.Id } });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(route, Encoding.UTF8, "application/json") };
            }
            var chunk = Requests.Count == 2
                ? """{"choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"call_one","type":"function","function":{"name":"contributed_tool","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}"""
                : """{"choices":[{"index":0,"delta":{"role":"assistant","content":"finished"},"finish_reason":"stop"}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {chunk}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class SignIn : IOptionsMonitor<PlatformConfig>
    {
        public static readonly DateTimeOffset Expiry = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);
        public ManualTimeProvider Clock { get; } = new(Expiry.AddMinutes(-5));
        private readonly MockFileSystem _files = new();
        private readonly string _path = Path.Combine(Path.GetTempPath(), "fusion-auth.json");
        public PlatformConfig CurrentValue { get; } = new()
        {
            Providers = new Dictionary<string, ProviderConfig> { [Instance] = new() { Type = Instance } }
        };
        public ProviderConfig Provider => CurrentValue.Providers.ShouldNotBeNull()[Instance];
        public PlatformConfig Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PlatformConfig, string?> listener) => null;
        public GatewayAuthManager Manager { get; }
        public List<OAuthCredentials> Exchanges { get; } = [];
        public AuthFileEntry Stored => AuthFileFormat.Parse(_files.File.ReadAllText(_path))[Instance];

        public SignIn(FusionLogs logs, string scenario, CancellationTokenSource cancellation,
            IProviderHealthObserver? observer = null)
        {
            var refresher = new CopilotCredentialRefresher((current, ct) =>
            {
                Exchanges.Add(current);
                switch (scenario)
                {
                    case "refresh-failure": throw new IOException("synthetic-private-refresh",
                        new HttpRequestException("synthetic-private-inner", null, HttpStatusCode.BadGateway));
                    case "lost-save": Write(External); break;
                    case "owner-during-refresh": Provider.Type = "other-provider"; break;
                    case "cancel": cancellation.Cancel(); ct.ThrowIfCancellationRequested(); break;
                }
                return Task.FromResult(current with
                {
                    AccessToken = Fresh, ExpiresAt = Expiry.AddHours(1).ToUnixTimeSeconds(),
                    RefreshToken = scenario == "account" ? "synthetic-other-account" : current.RefreshToken,
                    ApiEndpoint = scenario == "endpoint" ? "https://api.business.githubcopilot.com" : Endpoint
                });
            });
            _files.Directory.CreateDirectory(Path.GetTempPath());
            Write(Original);
            Manager = new GatewayAuthManager(this, logs.Create<GatewayAuthManager>(), _files,
                [new ClockedContributor(new CopilotProviderAuthContributor(refresher), Clock)],
                observer ?? NullProviderHealthObserver.Instance, new AuthFilePaths(_path, _path + ".legacy"));
        }

        public Task<ProviderExecutionOptions> Resolve() => Manager.CreateExecutionOptionsAsync(Instance);

        public void EnterRefreshWindow() => Clock.SetUtcNow(Expiry.AddSeconds(-30));

        public void Replace(string access, bool ambiguous = false)
        {
            Write(access, ambiguous);
            Manager.InvalidateCache();
        }

        private void Write(string access, bool ambiguous = false)
        {
            var entry = new AuthFileEntry
            {
                Access = access, Refresh = Account, Endpoint = Endpoint,
                Expires = (access == External ? Expiry.AddHours(1) : Expiry).ToUnixTimeMilliseconds()
            };
            var entries = new Dictionary<string, AuthFileEntry> { [Instance] = entry };
            if (ambiguous) entries["copilot"] = entry;
            _files.File.WriteAllText(_path, AuthFileFormat.Serialize(entries));
        }

        public void AssertRefreshed(ProviderAccountIdentity previous)
        {
            var entry = Stored;
            entry.Access.ShouldBe(Fresh);
            entry.Refresh.ShouldBe(Account);
            entry.Expires.ShouldBe(Expiry.AddHours(1).ToUnixTimeMilliseconds());
            entry.Endpoint.ShouldBe(Endpoint);
            Manager.IsExecutionIdentityCurrent(Instance, previous).ShouldBeFalse();
        }
    }

    // Only substitute the instant passed to Copilot's real policy, never the stored snapshot.
    private sealed class ClockedContributor(CopilotProviderAuthContributor contributor, TimeProvider clock) : IProviderAuthContributor
    {
        public IReadOnlyCollection<string> ExecutionMetadataKeys => contributor.ExecutionMetadataKeys;
        public IReadOnlyList<string> GetEquivalentInstanceKeys(string instanceKey) => contributor.GetEquivalentInstanceKeys(instanceKey);
        public IProviderAuthPolicy? GetPolicy(ProviderAuthInstance instance) =>
            contributor.GetPolicy(instance) is { } policy ? new ClockedPolicy(policy, clock) : null;
    }

    private sealed class ClockedPolicy(IProviderAuthPolicy policy, TimeProvider clock) : IProviderAuthPolicy
    {
        public bool NeedsRefresh(StoredProviderCredential credential, DateTimeOffset now) => policy.NeedsRefresh(credential, clock.GetUtcNow());
        public bool AllowsAmbientCredentials => policy.AllowsAmbientCredentials;
        public ProviderCredentialRejection? Bind(StoredProviderCredential? credential) => policy.Bind(credential);
        public string? ResolveApiEndpoint(StoredProviderCredential? credential) => policy.ResolveApiEndpoint(credential);
        public Task<StoredProviderCredential> RefreshAsync(StoredProviderCredential credential, CancellationToken cancellationToken) =>
            policy.RefreshAsync(credential, cancellationToken);
        public ProviderAccountScope? BindAccount(ProviderAccountEvidence evidence) => policy.BindAccount(evidence);
        public ProviderExecutionBinding BindExecution(ProviderExecutionEvidence evidence) => policy.BindExecution(evidence);
        public ProviderExecutionRoute? DescribeExecution(StoredProviderCredential credential) => policy.DescribeExecution(credential);
        public IReadOnlyList<string> ValidateConfiguration(string configurationPath) => policy.ValidateConfiguration(configurationPath);
    }

    /// <summary>Refresh diagnostics retain classification and HTTP status without exposing exchange details.</summary>
    [Fact]
    public async Task ResolveCredentialAsync_RefreshFails_KeepsPrivateDetailsOutOfLogsAndHealth()
    {
        using var logs = new FusionLogs();
        using var cancellation = new CancellationTokenSource();
        var observer = new Mock<IProviderHealthObserver>();
        var signIn = new SignIn(logs, "refresh-failure", cancellation, observer.Object);
        signIn.EnterRefreshWindow();

        var outcome = await signIn.Manager.ResolveCredentialAsync(Instance);

        outcome.Status.ShouldBe(ProviderCredentialStatus.RefreshFailed);
        outcome.FailureClass.ShouldBe(nameof(IOException));
        outcome.StatusCode.ShouldBe(502);
        outcome.ErrorMessage.ShouldBeNull();
        observer.Verify(o => o.RecordAsync(Instance, outcome, It.IsAny<CancellationToken>()), Times.Once);
        logs.AssertRefreshWarning();
        logs.AssertClean();
    }

    /// <summary>Cancellation can win after the resolver creates a lease but before the host receives it.</summary>
    [Fact]
    public async Task ResolveModelAsync_CancelledOnResolverReturn_ReleasesUnboundLeaseOnce()
    {
        using var cancellation = new CancellationTokenSource();
        var lease = new CountingRefreshLease();
        var provider = new Mock<IApiProvider>();
        provider.SetupGet(p => p.Api).Returns("test-dynamic");
        provider.As<IProviderModelResolver>()
            .Setup(r => r.ResolveAsync(It.IsAny<ProviderModelResolutionRequest>(), cancellation.Token))
            .Returns(() =>
            {
                var resolution = new ProviderModelResolution(FusionConcrete, lease);
                cancellation.Cancel();
                return Task.FromResult(resolution);
            });
        var providers = new ApiProviderRegistry();
        providers.Register(provider.Object);
        var client = new LlmClient(providers, new ModelRegistry());
        var context = new BotNexus.Agent.Providers.Core.Models.Context("prompt", [], []);

        await Should.ThrowAsync<OperationCanceledException>(() => client.ResolveModelAsync(
            FusionConcrete with { Api = "test-dynamic" }, context, new GenerationOptions(), null, cancellation.Token));
        lease.Disposals.ShouldBe(1);
    }

    [Fact]
    public async Task BindSuccessor_TrustedRefresh_RebindsOnlyCredentialAndReleasesAnchorExactlyOnce()
    {
        using var logs = new FusionLogs();
        using var cancellation = new CancellationTokenSource();
        var signIn = new SignIn(logs, "window", cancellation);
        var original = await signIn.Resolve();
        var first = original.AccountIdentity.ShouldNotBeNull();
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        var lease = new CountingRefreshLease();
        var resolution = new ProviderModelResolution(FusionConcrete, lease);
        using var run = ProviderInvocationRun.Create();
        var context = new BotNexus.Agent.Providers.Core.Models.Context("bound prompt", [], []);
        var generation = new GenerationOptions { MaxTokens = 256, Temperature = 0.25f };
        ValueTask Validate(ProviderExecutionOptions? options, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!signIn.Manager.IsExecutionIdentityCurrent(Instance, options?.AccountIdentity)) throw new ProviderPreparationException();
            return ValueTask.CompletedTask;
        }
        using var prior = client.BindPreparedInvocation(resolution, run, context, generation, original, Validate);
        resolution.Dispose(); // The host preparation scope ends before inference and successor binding.
        lease.Disposals.ShouldBe(0);
        var stale = prior.CreateRequest(context, generation);
        await prior.ValidateAsync(resolution.Model, context, generation, original, stale, cancellation.Token);
        signIn.EnterRefreshWindow();
        var refreshed = await signIn.Resolve();
        var next = refreshed.AccountIdentity.ShouldNotBeNull();
        signIn.AssertRefreshed(first);
        next.Generation.ShouldBe(first.Generation);
        ReferenceEquals(next.Supplier, first.Supplier).ShouldBeFalse();
        signIn.Manager.IsExecutionIdentityCurrent(Instance, next).ShouldBeTrue();
        await Should.ThrowAsync<ProviderPreparationException>(() => prior.ValidateAsync(
            resolution.Model, context, generation, original, stale, cancellation.Token).AsTask());
        using var other = ProviderInvocationRun.Create();
        Should.Throw<ProviderPreparationException>(() => prior.BindSuccessor(other, context, generation, refreshed, Validate));
        foreach (var altered in new[]
        {
            refreshed with { ApiKey = External },
            refreshed with { Headers = new() { ["X-Changed"] = "yes" } },
            refreshed with { Metadata = new() { ["changed"] = true } },
            refreshed with { StreamSetupTimeoutMs = refreshed.StreamSetupTimeoutMs + 1 },
            refreshed with { AccountIdentity = new(Instance, new object(), next.Generation, Endpoint, next.AuthenticationMode) },
            refreshed with { AccountIdentity = new("copilot", next.Supplier, next.Generation, Endpoint, next.AuthenticationMode) },
            refreshed with { AccountIdentity = new(Instance, next.Supplier, "different", Endpoint, next.AuthenticationMode) },
            refreshed with { AccountIdentity = new(Instance, next.Supplier, next.Generation, Endpoint, "other-mode") }
        })
            Should.Throw<ProviderPreparationException>(() => prior.BindSuccessor(run, context, generation, altered, Validate));

        using var successor = prior.BindSuccessor(run, context, generation, refreshed, Validate);
        prior.Dispose();
        successor.BelongsTo(run).ShouldBeTrue();
        successor.TryGetLease<IProviderExecutionLease>(out var active).ShouldBeTrue();
        active.ShouldBeSameAs(lease);
        lease.Disposals.ShouldBe(0);
        var request = successor.CreateRequest(context, generation);
        Should.Throw<ProviderPreparationException>(() => successor.CreateRequest(context, generation with { Temperature = 0.5f }));
        Should.Throw<ProviderPreparationException>(() => successor.CreateRequest(context with { SystemContext = "changed" }, generation));
        await Should.ThrowAsync<ProviderPreparationException>(() => successor.ValidateAsync(
            resolution.Model, context, generation, refreshed, stale, cancellation.Token).AsTask());
        await Should.ThrowAsync<ProviderPreparationException>(() => successor.ValidateAsync(
            resolution.Model, context, generation, refreshed with { ApiKey = Original }, request, cancellation.Token).AsTask());
        await successor.ValidateAsync(resolution.Model, context, generation, refreshed, request, cancellation.Token);
        lease.Keys.ShouldBe(new[] { Original, Fresh });
        run.Dispose();
        run.Dispose();
        lease.Disposals.ShouldBe(1);
        await Should.ThrowAsync<ProviderPreparationException>(() => successor.ValidateAsync(
            resolution.Model, context, generation, refreshed, request, cancellation.Token).AsTask());
    }

    private sealed class CountingRefreshLease : IProviderExecutionLease
    {
        public int Disposals { get; private set; }
        public List<string?> Keys { get; } = [];
        public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken)
        {
            Keys.Add(execution?.ApiKey);
            return ValueTask.CompletedTask;
        }
        public void Dispose() => Disposals++;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RunAsync_PreparationThrows_ReportsSafeOriginOnceExceptOnCancellation(bool standalone, bool cancel)
    {
        using var logs = new FusionLogs();
        using var cancellation = new CancellationTokenSource();
        var logger = logs.Create<InProcessIsolationStrategy>();
        void Observe(string text) => logger.LogWarning("Agent diagnostic: {Diagnostic}", text);
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        var generation = new GenerationOptions { SessionId = FusionSession, MaxTokens = 256 };
        var events = new List<AgentEvent>();
        Task Emit(AgentEvent evt)
        {
            events.Add(evt);
            return Task.CompletedTask;
        }
        Task<ProviderExecutionOptions?> Resolve(string provider, CancellationToken token)
        {
            if (cancel) cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return ThrowFromCredentialBoundary();
        }
        if (standalone)
        {
            var config = new AgentLoopConfig(FusionConcrete, client, DefaultProviderMessageTransformer.Create(), null,
                Resolve, null, null, ToolExecutionMode.Sequential, null, null, generation, DiagnosticObserver: Observe);
            Task Execute() => AgentLoopRunner.RunAsync([new CoreUser("request")], new AgentContext(null, [], []), config, Emit, cancellation.Token);
            if (cancel) await Should.ThrowAsync<OperationCanceledException>(Execute);
            else await Should.ThrowAsync<InvalidOperationException>(Execute);
        }
        else
        {
            var agent = new BotNexus.Agent.Core.Agent(new AgentOptions(null, FusionConcrete, client, null, null,
                Resolve, null, null, ToolExecutionMode.Sequential, null, null, generation, QueueMode.All, QueueMode.All,
                SessionId: FusionSession, DiagnosticObserver: Observe));
            using var subscription = agent.Subscribe((evt, _) => Emit(evt));
            var result = await agent.PromptAsync("request", cancellation.Token);
            result.OfType<AssistantAgentMessage>().ShouldHaveSingleItem().FinishReason.ShouldBe(cancel ? StopReason.Aborted : StopReason.Error);
        }
        var id = events.OfType<AgentStartEvent>().ShouldHaveSingleItem().AgentRunId ?? throw new InvalidOperationException();
        var end = events.OfType<AgentEndEvent>().ShouldHaveSingleItem();
        end.AgentRunId.ShouldBe(id);
        end.Completion.Status.ShouldBe(cancel ? RunCompletionStatus.Cancelled : RunCompletionStatus.Failed);
        logs.AssertClean();
        if (cancel) logs.AssertNoFailure();
        else logs.AssertDiagnostic(nameof(InvalidOperationException), nameof(ThrowFromCredentialBoundary), id.Value);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static Task<ProviderExecutionOptions?> ThrowFromCredentialBoundary()
    {
        var error = new InvalidOperationException("synthetic-private-message", new IOException("synthetic-private-inner"))
        {
            Source = "synthetic-private-source", HelpLink = "synthetic-private-link"
        };
        error.Data["token"] = "synthetic-private-data";
        throw error;
    }

    private sealed class FusionLogs : IDisposable
    {
        private readonly SerilogLoggerFactory _factory;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries = new();

        public FusionLogs()
        {
            var logger = new Serilog.LoggerConfiguration().MinimumLevel.Verbose()
                .WriteTo.Sink(new SecretRedactingSink(new Capture(Emit), new SecretRedactor())).CreateLogger();
            _factory = new SerilogLoggerFactory(logger, dispose: true);
        }

        public ILogger<T> Create<T>() => _factory.CreateLogger<T>();

        public void Emit(LogEvent logEvent)
        {
            using var writer = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            new JsonFormatter(renderMessage: true).Format(logEvent, writer);
            _entries.Enqueue(writer.ToString());
        }

        public void AssertRefreshWarning()
        {
            var warning = _entries.Where(e => e.Contains("Failed refreshing auth credentials", StringComparison.Ordinal))
                .ShouldHaveSingleItem();
            warning.ShouldContain(nameof(IOException));
            warning.ShouldNotContain("\"Exception\":");
        }

        public void AssertClean()
        {
            var output = string.Join("\n", _entries);
            foreach (var marker in new[] { Original, Fresh, Account, External, RoutingToken, "synthetic-other-account", "synthetic-private-" })
                output.ShouldNotContain(marker);
        }

        public void AssertDiagnostic(string type, string origin, string run)
        {
            var entry = _entries.Where(e => e.Contains(type, StringComparison.Ordinal)).ShouldHaveSingleItem();
            entry.ShouldContain(origin);
            entry.ShouldContain(FusionSession);
            entry.ShouldContain(run);
        }

        public void AssertNoFailure()
        {
            var output = string.Join("\n", _entries);
            output.ShouldNotContain(nameof(OperationCanceledException));
            output.ShouldNotContain(nameof(TaskCanceledException));
            output.ShouldNotContain(nameof(ProviderPreparationException));
            output.ShouldNotContain(nameof(InvalidOperationException));
        }

        public void Dispose() => _factory.Dispose();

        private sealed class Capture(Action<LogEvent> emit) : ILogEventSink
        {
            public void Emit(LogEvent logEvent) => emit(logEvent);
        }
    }
}
