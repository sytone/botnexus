using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Copilot.AccountUsage;
using BotNexus.Agent.Providers.Core.AccountUsage;
using BotNexus.Gateway.Api.Services;
using System.Net;
using System.Text.Json;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Gateway.Api;
using BotNexus.Gateway.Api.Controllers;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace BotNexus.Gateway.Api.Tests;

public sealed partial class CopilotQuotaControllerTests
{
    [Theory]
    [InlineData("failure")]
    [InlineData("timeout")]
    [InlineData("removed")]
    [InlineData("success")]
    [InlineData("busy")]
    public async Task Refresh_RotationWithoutRead_NeverReturnsPreviousAccount(string completion)
    {
        var (fs, path, auth) = MutableAuth();
        var clock = new TimerClock();
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var handler = new RecordingHandler((_, _) =>
        {
            if (++requests == 1) return Task.FromResult(QuotaResponse());
            entered.TrySetResult();
            return release.Task;
        });
        var service = CopilotAccountUsageTesting.Create(auth, new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance, clock);
        var seeded = await service.RefreshAsync();
        seeded.Snapshots.ShouldHaveSingleItem().Remaining.ShouldBe(13m);
        seeded.LastSuccessAtUtc.ShouldNotBeNull();
        clock.Advance(TimeSpan.FromMinutes(6));
        var pending = service.RefreshAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        fs.File.WriteAllText(path, completion == "removed" ? "{}" : """{"github-copilot":{"refresh":"account-B-longer"}}""");
        if (completion == "busy")
        {
            var busy = await service.RefreshAsync(force: true);
            busy.Snapshots.ShouldBeEmpty();
            busy.LastSuccessAtUtc.ShouldBeNull();
            requests.ShouldBe(2);
        }
        if (completion == "timeout") clock.Advance(TimeSpan.FromSeconds(11));
        else if (completion is "failure" or "removed") release.SetException(new HttpRequestException("private failure"));
        else release.SetResult(QuotaResponse());
        var state = await pending.WaitAsync(TimeSpan.FromSeconds(30));
        state.Snapshots.ShouldBeEmpty();
        state.LastSuccessAtUtc.ShouldBeNull();
        state.LastAttemptAtUtc.ShouldBeNull();
        state.AttemptState.ShouldBe("unavailable");
        if (completion == "timeout") release.SetResult(QuotaResponse());
    }

