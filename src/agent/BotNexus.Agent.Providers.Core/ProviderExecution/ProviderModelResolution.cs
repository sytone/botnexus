using BotNexus.Agent.Providers.Core.Models;
namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Concrete resolution plus private lease. Leased output is not executable until trusted host binding.</summary>
public sealed class ProviderModelResolution : IDisposable
{
    /// <summary>Concrete immutable model descriptor; leased origin survives record copies.</summary>
    public LlmModel Model { get; private set; }
    internal IProviderExecutionLease? Lease { get; }
    private readonly object _ownershipGate = new();
    private ProviderInvocationRun? _owner;
    private ProviderAccountIdentity? _account;
    private bool _ended;

    internal bool IsBoundTo(ProviderAccountIdentity account)
    {
        lock (_ownershipGate)
            return !_ended && _account is not null && _account.Matches(account);
    }

    internal void Claim(ProviderInvocationRun run, ProviderAccountIdentity account, ProviderAccountIdentity? predecessor)
    {
        lock (_ownershipGate)
        {
            if (_ended || (Model.PreparedOrigin is not null && !ReferenceEquals(Model.PreparedOrigin, Origin))
                || (_owner is not null && (!ReferenceEquals(_owner, run) || _account is null
                    || (predecessor is not null && !_account.Matches(predecessor))
                    || (!_account.Matches(account) && (predecessor is null || !account.IsRefreshOf(_account))))))
                throw new ProviderPreparationException();
            _owner = run;
            _account = account;
        }
    }

    /// <summary>Releases an unbound lease. After binding, only the owning run can release it.</summary>
    public void Dispose() => AbandonIfUnowned();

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
    /// <inheritdoc/>
    public override string ToString() => "Provider model resolution";
}
