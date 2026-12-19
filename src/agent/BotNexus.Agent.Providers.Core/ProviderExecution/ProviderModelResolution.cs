using BotNexus.Agent.Providers.Core.Models;
namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Concrete resolution plus private lease. Leased output is not executable until trusted host binding.</summary>
public sealed class ProviderModelResolution
{
    /// <summary>Concrete immutable model descriptor; leased origin survives record copies.</summary>
    public LlmModel Model { get; private set; }
    internal IProviderExecutionLease? Lease { get; }
    private readonly object _ownershipGate = new();
    private ProviderInvocationRun? _owner;
    private ProviderAccountIdentity? _account;
    private bool _ended;

    internal void Claim(ProviderInvocationRun run, ProviderAccountIdentity account)
    {
        lock (_ownershipGate)
        {
            if (_ended || (Model.PreparedOrigin is not null && !ReferenceEquals(Model.PreparedOrigin, Origin))
                || (_owner is not null && (!ReferenceEquals(_owner, run) || _account is null || !_account.Matches(account))))
                throw new ProviderPreparationException();
            _owner = run;
            _account = account;
        }
    }

    internal void AbandonIfUnowned() => End(null);

    internal void End(ProviderInvocationRun? owner)
    {
        lock (_ownershipGate)
        {
            if (_ended || !ReferenceEquals(_owner, owner)) return;
            _ended = true;
        }
        Lease?.Dispose();
    }
    internal object Origin { get; private set; } = new();
    internal void MarkDynamic() { Model = Model with { PreparedOrigin = Origin }; }

    /// <summary>Follow-on phases shared by the primary and every phase resolution; null for a single-model resolution.</summary>
    internal ProviderExecutionPlan? Plan { get; }

    /// <summary>
    /// Models of every follow-on phase in plan order (empty for a single-model resolution), so the
    /// host can authorize the whole plan before any inference runs.
    /// </summary>
    public IReadOnlyList<LlmModel> PhaseModels => Plan?.Models ?? [];

    /// <summary>The phase this resolution executes; null for the primary execution.</summary>
    internal ProviderPhaseKind? Phase { get; }

    /// <summary>Creates provider resolution; a non-null lease marks concrete output as requiring prepared invocation.</summary>
    public ProviderModelResolution(LlmModel model, IProviderExecutionLease? lease = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        // A dynamic descriptor already belongs to its original resolution. Wrapping a
        // record copy must not replace that origin or take ownership of its lease.
        if (model.PreparedOrigin is not null) throw new ProviderPreparationException();
        Lease = lease;
        Model = lease is null ? model : model with { PreparedOrigin = Origin };
    }

    /// <summary>
    /// Creates a leased primary resolution with ordered host-coordinated follow-on phases
    /// (a review, optionally followed by a repair). Each phase is executed only when the host
    /// reserves it, at most once and in order, on the same run and account as the primary.
    /// </summary>
    public ProviderModelResolution(LlmModel model, IProviderExecutionLease lease, IReadOnlyList<ProviderModelPhase> phases)
        : this(model, lease ?? throw new ProviderPreparationException())
    {
        Plan = ProviderExecutionPlan.Create(this, phases);
    }

    private ProviderModelResolution(ProviderModelPhase phase, ProviderExecutionPlan plan)
        : this(phase.Model, phase.Lease)
    {
        Plan = plan;
        Phase = phase.Kind;
    }

    internal static ProviderModelResolution ForPhase(ProviderModelPhase phase, ProviderExecutionPlan plan) => new(phase, plan);
    /// <inheritdoc/>
    public override string ToString() => "Provider model resolution";
}
