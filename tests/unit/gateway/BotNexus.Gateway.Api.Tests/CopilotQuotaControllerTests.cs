using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Copilot.AccountUsage;
using BotNexus.Agent.Providers.Core.AccountUsage;
using BotNexus.Agent.Providers.Core.Authentication;
using BotNexus.Gateway.Api.Services;
using System.Net;
using System.Text;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Gateway.Api.Controllers;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace BotNexus.Gateway.Api.Tests;

public sealed partial class CopilotQuotaControllerTests
{
    [Fact]
    public async Task GetQuota_ReturnsMonthlyPremiumInteractionsQuotaWithAvailabilityAndNoCredential()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                { "quota_reset_date": "2099-01-01", "quota_snapshots": {
                  "premium_interactions": { "quota_id": "premium_interactions", "percent_remaining": 75.5,
                    "quota_remaining": 755, "entitlement": 1000, "overage_count": 0,
                    "overage_permitted": false, "unlimited": false },
                  "chat": { "quota_id": "chat", "unlimited": true }
                } }
                """, Encoding.UTF8, "application/json")
        });
        var source = CopilotAccountUsageTesting.Create(
            CreateAuth("ghu_oauth_not_returned"), new CopilotDiscoveryClient(new HttpClient(handler)),
            NullLogger<CopilotAccountUsageSource>.Instance);
        var controller = AuthorizedController(source);

        var result = await controller.RefreshQuota(CancellationToken.None);

        var quota = result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<ProviderAccountQuotaState>().Snapshots.Where(x => x.QuotaId == "premium_interactions").ShouldHaveSingleItem();
        quota.Entitlement.ShouldBe(1000m);
        quota.Remaining.ShouldBe(755m);
        quota.PercentRemaining.ShouldBe(75.5m);
        quota.IsUnlimited.ShouldBe(false);
        quota.QuotaId.ShouldBe("premium_interactions");
        quota.ResetDate.ShouldBe("2099-01-01");
        System.Text.Json.JsonSerializer.Serialize(quota).ShouldNotContain("ghu_oauth_not_returned", Case.Sensitive);
        handler.Requests.ShouldHaveSingleItem();
        (handler.Requests[0].RequestUri ?? throw new InvalidOperationException()).ToString().ShouldBe("https://api.github.com/copilot_internal/user");
        handler.Requests[0].AuthorizationScheme.ShouldBe("Bearer");
        handler.Requests[0].AuthorizationParameter.ShouldBe("ghu_oauth_not_returned");
    }

    [Fact]
    public async Task GetQuota_EmptySnapshots_ReturnsNoDataWithoutInventingQuota()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{ \"quota_snapshots\": {} }", Encoding.UTF8, "application/json")
        });
        var service = CopilotAccountUsageTesting.Create(CreateAuth("oauth"), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);

        var result = await AuthorizedController(service).RefreshQuota(CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<ProviderAccountQuotaState>().Snapshots.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetQuota_MalformedFieldStaysUnknownRatherThanInventingZero()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                { "quota_snapshots": { "premium_interactions": {
                  "quota_id": "premium_interactions", "percent_remaining": "invalid",
                  "quota_remaining": 5, "entitlement": 10, "unlimited": false
                } } }
                """, Encoding.UTF8, "application/json")
        });
        var service = CopilotAccountUsageTesting.Create(CreateAuth("oauth"), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);

        var result = (await AuthorizedController(service).RefreshQuota(CancellationToken.None)).ShouldBeOfType<OkObjectResult>();

        result.Value.ShouldBeOfType<ProviderAccountQuotaState>().Snapshots.ShouldHaveSingleItem().PercentRemaining.ShouldBeNull();
        System.Text.Json.JsonSerializer.Serialize(result.Value).ShouldNotContain("invalid", Case.Sensitive);
    }

    [Fact]
    public async Task GetQuota_UnlimitedSnapshotIsExplicit()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                { "quota_snapshots": { "premium_interactions": {
                  "quota_id": "premium_interactions", "percent_remaining": 100,
                  "quota_remaining": 999999, "entitlement": 100, "unlimited": true
                } } }
                """, Encoding.UTF8, "application/json")
        });
        var service = CopilotAccountUsageTesting.Create(CreateAuth("oauth"), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);

        var result = await AuthorizedController(service).RefreshQuota(CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<ProviderAccountQuotaState>().Snapshots.Where(x => x.QuotaId == "premium_interactions").ShouldHaveSingleItem().IsUnlimited.ShouldBe(true);
    }

    [Fact]
    public async Task GetQuota_CachedValueExpiresAndRefreshesAfterFiveMinutes()
    {
        var now = DateTimeOffset.UtcNow;
        var timeProvider = new TimerClock();
        timeProvider.SetNow(now);
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                { "quota_snapshots": { "premium_interactions": {
                  "quota_id": "premium_interactions", "percent_remaining": 50,
                  "quota_remaining": 5, "entitlement": 10, "unlimited": false
                } } }
                """, Encoding.UTF8, "application/json")
        });
        var service = CopilotAccountUsageTesting.Create(CreateAuth("oauth"), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance, timeProvider);

        await service.RefreshAsync();
        await service.RefreshAsync();
        handler.Requests.ShouldHaveSingleItem();

        now = now.AddMinutes(6);
        timeProvider.SetNow(now);
        await service.RefreshAsync();

        handler.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task GetQuota_UpstreamFailureIsThrottledAndDoesNotExposeExceptionOrToken()
    {
        var handler = new RecordingHandler(_ => throw new HttpRequestException("private diagnostic ghu_secret"));
        var service = CopilotAccountUsageTesting.Create(CreateAuth("ghu_secret"), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);
        var controller = AuthorizedController(service);

        var first = (await controller.RefreshQuota(CancellationToken.None)).ShouldBeOfType<OkObjectResult>();
        var second = (await controller.RefreshQuota(CancellationToken.None)).ShouldBeOfType<OkObjectResult>();

        first.Value.ShouldBeOfType<ProviderAccountQuotaState>().AttemptState.ShouldBe("error");
        second.Value.ShouldBeOfType<ProviderAccountQuotaState>().AttemptState.ShouldBe("error");
        System.Text.Json.JsonSerializer.Serialize(first.Value).ShouldNotContain("ghu_secret", Case.Sensitive);
        System.Text.Json.JsonSerializer.Serialize(first.Value).ShouldNotContain("private diagnostic", Case.Sensitive);
        handler.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task GetQuota_CancellationPropagatesAndDoesNotReturnCredential()
    {
        var handler = new RecordingHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var service = CopilotAccountUsageTesting.Create(CreateAuth("oauth"), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);
        using var cancellation = new CancellationTokenSource();
        var pending = service.RefreshAsync(cancellationToken: cancellation.Token);
        await handler.RequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        cancellation.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task GetQuota_AgentScopedIdentityIsDeniedBeforeAnyUpstreamRequest()
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("Must not fetch quota"));
        var service = CopilotAccountUsageTesting.Create(CreateAuth("oauth"), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);
        var controller = AuthorizedController(service, isAdmin: false);

        (await controller.RefreshQuota(CancellationToken.None)).ShouldBeOfType<StatusCodeResult>().StatusCode.ShouldBe(403);
        handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetQuota_ChangingCredentialInvalidatesCachedAccountQuota()
    {
        var fileSystem = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var authPath = Path.Combine(PlatformConfigLoader.GetDefaultConfigDirectory(fileSystem), "auth.json");
        fileSystem.Directory.CreateDirectory(Path.GetDirectoryName(authPath) ?? throw new InvalidOperationException());
        void SetCredential(string token) => fileSystem.File.WriteAllText(authPath, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["github-copilot"] = new { type = "oauth", refresh = token, access = "session" }
        }));
        SetCredential("oauth-first");
        var options = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<PlatformConfig>>();
        options.CurrentValue.Returns(new PlatformConfig());
        var auth = new GatewayAuthManager(options, NullLogger<GatewayAuthManager>.Instance, fileSystem, [new CopilotProviderAuthContributor()]);
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"quota_snapshots\":{\"premium_interactions\":{\"quota_id\":\"premium_interactions\",\"entitlement\":10,\"quota_remaining\":5,\"percent_remaining\":50}}}", Encoding.UTF8, "application/json")
        });
        var service = CopilotAccountUsageTesting.Create(auth, new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);

        await service.RefreshAsync();
        SetCredential("oauth-second-longer");
        (await service.ReadAsync()).Snapshots.ShouldBeEmpty();
        handler.Requests.ShouldHaveSingleItem();
        await service.RefreshAsync();

        handler.Requests.Count.ShouldBe(2);
        handler.Requests[1].AuthorizationParameter.ShouldBe("oauth-second-longer");
    }

    [Fact]
    public async Task Read_IsLocalAndFractionsMissingFieldsAndAllDimensionsSurvive()
    {
        const string credential = "credential-unique-4626";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"login":"profile-unique-4626","organization_login_list":["org-unique-4626"],
                 "quota_reset_date":"2099-01-01","quota_snapshots":{
                 "premium_interactions":{"quota_id":"premium_interactions","entitlement":1000.5,"quota_remaining":800.25,"percent_remaining":79.975,"overage_count":0.25,"overage_permitted":false},
                 "chat":{"quota_id":"chat","unlimited":true,"entitlement":-1,"quota_remaining":-1},
                 "completions":{"quota_id":"completions"},"raw-unique-4626":{"entitlement":123}}}
                """, Encoding.UTF8, "application/json")
        });
        var service = CopilotAccountUsageTesting.Create(CreateAuth(credential), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);
        var empty = await service.ReadAsync();
        empty.Snapshots.ShouldBeEmpty();
        handler.Requests.ShouldBeEmpty();
        await service.RefreshAsync();
        var state = await service.ReadAsync();
        state.Snapshots.Count.ShouldBe(3);
        var premium = state.Snapshots.Where(x => x.QuotaId == "premium_interactions").ShouldHaveSingleItem();
        premium.Entitlement.ShouldBe(1000.5m);
        premium.Remaining.ShouldBe(800.25m);
        premium.PercentRemaining.ShouldBe(79.975m);
        premium.OverageCount.ShouldBe(0.25m);
        premium.Unit.ShouldBe("provider quota units");
        state.Snapshots.Where(x => x.QuotaId == "chat").ShouldHaveSingleItem().Remaining.ShouldBeNull();
        state.Snapshots.Where(x => x.QuotaId == "completions").ShouldHaveSingleItem().Entitlement.ShouldBeNull();
        var json = System.Text.Json.JsonSerializer.Serialize(state);
        foreach (var sentinel in new[] { credential, "profile-unique-4626", "org-unique-4626", "raw-unique-4626" })
            json.ShouldNotContain(sentinel, Case.Sensitive);
        handler.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Refresh_FailurePreservesStaleSuccessAndForcedRefreshCannotBypassThrottle()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new TimerClock();
        clock.SetNow(now);
        var fail = false;
        var handler = new RecordingHandler(_ => fail ? throw new HttpRequestException("secret-unique-4626") : new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"quota_snapshots\":{\"chat\":{\"quota_remaining\":5.25}}}")
        });
        var service = CopilotAccountUsageTesting.Create(CreateAuth("oauth"), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance, clock);
        var first = await service.RefreshAsync();
        await service.RefreshAsync(force: true);
        handler.Requests.ShouldHaveSingleItem();
        now = now.AddMinutes(6);
        clock.SetNow(now);
        (await service.ReadAsync()).IsStale.ShouldBeTrue();
        handler.Requests.ShouldHaveSingleItem();
        fail = true;
        var failed = await service.RefreshAsync();
        failed.IsStale.ShouldBeTrue();
        failed.LastSuccessAtUtc.ShouldBe(first.LastSuccessAtUtc);
        failed.Snapshots.ShouldHaveSingleItem().Remaining.ShouldBe(5.25m);
        await service.RefreshAsync(force: true);
        handler.Requests.Count.ShouldBe(2);
        now = now.AddSeconds(59);
        clock.SetNow(now);
        await service.RefreshAsync(force: true);
        handler.Requests.Count.ShouldBe(2);
        now = now.AddSeconds(1);
        clock.SetNow(now);
        await service.RefreshAsync(force: true);
        handler.Requests.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Refresh_ConcurrentRequestsDoNotQueueAndReadDoesNotWait()
    {
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecordingHandler((_, ct) => release.Task.WaitAsync(ct));
        var service = CopilotAccountUsageTesting.Create(CreateAuth("oauth"), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);
        var pending = service.RefreshAsync();
        await handler.RequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => service.RefreshAsync(force: true)));
        concurrent.ShouldAllBe(x => x.AttemptState == "loading");
        (await service.ReadAsync()).AttemptState.ShouldBe("loading");
        handler.Requests.ShouldHaveSingleItem();
        release.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"quota_snapshots\":{}}") });
        await pending;
        handler.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Refresh_TimeoutIsBoundedEvenWhenTransportIgnoresCancellation()
    {
        var clock = new TimerClock();
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecordingHandler((_, _) => release.Task);
        var service = CopilotAccountUsageTesting.Create(CreateAuth("oauth"), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance, clock);
        var pending = service.RefreshAsync();
        await handler.RequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        clock.Advance(TimeSpan.FromSeconds(11));
        var state = await pending.WaitAsync(TimeSpan.FromSeconds(30));
        state.AttemptState.ShouldBe("error");
        await service.RefreshAsync(force: true);
        handler.Requests.ShouldHaveSingleItem();
        release.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothRoutes_DenyMissingOrNonAdminIdentity(bool absent)
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("Must not fetch"));
        var service = CopilotAccountUsageTesting.Create(CreateAuth("oauth"), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);
        var controller = AuthorizedController(service, false);
        if (absent) controller.HttpContext.Items.Clear();
        controller.GetQuota(CancellationToken.None).ShouldBeOfType<StatusCodeResult>().StatusCode.ShouldBe(403);
        (await controller.RefreshQuota(CancellationToken.None)).ShouldBeOfType<StatusCodeResult>().StatusCode.ShouldBe(403);
        handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Instances_IsolatedAndUnknownCannotFetchDefault()
    {
        var fs = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var path = Path.Combine(PlatformConfigLoader.GetDefaultConfigDirectory(fs), "auth.json");
        fs.Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException());
        fs.File.WriteAllText(path, """{"github-copilot":{"refresh":"first-secret"},"second-auth":{"refresh":"second-secret"}}""");
        var options = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<PlatformConfig>>();
        options.CurrentValue.Returns(new PlatformConfig { Providers = new()
        {
            ["github-copilot"] = new(), ["second"] = new() { Type = "github-copilot", ApiKey = "auth:second-auth" },
            ["corp"] = new() { Type = "github-copilot", ApiKey = "auth:second-auth", BaseUrl = "https://enterprise.invalid" },
            ["wrong"] = new() { Type = "openai", ApiKey = "auth:second-auth" }
        } });
        var auth = new GatewayAuthManager(options, NullLogger<GatewayAuthManager>.Instance, fs, [new CopilotProviderAuthContributor()]);
        var handler = new RecordingHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.Headers.Authorization?.Parameter == "first-secret" ?
                "{\"quota_snapshots\":{\"chat\":{\"quota_remaining\":1.25}}}" :
                "{\"quota_snapshots\":{\"chat\":{\"quota_remaining\":2.75}}}")
        });
        var service = CopilotAccountUsageTesting.Create(auth, new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);
        await service.RefreshAsync();
        await service.RefreshAsync("second");
        (await auth.GetAccountOAuthTokenAsync("copilot")).ShouldBe("first-secret");
        (await auth.GetAccountOAuthTokenAsync("github-copilot")).ShouldBe("first-secret");
        (await auth.GetAccountOAuthTokenAsync("second")).ShouldBe("second-secret");
        (await auth.GetAccountOAuthTokenAsync("wrong")).ShouldBeNull();
        (await auth.GetAccountOAuthTokenAsync("corp")).ShouldBeNull();
        (await auth.GetAccountOAuthTokenAsync("unknown")).ShouldBeNull();
        (await service.ReadAsync()).Snapshots.ShouldHaveSingleItem().Remaining.ShouldBe(1.25m);
        (await service.ReadAsync("second")).Snapshots.ShouldHaveSingleItem().Remaining.ShouldBe(2.75m);
        (await service.RefreshAsync("unknown")).Snapshots.ShouldBeEmpty();
        (await service.ReadAsync("unknown")).Instance.ShouldBeNull();
        handler.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task RotationDuringFlight_OldResponseCannotPopulateNewCredentialScope()
    {
        var fs = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var path = Path.Combine(PlatformConfigLoader.GetDefaultConfigDirectory(fs), "auth.json");
        fs.Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException());
        fs.File.WriteAllText(path, """{"github-copilot":{"refresh":"old-secret"}}""");
        var options = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<PlatformConfig>>();
        options.CurrentValue.Returns(new PlatformConfig());
        var auth = new GatewayAuthManager(options, NullLogger<GatewayAuthManager>.Instance, fs, [new CopilotProviderAuthContributor()]);
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecordingHandler((_, ct) => release.Task.WaitAsync(ct));
        var service = CopilotAccountUsageTesting.Create(auth, new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);
        var pending = service.RefreshAsync();
        await handler.RequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        fs.File.WriteAllText(path, """{"github-copilot":{"refresh":"new-secret-longer"}}""");
        (await service.ReadAsync()).Snapshots.ShouldBeEmpty();
        await service.RefreshAsync();
        handler.Requests.ShouldHaveSingleItem();
        release.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"quota_snapshots\":{\"chat\":{\"quota_remaining\":99}}}") });
        (await pending).Snapshots.ShouldBeEmpty();
        (await service.ReadAsync()).Snapshots.ShouldBeEmpty();
    }

    [Fact]
    public async Task PayloadAndCacheCardinality_AreBoundedAndErrorsAndLogsDoNotDiscloseSentinels()
    {
        var fs = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var path = Path.Combine(PlatformConfigLoader.GetDefaultConfigDirectory(fs), "auth.json");
        fs.Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException());
        fs.File.WriteAllText(path, """{"shared":{"refresh":"credential-unique-limit-4626"}}""");
        var config = new PlatformConfig { Providers = Enumerable.Range(0, 70).ToDictionary(i => "account" + i,
            _ => new ProviderConfig { Type = "github-copilot", ApiKey = "auth:shared" }) };
        var options = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<PlatformConfig>>();
        options.CurrentValue.Returns(config);
        var auth = new GatewayAuthManager(options, NullLogger<GatewayAuthManager>.Instance, fs, [new CopilotProviderAuthContributor()]);
        var logger = new CaptureLogger();
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("raw-profile-unique-limit-4626" + new string('x', 256 * 1024))
        });
        var service = CopilotAccountUsageTesting.Create(auth, new CopilotDiscoveryClient(new HttpClient(handler)), logger);
        for (var i = 0; i < 70; i++)
        {
            var state = await service.RefreshAsync("account" + i);
            state.Snapshots.ShouldBeEmpty();
            state.AttemptState.ShouldBe(i < 64 ? "error" : "unavailable");
            var serialized = System.Text.Json.JsonSerializer.Serialize(state);
            serialized.ShouldNotContain("credential-unique-limit-4626", Case.Sensitive);
            serialized.ShouldNotContain("raw-profile-unique-limit-4626", Case.Sensitive);
        }
        handler.Requests.Count.ShouldBe(64);
        logger.Messages.Count.ShouldBe(64);
        foreach (var message in logger.Messages)
        {
            message.ShouldNotContain("credential-unique-limit-4626", Case.Sensitive);
            message.ShouldNotContain("raw-profile-unique-limit-4626", Case.Sensitive);
        }
    }

    private sealed class CaptureLogger : Microsoft.Extensions.Logging.ILogger<CopilotAccountUsageSource>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            exception.ShouldBeNull();
            Messages.Add(formatter(state, exception));
        }
    }

    private static ProviderQuotaController AuthorizedController(IProviderAccountUsageSource service, bool isAdmin = true)
        => CopilotAccountUsageTesting.QuotaController(service, isAdmin);


    [Fact]
    public async Task Refresh_AccountAttributedByAnotherProvider_IsNeverSentToTheQuotaEndpoint()
    {
        var (auth, options, handler) = OtherProviderAccount();
        var service = CopilotAccountUsageTesting.Create(auth, new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance, config: options);

        auth.ResolveAccountCredential("other").ShouldNotBeNull().Provider.ShouldBe("other");
        var state = await service.RefreshAsync("other", force: true);

        handler.Requests.ShouldBeEmpty();
        state.Snapshots.ShouldBeEmpty();
    }

    [Fact]
    public async Task UsageDetails_AccountAttributedByAnotherProvider_NeverReadsTheCopilotCaches()
    {
        var (auth, options, handler) = OtherProviderAccount();
        var account = auth.ResolveAccountCredential("other").ShouldNotBeNull();
        var headers = new BotNexus.Agent.Providers.Copilot.Headers.CopilotHeaderQuotaStore();
        headers.Observe(new(new(account.Instance, account.Generation), BotNexus.Agent.Providers.Copilot.Headers.CopilotQuotaDimension.Chat, 1,
            DateTimeOffset.UtcNow, new(10m, 50m, 5m, 0m, false, DateTimeOffset.Parse("2099-01-01T00:00:00Z"), false)));
        var service = CopilotAccountUsageTesting.Details(
            CopilotAccountUsageTesting.Create(auth, new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance, headers: headers, config: options),
            Substitute.For<BotNexus.Cron.ICronStore>());

        var details = await service.ReadAsync("other");

        details.Instance.ShouldBeNull();
        details.Headers.ShouldBeEmpty();
        details.Account.State.ShouldBe("unavailable");
        handler.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("signed-out")]
    [InlineData("owned-elsewhere")]
    [InlineData("claimed-by-another-contributor")]
    public async Task UnavailableAlias_ClearsTheSharedCacheOnlyWhileItIsStillAnAlias(string cause)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                { "quota_snapshots": { "premium_interactions": {
                  "quota_id": "premium_interactions", "percent_remaining": 50,
                  "quota_remaining": 5, "entitlement": 10, "unlimited": false
                } } }
                """, Encoding.UTF8, "application/json")
        });
        var stored = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["github-copilot"] = new { type = "oauth", refresh = "oauth", access = "session", expires = 4102444800000L, endpoint = "https://api.githubcopilot.com" }
        });
        var fileSystem = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var authPath = Path.Combine(PlatformConfigLoader.GetDefaultConfigDirectory(fileSystem), "auth.json");
        fileSystem.Directory.CreateDirectory(Path.GetDirectoryName(authPath) ?? throw new InvalidOperationException("Auth path has no directory."));
        fileSystem.File.WriteAllText(authPath, stored);
        var config = new PlatformConfig();
        var options = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<PlatformConfig>>();
        options.CurrentValue.Returns(_ => config);
        IProviderAuthContributor[] contributors = cause == "claimed-by-another-contributor"
            ? [new CopilotProviderAuthContributor(), new OtherAccountContributor(), new CopilotKeyClaimContributor()]
            : [new CopilotProviderAuthContributor(), new OtherAccountContributor()];
        var auth = new GatewayAuthManager(options, NullLogger<GatewayAuthManager>.Instance, fileSystem, contributors);
        var service = CopilotAccountUsageTesting.Create(auth, new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance, config: options);
        (await service.RefreshAsync("github-copilot")).Snapshots.ShouldNotBeEmpty();

        // The alias has no attributable account because another provider now owns it, because two
        // providers claim it so authentication refuses it, or, while it is still an alias, because
        // the account it shares is gone.
        if (cause == "owned-elsewhere")
            config = new PlatformConfig { Providers = new() { ["copilot"] = new ProviderConfig { Type = "other" } } };
        else if (cause == "signed-out")
            fileSystem.File.WriteAllText(authPath, "{}");
        auth.InvalidateCache();
        (await service.ReadAsync("copilot")).Snapshots.ShouldBeEmpty();

        config = new PlatformConfig();
        fileSystem.File.WriteAllText(authPath, stored);
        auth.InvalidateCache();
        var canonical = await service.ReadAsync("github-copilot");

        if (cause == "signed-out")
            canonical.Snapshots.ShouldBeEmpty();
        else
            canonical.Snapshots.ShouldNotBeEmpty();
    }

    private static (GatewayAuthManager Auth, Microsoft.Extensions.Options.IOptionsMonitor<PlatformConfig> Options, RecordingHandler Handler) OtherProviderAccount()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{ \"quota_snapshots\": {} }", Encoding.UTF8, "application/json")
        });
        var fileSystem = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var authPath = Path.Combine(PlatformConfigLoader.GetDefaultConfigDirectory(fileSystem), "auth.json");
        fileSystem.Directory.CreateDirectory(Path.GetDirectoryName(authPath) ?? throw new InvalidOperationException("Auth path has no directory."));
        fileSystem.File.WriteAllText(authPath, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["other"] = new { type = "oauth", refresh = "other-oauth", access = "session", expires = 4102444800000L, endpoint = "https://api.other.test" }
        }));
        var options = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<PlatformConfig>>();
        options.CurrentValue.Returns(new PlatformConfig { Providers = new() { ["other"] = new ProviderConfig { Type = "other" } } });
        var auth = new GatewayAuthManager(options, NullLogger<GatewayAuthManager>.Instance, fileSystem,
            [new CopilotProviderAuthContributor(), new OtherAccountContributor()]);
        return (auth, options, handler);
    }

    // A provider that attributes accounts on its own default authority (no issuer host), which the
    // quota service must still refuse because the account is not Copilot's.
    private sealed class OtherAccountContributor : IProviderAuthContributor
    {
        public IReadOnlyCollection<string> ExecutionMetadataKeys => [];

        public IReadOnlyList<string> GetEquivalentInstanceKeys(string instanceKey) => [];

        public IProviderAuthPolicy? GetPolicy(ProviderAuthInstance instance)
            => instance.ProviderType == "other" ? new OtherAccountPolicy(new DefaultProviderAuthPolicy(instance)) : null;
    }

    // A second package claiming Copilot's legacy key, which authentication treats as a wiring fault.
    private sealed class CopilotKeyClaimContributor : IProviderAuthContributor
    {
        public IReadOnlyCollection<string> ExecutionMetadataKeys => [];

        public IReadOnlyList<string> GetEquivalentInstanceKeys(string instanceKey) => [];

        public IProviderAuthPolicy? GetPolicy(ProviderAuthInstance instance)
            => instance.Key == "copilot" ? new DefaultProviderAuthPolicy(instance) : null;
    }

    private sealed class OtherAccountPolicy(IProviderAuthPolicy inner) : IProviderAuthPolicy
    {
        public bool AllowsAmbientCredentials => inner.AllowsAmbientCredentials;
        public bool NeedsRefresh(StoredProviderCredential credential, DateTimeOffset now) => inner.NeedsRefresh(credential, now);
        public ProviderExecutionRoute? DescribeExecution(StoredProviderCredential credential) => inner.DescribeExecution(credential);
        public ProviderCredentialRejection? Bind(StoredProviderCredential? credential) => inner.Bind(credential);
        public string? ResolveApiEndpoint(StoredProviderCredential? credential) => inner.ResolveApiEndpoint(credential);
        public Task<StoredProviderCredential> RefreshAsync(StoredProviderCredential credential, CancellationToken cancellationToken)
            => inner.RefreshAsync(credential, cancellationToken);
        public ProviderAccountScope? BindAccount(ProviderAccountEvidence evidence)
            => new("other", "other", IssuerHost: null, AccountToken: evidence.Credential.Refresh);
        public ProviderExecutionBinding BindExecution(ProviderExecutionEvidence evidence) => inner.BindExecution(evidence);
        public IReadOnlyList<string> ValidateConfiguration(string configurationPath) => inner.ValidateConfiguration(configurationPath);
    }

    private static GatewayAuthManager CreateAuth(string oauthToken)
    {
        var fileSystem = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var authPath = Path.Combine(PlatformConfigLoader.GetDefaultConfigDirectory(fileSystem), "auth.json");
        var authDirectory = Path.GetDirectoryName(authPath) ?? throw new InvalidOperationException("Auth path has no directory.");
        fileSystem.Directory.CreateDirectory(authDirectory);
        fileSystem.File.WriteAllText(authPath, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["github-copilot"] = new { type = "oauth", refresh = oauthToken, access = "session", expires = 4102444800000L, endpoint = "https://api.githubcopilot.com" }
        }));
        var options = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<PlatformConfig>>();
        options.CurrentValue.Returns(new PlatformConfig());
        return new GatewayAuthManager(options, NullLogger<GatewayAuthManager>.Instance, fileSystem, [new CopilotProviderAuthContributor()]);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _response;
        public List<RequestRecord> Requests { get; } = [];
        public TaskCompletionSource RequestEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
            : this((request, _) => Task.FromResult(response(request))) { }

        public RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) => _response = response;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new RequestRecord(request.RequestUri, request.Headers.Authorization?.Scheme, request.Headers.Authorization?.Parameter));
            RequestEntered.TrySetResult();
            return await _response(request, cancellationToken);
        }
    }

    private sealed class TimerClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        private readonly List<ClockTimer> _timers = [];
        public override DateTimeOffset GetUtcNow() => _now;
        public void SetNow(DateTimeOffset now) => _now = now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ClockTimer(callback, state, _now + dueTime);
            _timers.Add(timer);
            return timer;
        }
        public void Advance(TimeSpan duration)
        {
            _now += duration;
            foreach (var timer in _timers.ToArray())
                if (!timer.Disposed && timer.Due <= _now) timer.Fire();
        }
        private sealed class ClockTimer(TimerCallback callback, object? state, DateTimeOffset due) : ITimer
        {
            public DateTimeOffset Due { get; } = due;
            public bool Disposed { get; private set; }
            public void Fire() { Disposed = true; callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() => Disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed record RequestRecord(Uri? RequestUri, string? AuthorizationScheme, string? AuthorizationParameter);
}
