using BotNexus.Agent.Providers.Copilot.AccountUsage;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Headers;
using BotNexus.Agent.Providers.Core.AccountUsage;
using BotNexus.Cron;
using BotNexus.Gateway.Api.Controllers;
using BotNexus.Gateway.Api.Services;
using BotNexus.Gateway.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace BotNexus.Gateway.Api.Tests;

/// <summary>
/// Builds the Copilot account usage source over a real <see cref="GatewayAuthManager"/>, and the
/// provider-neutral services and controllers that serve it, so these tests exercise the host's
/// credential port end to end.
/// </summary>
internal static class CopilotAccountUsageTesting
{
    public static CopilotAccountUsageSource Create(GatewayAuthManager auth, CopilotDiscoveryClient client,
        ILogger<CopilotAccountUsageSource> logger, TimeProvider? clock = null, CopilotHeaderQuotaStore? headers = null,
        IOptionsMonitor<PlatformConfig>? config = null)
        => new(auth, new PlatformConfigProviderInstanceSource(config ?? EmptyConfig()), client, headers ?? new CopilotHeaderQuotaStore(), logger, clock);

    public static ProviderUsageDetailsService Details(IProviderAccountUsageSource account, ICronStore cron, TimeProvider? clock = null)
        => new(new ProviderAccountUsageSources([account]), cron, clock);

    public static ProviderQuotaController QuotaController(IProviderAccountUsageSource account, bool isAdmin = true)
    {
        var context = new DefaultHttpContext();
        context.Items["BotNexus.Gateway.CallerIdentity"] = new BotNexus.Gateway.Abstractions.Security.GatewayCallerIdentity
        {
            CallerId = "test", IsAdmin = isAdmin, AllowedAgents = isAdmin ? [] : ["scoped-agent"]
        };
        return new ProviderQuotaController(new ProviderAccountUsageSources([account])) { ControllerContext = new ControllerContext { HttpContext = context } };
    }

    // The defaults the retired host quota service exposed, kept so each test states only what it varies.
    public static Task<ProviderAccountQuotaState> ReadAsync(this IProviderAccountUsageSource source, string instance = "github-copilot")
        => Task.FromResult(source.ReadQuota(instance));

    public static Task<ProviderAccountQuotaState> RefreshAsync(this IProviderAccountUsageSource source, string instance = "github-copilot",
        bool force = false, CancellationToken cancellationToken = default)
        => source.RefreshQuotaAsync(instance, force, cancellationToken);

    private static IOptionsMonitor<PlatformConfig> EmptyConfig()
    {
        var options = Substitute.For<IOptionsMonitor<PlatformConfig>>();
        options.CurrentValue.Returns(new PlatformConfig());
        return options;
    }
}
