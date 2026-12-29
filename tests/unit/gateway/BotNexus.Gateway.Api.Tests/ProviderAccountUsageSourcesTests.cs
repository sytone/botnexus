using BotNexus.Agent.Providers.Core.AccountUsage;
using BotNexus.Cron;
using BotNexus.Gateway.Api.Services;
using NSubstitute;

namespace BotNexus.Gateway.Api.Tests;

public sealed class ProviderAccountUsageSourcesTests
{
    [Fact]
    public void NoSources_ServeNothing_AndReportEveryInstanceUnavailable()
    {
        var sources = new ProviderAccountUsageSources([]);

        sources.DefaultInstance.ShouldBeNull();
        sources.ListInstances().ShouldBeEmpty();
        sources.LegacyUnattributedObservations.ShouldBe(0);
        var (fallback, fallbackInstance) = sources.Resolve(null);
        fallbackInstance.ShouldBeEmpty();
        fallback.ReadQuota(fallbackInstance).Instance.ShouldBeNull();
        var (unknown, unknownInstance) = sources.Resolve("anything");
        unknownInstance.ShouldBe("anything");
        unknown.ReadUsage(unknownInstance, CancellationToken.None).ShouldBeNull();
    }

    [Fact]
    public void Resolve_RoutesNamedAndDefaultInstancesToTheProviderThatServesThem()
    {
        var alpha = new FakeSource("alpha", "alpha-default", "alpha-default", "alpha-work");
        var beta = new FakeSource("beta", "beta-default", "beta-default", "beta-home");
        var sources = new ProviderAccountUsageSources([alpha, beta]);

        sources.DefaultInstance.ShouldBe("alpha-default");
        sources.Resolve(null).ShouldBe(Route(alpha, "alpha-default"));
        sources.Resolve("beta-home").ShouldBe(Route(beta, "beta-home"));
        sources.Resolve("alpha-work").ShouldBe(Route(alpha, "alpha-work"));
    }

    [Fact]
    public async Task Resolve_UnknownInstance_NeverReachesTheDefaultSource()
    {
        var alpha = new FakeSource("alpha", "alpha-default", "alpha-default");
        var sources = new ProviderAccountUsageSources([alpha]);

        var (source, instance) = sources.Resolve("unknown");
        source.ReadQuota(instance).Instance.ShouldBeNull();
        await source.RefreshQuotaAsync(instance, force: true, CancellationToken.None);
        source.ReadUsage(instance, CancellationToken.None).ShouldBeNull();

        source.ShouldNotBeSameAs(alpha);
        alpha.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ReadsAndRefreshes_AreIsolatedToTheResolvedProvider()
    {
        var alpha = new FakeSource("alpha", "alpha-default", "alpha-default");
        var beta = new FakeSource("beta", "beta-default", "beta-default");
        var sources = new ProviderAccountUsageSources([alpha, beta]);

        var (source, instance) = sources.Resolve("beta-default");
        source.ReadQuota(instance).Instance.ShouldBe("beta-default");
        (await source.RefreshQuotaAsync(instance, force: false, CancellationToken.None)).Instance.ShouldBe("beta-default");
        source.ReadUsage(instance, CancellationToken.None).ShouldNotBeNull().Instance.ShouldBe("beta-default");

        alpha.Calls.ShouldBeEmpty();
        beta.Calls.ShouldBe(["read:beta-default", "refresh:beta-default", "usage:beta-default"]);
    }

    [Fact]
    public void ListInstances_MergesProviders_FirstOwnerWins_OrdinalOrder_AndCapped()
    {
        var alpha = new FakeSource("alpha", "Shared", ["Shared", "b", .. Enumerable.Range(0, 70).Select(i => $"alpha-{i:D2}")]) { Legacy = 2 };
        var beta = new FakeSource("beta", "a", "a", "Shared", "B") { Legacy = 3 };
        var sources = new ProviderAccountUsageSources([alpha, beta]);

        var instances = sources.ListInstances();

        instances.Count.ShouldBe(64);
        instances.Select(i => i.Instance).ShouldBe(instances.Select(i => i.Instance).Order(StringComparer.Ordinal));
        instances.Select(i => i.Instance).ShouldBeUnique();
        instances.Take(3).ShouldBe([new("B", "beta"), new("Shared", "alpha"), new("a", "beta")]);
        sources.LegacyUnattributedObservations.ShouldBe(5);
    }

    [Fact]
    public async Task Details_ServeEverySnapshotTheProviderReports_SoAPartialAccountIsNeverShownComplete()
    {
        var snapshots = Enumerable.Range(1, 4).Select(i => new ProviderQuotaSnapshot
        {
            QuotaId = $"dimension-{i}", Unit = "credits", Entitlement = 10, Remaining = 5, PercentRemaining = 50,
            OverageCount = 0, OveragePermitted = false, IsUnlimited = false, ResetDate = i == 4 ? null : "2026-01-01",
        }).ToList();
        var source = new FakeSource("alpha", "alpha-default", "alpha-default") { Snapshots = snapshots };
        var cron = Substitute.For<ICronStore>();
        cron.GetRunActivityAsync(Arg.Any<CronRunActivityQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<CronRunActivity>(new InvalidOperationException("store unavailable")));
        var service = new ProviderUsageDetailsService(new ProviderAccountUsageSources([source]), cron);

        var details = await service.ReadAsync();

        details.Account.Snapshots.Select(s => s.QuotaId).ShouldBe(snapshots.Select(s => s.QuotaId));
        details.Account.IsPartial.ShouldBeTrue();
    }

    private static (IProviderAccountUsageSource Source, string Instance) Route(IProviderAccountUsageSource source, string instance)
        => (source, instance);

    private sealed class FakeSource(string providerType, string defaultInstance, params string[] instances) : IProviderAccountUsageSource
    {
        public List<string> Calls { get; } = [];
        public long Legacy { get; init; }
        public IReadOnlyList<ProviderQuotaSnapshot> Snapshots { get; init; } = [];
        public string ProviderType => providerType;
        public string DefaultInstance => defaultInstance;
        public long LegacyUnattributedObservations => Legacy;
        public IReadOnlyList<string> ListInstances() => instances;
        public bool Serves(string instance) => instances.Contains(instance, StringComparer.Ordinal);

        public ProviderAccountQuotaState ReadQuota(string instance)
        {
            Calls.Add($"read:{instance}");
            return State(instance);
        }

        public Task<ProviderAccountQuotaState> RefreshQuotaAsync(string instance, bool force, CancellationToken cancellationToken)
        {
            Calls.Add($"refresh:{instance}");
            return Task.FromResult(State(instance));
        }

        public ProviderAccountUsage? ReadUsage(string instance, CancellationToken cancellationToken)
        {
            Calls.Add($"usage:{instance}");
            return new ProviderAccountUsage(instance, State(instance), []);
        }

        private ProviderAccountQuotaState State(string instance) => new()
        {
            Instance = instance, Snapshots = Snapshots, LastSuccessAtUtc = DateTimeOffset.UnixEpoch,
        };
    }
}
