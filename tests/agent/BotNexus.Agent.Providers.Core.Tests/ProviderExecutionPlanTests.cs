using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Core.Tests;

public sealed class ProviderExecutionPlanTests
{
    [Fact]
    public async Task BindPhase_ReviewThenRepair_ReservesEachPhaseOnceInOrder()
    {
        var fixture = new Fixture(withRepair: true);
        using var run = ProviderInvocationRun.Create();
        using var primary = fixture.BindPrimary(run);

        primary.Phase.ShouldBeNull();
        primary.TryGetNextPhase(out var kind, out var model).ShouldBeTrue();
        kind.ShouldBe(ProviderPhaseKind.Review);
        model.Id.ShouldBe("review-model");

        using var review = fixture.BindPhase(primary, run, ProviderPhaseKind.Review);
        review.Phase.ShouldBe(ProviderPhaseKind.Review);
        review.IsPhaseOf(primary).ShouldBeTrue();
        primary.IsPhaseOf(review).ShouldBeFalse();
        await review.ValidateAsync(model, fixture.Context, fixture.Generation, fixture.Execution,
            review.CreateRequest(fixture.Context, fixture.Generation), default);
        Should.Throw<ProviderPreparationException>(() => fixture.BindPhase(primary, run, ProviderPhaseKind.Review));

        primary.TryGetNextPhase(out kind, out model).ShouldBeTrue();
        kind.ShouldBe(ProviderPhaseKind.Repair);
        using var repair = fixture.BindPhase(review, run, ProviderPhaseKind.Repair);
        repair.IsPhaseOf(primary).ShouldBeTrue();
        primary.TryGetNextPhase(out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void BindPhase_OutOfOrderKind_IsDeniedAndConsumesNothing()
    {
        var fixture = new Fixture(withRepair: true);
        using var run = ProviderInvocationRun.Create();
        using var primary = fixture.BindPrimary(run);

        Should.Throw<ProviderPreparationException>(() => fixture.BindPhase(primary, run, ProviderPhaseKind.Repair));
        primary.TryGetNextPhase(out var kind, out _).ShouldBeTrue();
        kind.ShouldBe(ProviderPhaseKind.Review);
    }

    [Fact]
    public async Task BindPhase_ConcurrentSiblings_OnlyOneReservationWins()
    {
        var fixture = new Fixture(withRepair: false);
        using var run = ProviderInvocationRun.Create();
        using var primary = fixture.BindPrimary(run);
        using var sibling = fixture.BindPrimary(run);
        using var gate = new Barrier(2);

        var results = await Task.WhenAll(
            Task.Run(() => TryBind(primary)),
            Task.Run(() => TryBind(sibling)));

        results.Count(bound => bound is not null).ShouldBe(1);
        foreach (var bound in results) bound?.Dispose();

        PreparedProviderInvocation? TryBind(PreparedProviderInvocation from)
        {
            gate.SignalAndWait();
            try { return fixture.BindPhase(from, run, ProviderPhaseKind.Review); }
            catch (ProviderPreparationException) { return null; }
        }
    }

    [Fact]
    public void BindPhase_OtherRunOrAccount_IsDenied()
    {
        var fixture = new Fixture(withRepair: false);
        using var run = ProviderInvocationRun.Create();
        using var other = ProviderInvocationRun.Create();
        using var primary = fixture.BindPrimary(run);

        Should.Throw<ProviderPreparationException>(() => fixture.BindPhase(primary, other, ProviderPhaseKind.Review));
        var changed = fixture.Execution with { AccountIdentity = new("test", new object(), "g1", "https://example.com", "test-mode") };
        Should.Throw<ProviderPreparationException>(() => primary.BindPhase(run, ProviderPhaseKind.Review, fixture.Context,
            fixture.Generation, changed, fixture.Validator));
    }

    [Fact]
    public void BindPhase_FailedBind_ConsumesReservation()
    {
        var fixture = new Fixture(withRepair: false);
        using var run = ProviderInvocationRun.Create();
        using var primary = fixture.BindPrimary(run);

        Should.Throw<ProviderPreparationException>(() => primary.BindPhase(run, ProviderPhaseKind.Review, fixture.Context,
            fixture.Generation with { MaxTokens = 4096 }, fixture.Execution, fixture.Validator));
        primary.TryGetNextPhase(out _, out _).ShouldBeFalse();
        Should.Throw<ProviderPreparationException>(() => fixture.BindPhase(primary, run, ProviderPhaseKind.Review));
    }

    [Fact]
    public void RunDispose_EndsPrimaryLeaseOnceAndInvalidatesPhases()
    {
        var fixture = new Fixture(withRepair: false);
        var run = ProviderInvocationRun.Create();
        var primary = fixture.BindPrimary(run);
        var review = fixture.BindPhase(primary, run, ProviderPhaseKind.Review);

        run.Dispose();

        fixture.PrimaryLease.DisposeCount.ShouldBe(1);
        fixture.ReviewLease.DisposeCount.ShouldBe(1);
        review.BelongsTo(run).ShouldBeFalse();
        primary.TryGetNextPhase(out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void Constructor_InvalidPhaseShapes_AreDenied()
    {
        var fixture = new Fixture(withRepair: false);
        var lease = new CountingLease();
        ProviderModelPhase Phase(ProviderPhaseKind kind, string id = "phase-model") => new(kind, Fixture.Model(id), lease);

        Should.Throw<ProviderPreparationException>(() => new ProviderModelResolution(Fixture.Model("p"), lease, []));
        Should.Throw<ProviderPreparationException>(() => new ProviderModelResolution(Fixture.Model("p"), lease, [Phase(ProviderPhaseKind.Repair)]));
        Should.Throw<ProviderPreparationException>(() => new ProviderModelResolution(Fixture.Model("p"), lease,
            [Phase(ProviderPhaseKind.Review), Phase(ProviderPhaseKind.Review)]));
        Should.Throw<ProviderPreparationException>(() => new ProviderModelResolution(Fixture.Model("p"), lease,
            [new ProviderModelPhase(ProviderPhaseKind.Review, Fixture.Model("x") with { Provider = "other" }, lease)]));
        Should.Throw<ProviderPreparationException>(() => new ProviderModelResolution(Fixture.Model("p"), lease,
            [new ProviderModelPhase(ProviderPhaseKind.Review, fixture.Resolution.Model, lease)]));
    }

    [Fact]
    public void SingleModelResolution_HasNoPhases()
    {
        var client = new LlmClient(new ApiProviderRegistry(), new ModelRegistry());
        var fixture = new Fixture(withRepair: false);
        using var run = ProviderInvocationRun.Create();
        using var binding = client.BindPreparedInvocation(new ProviderModelResolution(Fixture.Model("solo"), new CountingLease()),
            run, fixture.Context, fixture.Generation, fixture.Execution, fixture.Validator);

        binding.TryGetNextPhase(out _, out _).ShouldBeFalse();
        Should.Throw<ProviderPreparationException>(() => binding.BindPhase(run, ProviderPhaseKind.Review, fixture.Context,
            fixture.Generation, fixture.Execution, fixture.Validator));
    }

    private sealed class Fixture
    {
        public LlmClient Client { get; } = new(new ApiProviderRegistry(), new ModelRegistry());
        public CountingLease PrimaryLease { get; } = new();
        public CountingLease ReviewLease { get; } = new();
        public CountingLease RepairLease { get; } = new();
        public ProviderModelResolution Resolution { get; }
        public Context Context { get; } = new("host-approved", []);
        public GenerationOptions Generation { get; } = new() { MaxTokens = 512, ContextWindow = 4096 };
        public ProviderExecutionOptions Execution { get; } = new()
        {
            AccountIdentity = new("test", new object(), "g1", "https://example.com", "test-mode")
        };

        public Fixture(bool withRepair)
        {
            List<ProviderModelPhase> phases = [new(ProviderPhaseKind.Review, Model("review-model"), ReviewLease)];
            if (withRepair) phases.Add(new(ProviderPhaseKind.Repair, Model("repair-model"), RepairLease));
            Resolution = new(Model("draft-model"), PrimaryLease, phases);
        }

        public static LlmModel Model(string id) => new(id, id, "test-api", "test", "https://example.com", false,
            ["text"], new(0, 0, 0, 0), 4096, 1024);

        public ValueTask Validator(ProviderExecutionOptions? execution, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public PreparedProviderInvocation BindPrimary(ProviderInvocationRun run)
            => Client.BindPreparedInvocation(Resolution, run, Context, Generation, Execution, Validator);

        public PreparedProviderInvocation BindPhase(PreparedProviderInvocation from, ProviderInvocationRun run, ProviderPhaseKind kind)
            => from.BindPhase(run, kind, Context, Generation, Execution, Validator);
    }

    private sealed class CountingLease : IProviderExecutionLease
    {
        public int DisposeCount { get; private set; }
        public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void Dispose() => DisposeCount++;
    }
}