    [Fact]
    public async Task Refresh_RotationInsideThrottle_InvalidatesBeforeReturningOrFetching()
    {
        var (fs, path, auth) = MutableAuth();
        var handler = new RecordingHandler(_ => QuotaResponse());
        var service = CopilotAccountUsageTesting.Create(auth, new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);
        var seeded = await service.RefreshAsync();
        fs.File.WriteAllText(path, """{"github-copilot":{"refresh":"account-B-longer"}}""");
        var current = await service.RefreshAsync();
        current.Snapshots.ShouldHaveSingleItem().Remaining.ShouldBe(13m);
        handler.Requests.Count.ShouldBe(2);
        handler.Requests[1].AuthorizationParameter.ShouldBe("account-B-longer");
        seeded.LastSuccessAtUtc.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("missing", true)]
    [InlineData("scoped", false)]
    [InlineData("scoped", true)]
    [InlineData("satellite", false)]
    [InlineData("satellite", true)]
    public async Task BothRoutes_ExecuteDeniedResponseWithoutAuthenticationScheme_Return403(string caller, bool post)
    {
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("No upstream permitted"));
        var service = CopilotAccountUsageTesting.Create(CreateAuth("oauth"), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthentication(); // No default authentication/forbid scheme.
        services.AddControllers();
        using var provider = services.BuildServiceProvider();
        var controller = AuthorizedController(service, false);
        controller.HttpContext.RequestServices = provider;
        if (caller == "missing") controller.HttpContext.Items.Clear();
        else if (caller == "satellite") controller.HttpContext.Items["BotNexus.Gateway.CallerIdentity"] = new GatewayCallerIdentity
        {
            CallerId = "satellite:test", IsAdmin = false, Permissions = ["satellite"]
        };
        var result = post ? await controller.RefreshQuota(CancellationToken.None) : controller.GetQuota(CancellationToken.None);
        await result.ExecuteResultAsync(new ActionContext(controller.HttpContext, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()));
        controller.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        handler.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("copilot", "github-copilot")]
    [InlineData("github-copilot", "copilot")]
    public async Task Credential_DisabledCanonicalAlias_CannotBypassViaOtherName(string configured, string requested)
    {
        var (fs, _, _) = MutableAuth();
        var options = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<PlatformConfig>>();
        options.CurrentValue.Returns(new PlatformConfig { Providers = new() { [configured] = new ProviderConfig { Enabled = false } } });
        var auth = new GatewayAuthManager(options, NullLogger<GatewayAuthManager>.Instance, fs, [new CopilotProviderAuthContributor()]);
        auth.ResolveAccountCredential(configured).ShouldBeNull();
        auth.ResolveAccountCredential(requested).ShouldBeNull();
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("Disabled"));
        var service = CopilotAccountUsageTesting.Create(auth, new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance);
        (await service.RefreshAsync(requested)).Snapshots.ShouldBeEmpty();
        handler.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("completions")]
    [InlineData("premium_interactions")]
    public void Parser_FractionalFieldsAcrossEveryDimension_AreNotFloored(string dimension)
    {
        using var json = JsonDocument.Parse("{\"quota_snapshots\":{\"" + dimension + "\":{\"entitlement\":10.5,\"quota_remaining\":8.25,\"percent_remaining\":79.975,\"overage_count\":0.125}}}");
        var quota = CopilotAccountQuotaParser.Parse(json.RootElement, DateTimeOffset.UtcNow).ShouldHaveSingleItem();
        quota.Entitlement.ShouldBe(10.5m);
        quota.Remaining.ShouldBe(8.25m);
        quota.PercentRemaining.ShouldBe(79.975m);
        quota.OverageCount.ShouldBe(0.125m);
        quota.IsUnlimited.ShouldBeNull();
        quota.IsPartial.ShouldBeTrue();
    }

    [Theory]
    [InlineData("{\"entitlement\":\"bad\",\"quota_remaining\":-1,\"percent_remaining\":101,\"overage_count\":null,\"unlimited\":\"yes\"}")]
    [InlineData("{}")]
    [InlineData("{\"unlimited\":true,\"entitlement\":-1,\"quota_remaining\":-1}")]
    public void Parser_MalformedAllInvalidAndUnlimitedUnknown_StayPartialWithoutInventedValues(string item)
    {
        using var json = JsonDocument.Parse("{\"quota_snapshots\":{\"chat\":" + item + "}}");
        var quota = CopilotAccountQuotaParser.Parse(json.RootElement, DateTimeOffset.UtcNow).ShouldHaveSingleItem();
        quota.IsPartial.ShouldBeTrue();
        quota.Entitlement.ShouldBeNull();
        quota.Remaining.ShouldBeNull();
        quota.PercentRemaining.ShouldBeNull();
        quota.OverageCount.ShouldBeNull();
        quota.OveragePermitted.ShouldBeNull();
        quota.IsUnlimited.ShouldBe(item.Contains("true", StringComparison.Ordinal) ? true : (bool?)null);
        quota.Unit.ShouldBe("provider quota units");
    }

    [Fact]
    public void Parser_CompleteDimensionAndUnsupportedUnits_AreHonest()
    {
        using var json = JsonDocument.Parse("""{"quota_reset_date":"2099-01-01","quota_snapshots":{"chat":{"entitlement":10.5,"quota_remaining":8.25,"percent_remaining":79.975,"overage_count":0.125,"overage_permitted":false,"unlimited":false,"unit":"private-unsupported-billing-credits"}}}""");
        var quota = CopilotAccountQuotaParser.Parse(json.RootElement, DateTimeOffset.UtcNow).ShouldHaveSingleItem();
        quota.IsPartial.ShouldBeFalse();
        quota.Unit.ShouldBe("provider quota units");
        JsonSerializer.Serialize(quota).ShouldNotContain("private-unsupported", Case.Sensitive);
    }

    [Fact]
    public async Task Refresh_FailedAttempt_RetainsPriorSuccessfulObservationIndependentlyOfFractions()
    {
        var clock = new TimerClock();
        var fail = false;
        var handler = new RecordingHandler(_ => fail ? throw new HttpRequestException("failure") : QuotaResponse());
        var service = CopilotAccountUsageTesting.Create(CreateAuth("oauth"), new CopilotDiscoveryClient(new HttpClient(handler)), NullLogger<CopilotAccountUsageSource>.Instance, clock);
        var success = await service.RefreshAsync();
        clock.Advance(TimeSpan.FromMinutes(6));
        fail = true;
        var failed = await service.RefreshAsync();
        failed.AttemptState.ShouldBe("error");
        failed.IsStale.ShouldBeTrue();
        failed.LastSuccessAtUtc.ShouldBe(success.LastSuccessAtUtc);
        failed.Snapshots.ShouldHaveSingleItem().Remaining.ShouldBe(13m);
    }

    private static HttpResponseMessage QuotaResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"quota_snapshots":{"chat":{"quota_remaining":13}}}""")
    };

    private static (System.IO.Abstractions.TestingHelpers.MockFileSystem Fs, string Path, GatewayAuthManager Auth) MutableAuth()
    {
        var fs = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var path = System.IO.Path.Combine(PlatformConfigLoader.GetDefaultConfigDirectory(fs), "auth.json");
        fs.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path) ?? throw new InvalidOperationException());
        fs.File.WriteAllText(path, """{"github-copilot":{"refresh":"account-A"}}""");
        var options = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<PlatformConfig>>();
        options.CurrentValue.Returns(new PlatformConfig());
        return (fs, path, new GatewayAuthManager(options, NullLogger<GatewayAuthManager>.Instance, fs, [new CopilotProviderAuthContributor()]));
    }
}
