using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Core.Tests;

public sealed class PreparedInvocationLifetimeTests
{
    [Fact]
    public async Task Bind_PredecessorDisposed_SuccessorKeepsSameAnchorAndExactIntent()
    {
        var fixture = new Fixture();
        using var run = ProviderInvocationRun.Create();
        using var first = fixture.Bind(run, fixture.First);
        var firstRequest = first.CreateRequest(fixture.First, fixture.Generation);
        using var second = fixture.Bind(run, fixture.Second);
        var secondRequest = second.CreateRequest(fixture.Second, fixture.Generation);
        first.Dispose();

        fixture.Lease.DisposeCount.ShouldBe(0);
        await Should.ThrowAsync<ProviderPreparationException>(async () =>
            await first.ValidateAsync(fixture.Resolution.Model, fixture.First, fixture.Generation, fixture.Execution, firstRequest, default));
        await second.ValidateAsync(fixture.Resolution.Model, fixture.Second, fixture.Generation, fixture.Execution, secondRequest, default);
        fixture.ValidatorCalls.ShouldBe(1);
        fixture.Lease.ValidationCount.ShouldBe(1);
        Should.Throw<ProviderPreparationException>(() => second.CreateRequest(fixture.First, fixture.Generation));
        await Should.ThrowAsync<ProviderPreparationException>(async () =>
            await second.ValidateAsync(fixture.Resolution.Model, fixture.Second, fixture.Generation, fixture.Execution, firstRequest, default));
        await Should.ThrowAsync<ProviderPreparationException>(async () =>
            await second.ValidateAsync(fixture.Resolution.Model with { Id = "different" }, fixture.Second, fixture.Generation, fixture.Execution, secondRequest, default));
        run.Dispose();
        await Should.ThrowAsync<ProviderPreparationException>(async () =>
            await second.ValidateAsync(fixture.Resolution.Model, fixture.Second, fixture.Generation, fixture.Execution, secondRequest, default));
        first.BelongsTo(run).ShouldBeFalse();
        second.BelongsTo(run).ShouldBeFalse();
        fixture.Lease.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task BindSuccessor_TrustedTransition_RebindsPromptWithinLiveRunOnly()
    {
        var fixture = new Fixture();
        using var run = ProviderInvocationRun.Create();
        using var predecessor = fixture.Bind(run, fixture.First);
        using var successor = predecessor.BindSuccessor(run, fixture.Second, fixture.Generation,
            fixture.Execution, fixture.Validator);

        await fixture.Validate(successor, fixture.Second);
        Should.Throw<ProviderPreparationException>(() => successor.CreateRequest(fixture.First, fixture.Generation));
        using var other = ProviderInvocationRun.Create();
        Should.Throw<ProviderPreparationException>(() => predecessor.BindSuccessor(
            other, fixture.Second, fixture.Generation, fixture.Execution, fixture.Validator));

        predecessor.Dispose();
        Should.Throw<ProviderPreparationException>(() => predecessor.BindSuccessor(
            run, fixture.Second, fixture.Generation, fixture.Execution, fixture.Validator));
        fixture.Lease.DisposeCount.ShouldBe(0);
    }

    [Fact]
    public void Dispose_RunWithTwoBindings_ReleasesLeaseOnceAndIsIdempotent()
    {
        var fixture = new Fixture();
        var run = ProviderInvocationRun.Create();
        var first = fixture.Bind(run, fixture.First);
        var second = fixture.Bind(run, fixture.Second);
        run.Dispose();
        run.Dispose();
        first.Dispose();
        second.Dispose();
        fixture.Lease.DisposeCount.ShouldBe(1);
        Should.Throw<ProviderPreparationException>(() => first.CreateRequest(fixture.First, fixture.Generation));
        Should.Throw<ProviderPreparationException>(() => second.CreateRequest(fixture.Second, fixture.Generation));
    }

    [Fact]
    public async Task Bind_AlreadyOwnedAnchor_RejectsOtherRunWithoutInvalidatingOwner()
    {
        var fixture = new Fixture();
        using var owner = ProviderInvocationRun.Create();
        using var other = ProviderInvocationRun.Create();
        using var first = fixture.Bind(owner, fixture.First);
        Should.Throw<ProviderPreparationException>(() => fixture.Bind(other, fixture.Second));
        other.Dispose();
        fixture.Lease.DisposeCount.ShouldBe(0);
        await fixture.Validate(first, fixture.First);
    }

    [Fact]
    public void Bind_EndedAnchor_CannotReviveInSameOrDifferentRun()
    {
        var fixture = new Fixture();
        using var ended = ProviderInvocationRun.Create();
        using var first = fixture.Bind(ended, fixture.First);
        ended.Dispose();
        using var next = ProviderInvocationRun.Create();
        Should.Throw<ProviderPreparationException>(() => fixture.Bind(ended, fixture.Second));
        Should.Throw<ProviderPreparationException>(() => fixture.Bind(next, fixture.Second));
        fixture.Lease.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public void Bind_DisposedRunWithFreshResolution_ReleasesUnownedLeaseOnce()
    {
        var fixture = new Fixture();
        using var run = ProviderInvocationRun.Create();
        run.Dispose();
        Should.Throw<ProviderPreparationException>(() => fixture.Bind(run, fixture.First));
        Should.Throw<ProviderPreparationException>(() => fixture.Bind(run, fixture.First));
        fixture.Lease.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public void Bind_InvalidInitialIntent_ReleasesAndCannotReuseResolution()
    {
        var fixture = new Fixture();
        using var run = ProviderInvocationRun.Create();
        Should.Throw<ProviderPreparationException>(() => fixture.Bind(run, fixture.First, fixture.Generation with { MaxTokens = 2048 }));
        fixture.Lease.DisposeCount.ShouldBe(1);
        Should.Throw<ProviderPreparationException>(() => fixture.Bind(run, fixture.First));
    }

    [Fact]
    public void Bind_CancelledInitialIntent_ReleasesUnownedLease()
    {
        var fixture = new Fixture();
        using var run = ProviderInvocationRun.Create();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Should.Throw<ProviderPreparationException>(() => fixture.Bind(run, fixture.First,
            fixture.Generation with { CancellationToken = cancellation.Token }));
        fixture.Lease.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task Bind_InvalidSuccessor_DoesNotReleaseOwnersLease()
    {
        var fixture = new Fixture();
        using var run = ProviderInvocationRun.Create();
        using var first = fixture.Bind(run, fixture.First);
        Should.Throw<ProviderPreparationException>(() => fixture.Bind(run, fixture.Second, fixture.Generation with { MaxTokens = 2048 }));
        fixture.Lease.DisposeCount.ShouldBe(0);
        await fixture.Validate(first, fixture.First);
    }

    [Fact]
    public async Task Bind_SuccessorWithDifferentSupplier_RejectsWithoutLosingOwner()
    {
        var fixture = new Fixture();
        using var run = ProviderInvocationRun.Create();
        using var first = fixture.Bind(run, fixture.First);
        var changed = fixture.Execution with { AccountIdentity = new("test", new object(), "g1", "https://example.com", "test-mode") };
        Should.Throw<ProviderPreparationException>(() => fixture.Client.BindPreparedInvocation(
            fixture.Resolution, run, fixture.Second, fixture.Generation, changed, fixture.Validator));
        await fixture.Validate(first, fixture.First);
        fixture.Lease.DisposeCount.ShouldBe(0);
    }

    [Fact]
    public async Task Validate_DisposeRunWhileHostValidatorPaused_DeniesAndReleasesOnce()
    {
        var fixture = new Fixture();
        using var run = ProviderInvocationRun.Create();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var binding = fixture.Client.BindPreparedInvocation(fixture.Resolution, run, fixture.First,
            fixture.Generation, fixture.Execution, async (_, _) => { entered.SetResult(); await release.Task; });
        var request = binding.CreateRequest(fixture.First, fixture.Generation);
        var validation = binding.ValidateAsync(fixture.Resolution.Model, fixture.First, fixture.Generation, fixture.Execution, request, default).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        run.Dispose();
        release.SetResult();
        await Should.ThrowAsync<ProviderPreparationException>(() => validation);
        fixture.Lease.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task Validate_CancelWhileHostValidatorPaused_DeniesWithoutEndingOtherBinding()
    {
        var fixture = new Fixture();
        using var run = ProviderInvocationRun.Create();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var binding = fixture.Client.BindPreparedInvocation(fixture.Resolution, run, fixture.First,
            fixture.Generation, fixture.Execution, async (_, _) => { entered.SetResult(); await release.Task; });
        using var successor = fixture.Bind(run, fixture.Second);
        var request = binding.CreateRequest(fixture.First, fixture.Generation);
        var validation = binding.ValidateAsync(fixture.Resolution.Model, fixture.First, fixture.Generation, fixture.Execution, request, cancellation.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        release.SetResult();
        await Should.ThrowAsync<OperationCanceledException>(() => validation);
        binding.Dispose();
        await fixture.Validate(successor, fixture.Second);
        fixture.Lease.DisposeCount.ShouldBe(0);
    }

    [Fact]
    public async Task Bind_CopiedDynamicDescriptor_CannotSubstituteNewResolutionOrigin()
    {
        var fixture = new Fixture();
        using var run = ProviderInvocationRun.Create();
        using var first = fixture.Bind(run, fixture.First);
        Should.Throw<ProviderPreparationException>(() => new ProviderModelResolution(fixture.Resolution.Model with { }));
        Should.Throw<ProviderPreparationException>(() => new ProviderModelResolution(fixture.Resolution.Model with { }, fixture.Lease));
        fixture.Lease.DisposeCount.ShouldBe(0);
        await fixture.Validate(first, fixture.First);
    }

    [Fact]
    public async Task Bind_StaticNullLease_PreservesPreparedCompatibility()
    {
        var fixture = new Fixture(leased: false);
        using var run = ProviderInvocationRun.Create();
        using var first = fixture.Bind(run, fixture.First);
        using var second = fixture.Bind(run, fixture.Second);
        first.Dispose();
        await fixture.Validate(second, fixture.Second);
        fixture.Lease.DisposeCount.ShouldBe(0);
        fixture.ValidatorCalls.ShouldBe(1);
    }

    [Fact]
    public void TryGetLease_ExposesTypedLeaseOnlyWhileBindingAndRunAreLive()
    {
        var fixture = new Fixture();
        var run = ProviderInvocationRun.Create();
        var binding = fixture.Bind(run, fixture.First);

        binding.TryGetLease<CountingLease>(out var lease).ShouldBeTrue();
        lease.ShouldBeSameAs(fixture.Lease);
        binding.TryGetLease<OtherLease>(out var other).ShouldBeFalse();
        other.ShouldBeNull();

        binding.Dispose();
        binding.TryGetLease<CountingLease>(out _).ShouldBeFalse();
        var successor = fixture.Bind(run, fixture.Second);
        run.Dispose();
        successor.TryGetLease<CountingLease>(out _).ShouldBeFalse();
    }

    [Fact]
    public void TryGetLease_StaticNullLease_ReturnsFalse()
    {
        var fixture = new Fixture(leased: false);
        using var run = ProviderInvocationRun.Create();
        using var binding = fixture.Bind(run, fixture.First);
        binding.TryGetLease<CountingLease>(out var lease).ShouldBeFalse();
        lease.ShouldBeNull();
    }

    [Fact]
    public void GetLiveLease_RejectsEndedBindingAndRunWithoutChangingOtherLeaseTypes()
    {
        var fixture = new Fixture();
        using var run = ProviderInvocationRun.Create();
        using var binding = fixture.Bind(run, fixture.First);
        binding.GetLiveLease<CountingLease>().ShouldBeSameAs(fixture.Lease);
        binding.GetLiveLease<OtherLease>().ShouldBeNull();

        binding.Dispose();
        Should.Throw<ProviderPreparationException>(() => binding.GetLiveLease<OtherLease>());
        using var successor = fixture.Bind(run, fixture.Second);
        run.Dispose();
        Should.Throw<ProviderPreparationException>(() => successor.GetLiveLease<CountingLease>());
    }

    private sealed class Fixture
    {
        public LlmClient Client { get; } = new(new ApiProviderRegistry(), new ModelRegistry());
        public CountingLease Lease { get; } = new();
        public ProviderModelResolution Resolution { get; }
        public Context First { get; } = new("host-approved-first", []);
        public Context Second { get; } = new("host-approved-summary", []);
        public GenerationOptions Generation { get; } = new() { MaxTokens = 512, ContextWindow = 4096 };
        public ProviderExecutionOptions Execution { get; } = new()
        {
            AccountIdentity = new("test", new object(), "g1", "https://example.com", "test-mode")
        };
        public int ValidatorCalls { get; private set; }
        public Fixture(bool leased = true) => Resolution = new(new LlmModel("test-model", "Test", "test-api", "test",
            "https://example.com", false, ["text"], new(0, 0, 0, 0), 4096, 1024), leased ? Lease : null);
        public ValueTask Validator(ProviderExecutionOptions? execution, CancellationToken cancellationToken)
        {
            ValidatorCalls++;
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }
        public PreparedProviderInvocation Bind(ProviderInvocationRun run, Context context, GenerationOptions? generation = null)
            => Client.BindPreparedInvocation(Resolution, run, context, generation ?? Generation, Execution, Validator);
        public ValueTask Validate(PreparedProviderInvocation binding, Context context)
            => binding.ValidateAsync(Resolution.Model, context, Generation, Execution, binding.CreateRequest(context, Generation), default);
    }

    private sealed class CountingLease : IProviderExecutionLease
    {
        public int DisposeCount { get; private set; }
        public int ValidationCount { get; private set; }
        public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DisposeCount != 0) throw new ProviderPreparationException();
            ValidationCount++;
            return ValueTask.CompletedTask;
        }
        public void Dispose() => DisposeCount++;
    }

    private sealed class OtherLease : IProviderExecutionLease
    {
        public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void Dispose() { }
    }
}
