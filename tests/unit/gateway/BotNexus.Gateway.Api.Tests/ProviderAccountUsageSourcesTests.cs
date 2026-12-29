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

        sources.Snapshot().DefaultInstance.ShouldBeNull();
        sources.Snapshot().Instances.ShouldBeEmpty();
        sources.LegacyUnattributedObservations.ShouldBe(0);
        var (fallback, fallbackInstance) = sources.Snapshot().Resolve(null);
        fallbackInstance.ShouldBeEmpty();
        fallback.ReadQuota(fallbackInstance).Instance.ShouldBeNull();
        var (unknown, unknownInstance) = sources.Snapshot().Resolve("anything");
        unknownInstance.ShouldBe("anything");
        unknown.ReadUsage(unknownInstance, CancellationToken.None).ShouldBeNull();
    }

    [Fact]
    public void Resolve_RoutesNamedAndDefaultInstancesToTheProviderThatServesThem()
    {
        var alpha = new FakeSource("alpha", "alpha-default", "alpha-default", "alpha-work");
        var beta = new FakeSource("beta", "beta-default", "beta-default", "beta-home");
        var sources = new ProviderAccountUsageSources([alpha, beta]);

        sources.Snapshot().DefaultInstance.ShouldBe("alpha-default");
        sources.Snapshot().Resolve(null).ShouldBe(Route(alpha, "alpha-default"));
        sources.Snapshot().Resolve("beta-home").ShouldBe(Route(beta, "beta-home"));
        sources.Snapshot().Resolve("alpha-work").ShouldBe(Route(alpha, "alpha-work"));
    }

    [Fact]
    public void DefaultInstance_SkipsAProvidersUnadvertisedDefault_SoThePickerAndOmittedRequestsAgree()
    {
        var alpha = new FakeSource("alpha", "alpha-disabled", "alpha-work");
        var beta = new FakeSource("beta", "beta-default", "beta-default");
        var sources = new ProviderAccountUsageSources([alpha, beta]);

        sources.Snapshot().DefaultInstance.ShouldBe("beta-default");
        sources.Snapshot().Resolve(null).ShouldBe(Route(beta, "beta-default"));
        sources.Snapshot().Instances.Select(i => i.Instance).ShouldContain("beta-default");
    }

    [Fact]
    public void DefaultInstance_WithNoAdvertisedProviderDefault_FallsBackToTheFirstAdvertisedServedInstance()
    {
        var alpha = new FakeSource("alpha", "alpha-disabled", "alpha-work", "alpha-home");
        var sources = new ProviderAccountUsageSources([alpha]);

        sources.Snapshot().DefaultInstance.ShouldBe("alpha-home");
        sources.Snapshot().Resolve(null).ShouldBe(Route(alpha, "alpha-home"));
        alpha.Calls.ShouldBeEmpty();
    }

    [Fact]
    public void DefaultInstance_PrefersAnotherProvidersConfiguredInstance_OverAnImplicitCanonicalDefault()
    {
        var alpha = new FakeSource("alpha", "alpha-canonical", "alpha-canonical") { Implicit = new HashSet<string>(["alpha-canonical"]) };
        var beta = new FakeSource("beta", "beta-default", "beta-work");
        var snapshot = new ProviderAccountUsageSources([alpha, beta]).Snapshot();

        snapshot.DefaultInstance.ShouldBe("beta-work");
        snapshot.Resolve(null).ShouldBe(Route(beta, "beta-work"));
        snapshot.Instances.Select(i => i.Instance).ShouldBe(["alpha-canonical", "beta-work"]);
    }

    [Fact]
    public void DefaultInstance_AConfiguredProvidersImplicitCanonical_StaysItsDefault()
    {
        var alpha = new FakeSource("alpha", "alpha-canonical", "alpha-canonical", "alpha-work") { Implicit = new HashSet<string>(["alpha-canonical"]) };
        var beta = new FakeSource("beta", "beta-default", "beta-work");

        new ProviderAccountUsageSources([alpha, beta]).Snapshot().Resolve(null).ShouldBe(Route(alpha, "alpha-canonical"));
    }

    [Fact]
    public void DefaultInstance_WithOnlyImplicitInstances_FallsBackToTheImplicitCanonicalDefault()
    {
        var alpha = new FakeSource("alpha", "alpha-canonical", "alpha-canonical") { Implicit = new HashSet<string>(["alpha-canonical"]) };

        new ProviderAccountUsageSources([alpha]).Snapshot().Resolve(null).ShouldBe(Route(alpha, "alpha-canonical"));
    }

    /// <summary>
    /// Instance lists read configuration; one request must read each provider's list once so the
    /// picker, the default and the route are decided from the same configuration.
    /// </summary>
    [Fact]
    public void Snapshot_ReadsEachProvidersInstancesOnce_ForThePickerTheDefaultAndTheRoute()
    {
        var alpha = new FakeSource("alpha", "alpha-default", "alpha-default");
        var beta = new FakeSource("beta", "beta-default", "beta-default");
        var snapshot = new ProviderAccountUsageSources([alpha, beta]).Snapshot();

        snapshot.Instances.Count.ShouldBe(2);
        snapshot.DefaultInstance.ShouldBe("alpha-default");
        snapshot.Resolve(null).ShouldBe(Route(alpha, "alpha-default"));

        alpha.ListCalls.ShouldBe(1);
        beta.ListCalls.ShouldBe(1);
    }

    /// <summary>
    /// A configuration change after the snapshot must not move an advertised instance to another
    /// provider: the response is labelled with the advertising provider's type, so it must be read
    /// from that provider too.
    /// </summary>
    [Fact]
    public void Resolve_AdvertisedInstanceMovedAfterTheSnapshot_StaysWithTheProviderThatAdvertisedIt()
    {
        var alpha = new FakeSource("alpha", "alpha-default", "shared");
        var beta = new FakeSource("beta", "beta-default", "beta-default");
        var snapshot = new ProviderAccountUsageSources([alpha, beta]).Snapshot();

        alpha.LiveServed = [];
        beta.LiveServed = ["shared"];

        snapshot.Instances.ShouldContain(new ProviderUsageInstance("shared", "alpha"));
        snapshot.Resolve("shared").ShouldBe(Route(alpha, "shared"));
    }

    [Fact]
    public void Resolve_UnadvertisedAlias_ResolvesAgainstTheProvidersLiveState()
    {
        var alpha = new FakeSource("alpha", "alpha-default", "alpha-default") { LiveServed = ["alpha-default", "alias"] };

        new ProviderAccountUsageSources([alpha]).Snapshot().Resolve("alias").ShouldBe(Route(alpha, "alias"));
    }

    [Fact]
    public async Task Resolve_UnknownInstance_NeverReachesTheDefaultSource()
    {
        var alpha = new FakeSource("alpha", "alpha-default", "alpha-default");
        var sources = new ProviderAccountUsageSources([alpha]);

        var (source, instance) = sources.Snapshot().Resolve("unknown");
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

        var (source, instance) = sources.Snapshot().Resolve("beta-default");
        source.ReadQuota(instance).Instance.ShouldBe("beta-default");
        (await source.RefreshQuotaAsync(instance, force: false, CancellationToken.None)).Instance.ShouldBe("beta-default");
        source.ReadUsage(instance, CancellationToken.None).ShouldNotBeNull().Instance.ShouldBe("beta-default");

        alpha.Calls.ShouldBeEmpty();
        beta.Calls.ShouldBe(["read:beta-default", "refresh:beta-default", "usage:beta-default"]);
    }

    [Fact]
    public void Snapshot_Instances_MergeProviders_FirstOwnerWins_OrdinalOrder_AndCapped()
    {
        var alpha = new FakeSource("alpha", "Shared", ["Shared", "b", .. Enumerable.Range(0, 70).Select(i => $"alpha-{i:D2}")]) { Legacy = 2 };
        var beta = new FakeSource("beta", "a", "a", "Shared", "B") { Legacy = 3 };
        var sources = new ProviderAccountUsageSources([alpha, beta]);

        var instances = sources.Snapshot().Instances;

        instances.Count.ShouldBe(64);
        instances.Select(i => i.Instance).ShouldBe(instances.Select(i => i.Instance).Order(StringComparer.Ordinal));
        instances.Select(i => i.Instance).ShouldBeUnique();
        instances.Take(3).ShouldBe([new("B", "beta"), new("Shared", "alpha"), new("a", "beta")]);
        sources.LegacyUnattributedObservations.ShouldBe(5);
    }

    /// <summary>
    /// The cap keeps configured accounts ahead of implicit ones, so a provider offering many implicit
    /// accounts can neither hide the operator's configured account nor take the default from it.
    /// </summary>
    [Fact]
    public void Snapshot_Cap_KeepsConfiguredInstancesAheadOfImplicitOnes_AndTheDefaultAmongThem()
    {
        var implicitAccounts = Enumerable.Range(0, 64).Select(i => $"alpha-{i:D2}").ToArray();
        var alpha = new FakeSource("alpha", "alpha-00", implicitAccounts) { Implicit = new HashSet<string>(implicitAccounts) };
        var zulu = new FakeSource("zulu", "z-default", "z-work");
        var snapshot = new ProviderAccountUsageSources([alpha, zulu]).Snapshot();

        snapshot.Instances.Count.ShouldBe(64);
        snapshot.Instances.ShouldContain(new ProviderUsageInstance("z-work", "zulu"));
        snapshot.Instances.Select(i => i.Instance).ShouldBe(snapshot.Instances.Select(i => i.Instance).Order(StringComparer.Ordinal));
        snapshot.DefaultInstance.ShouldBe("z-work");
        snapshot.Resolve(null).ShouldBe(Route(zulu, "z-work"));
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
        var service = new ProviderUsageDetailsService(new ProviderAccountUsageSources([source]), UnavailableCron());

        var details = await service.ReadAsync();

        details.Account.Snapshots.Select(s => s.QuotaId).ShouldBe(snapshots.Select(s => s.QuotaId));
        details.Account.IsPartial.ShouldBeTrue();
    }

    [Theory]
    [InlineData(new[] { "credits", "credits" }, "credits")]
    [InlineData(new[] { "credits", "requests" }, null)]
    [InlineData(new string[0], null)]
    public async Task Details_AccountUnit_IsTheSnapshotsSharedUnit_AndAbsentWhenTheyDisagree(string[] units, string? expected)
    {
        var snapshots = units.Select((unit, i) => new ProviderQuotaSnapshot { QuotaId = $"dimension-{i}", Unit = unit }).ToList();
        var source = new FakeSource("alpha", "alpha-default", "alpha-default") { Snapshots = snapshots };
        var service = new ProviderUsageDetailsService(new ProviderAccountUsageSources([source]), UnavailableCron());

        var details = await service.ReadAsync();

        details.Account.Unit.ShouldBe(expected);
    }

    [Fact]
    public async Task Details_CarryTheUnitEachProviderReportsForItsHeaderCounts()
    {
        var observed = DateTimeOffset.UtcNow;
        var source = new FakeSource("alpha", "alpha-default", "alpha-default")
        {
            Headers =
            [
                new ProviderHeaderQuotaObservation("monthly-credits", observed, 40, 75, 30, 0, false, null, false) { CountUnit = "credits" },
                new ProviderHeaderQuotaObservation("legacy", observed, 10, 50, 5, 0, false, null, false),
            ],
        };
        var service = new ProviderUsageDetailsService(new ProviderAccountUsageSources([source]), UnavailableCron());

        var details = await service.ReadAsync();

        details.Headers.Select(h => (h.QuotaId, h.CountUnit)).ShouldBe(
            [("monthly-credits", "credits"), ("legacy", "provider quota units")], ignoreOrder: true);
    }

    private static ICronStore UnavailableCron()
    {
        var cron = Substitute.For<ICronStore>();
        cron.GetRunActivityAsync(Arg.Any<CronRunActivityQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<CronRunActivity>(new InvalidOperationException("store unavailable")));
        return cron;
    }

    private static (IProviderAccountUsageSource Source, string Instance) Route(IProviderAccountUsageSource source, string instance)
        => (source, instance);

    private sealed class FakeSource(string providerType, string defaultInstance, params string[] instances) : IProviderAccountUsageSource
    {
        public List<string> Calls { get; } = [];
        public int ListCalls { get; private set; }
        public long Legacy { get; init; }
        public IReadOnlyList<ProviderQuotaSnapshot> Snapshots { get; init; } = [];
        public IReadOnlyList<ProviderHeaderQuotaObservation> Headers { get; init; } = [];
        public string ProviderType => providerType;
        public string DefaultInstance => defaultInstance;
        public long LegacyUnattributedObservations => Legacy;
        public IReadOnlySet<string> Implicit { get; init; } = new HashSet<string>(StringComparer.Ordinal);
        public IReadOnlyList<AdvertisedUsageInstance> ListInstances()
        {
            ListCalls++;
            return instances.Select(i => new AdvertisedUsageInstance(i, !Implicit.Contains(i))).ToList();
        }
        public IReadOnlyList<string>? LiveServed { get; set; }
        public bool Serves(string instance) => (LiveServed ?? instances).Contains(instance, StringComparer.Ordinal);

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
            return new ProviderAccountUsage(instance, State(instance), Headers);
        }

        private ProviderAccountQuotaState State(string instance) => new()
        {
            Instance = instance, Snapshots = Snapshots, LastSuccessAtUtc = DateTimeOffset.UnixEpoch,
        };
    }
}
