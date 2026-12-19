using System.Diagnostics.CodeAnalysis;
namespace BotNexus.Agent.Providers.Core.ProviderExecution;

/// <summary>
/// Immutable ordered follow-on phases shared by every binding of one resolution. The cursor only
/// moves forward and each phase can be reserved exactly once, so stale or sibling bindings cannot
/// execute a phase twice or out of order.
/// </summary>
internal sealed class ProviderExecutionPlan
{
    private readonly ProviderModelResolution[] _phases;
    private int _next;

    private ProviderExecutionPlan(ProviderModelResolution[] phases) => _phases = phases;

    /// <summary>Every phase model in plan order, regardless of reservation progress.</summary>
    internal IReadOnlyList<Models.LlmModel> Models => Array.ConvertAll(_phases, static phase => phase.Model);

    internal static ProviderExecutionPlan Create(ProviderModelResolution primary, IReadOnlyList<ProviderModelPhase> phases)
    {
        if (phases is null || phases.Count is < 1 or > 2 || phases[0]?.Kind != ProviderPhaseKind.Review
            || (phases.Count == 2 && phases[1]?.Kind != ProviderPhaseKind.Repair))
            throw new ProviderPreparationException();
        var plan = new ProviderExecutionPlan(new ProviderModelResolution[phases.Count]);
        for (var i = 0; i < phases.Count; i++)
        {
            var phase = phases[i];
            if (phase.Model is null || phase.Lease is null || phase.Model.Provider != primary.Model.Provider
                || !string.Equals(phase.Model.BaseUrl.TrimEnd('/'), primary.Model.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                throw new ProviderPreparationException();
            plan._phases[i] = ProviderModelResolution.ForPhase(phase, plan);
        }
        return plan;
    }

    internal bool TryPeek([NotNullWhen(true)] out ProviderModelResolution? next)
    {
        var index = Volatile.Read(ref _next);
        next = index < _phases.Length ? _phases[index] : null;
        return next is not null;
    }

    /// <summary>Reserves the next phase; denial is terminal and a reservation is never returned.</summary>
    internal ProviderModelResolution Reserve(ProviderPhaseKind kind)
    {
        var index = Volatile.Read(ref _next);
        if (index >= _phases.Length || _phases[index].Phase != kind
            || Interlocked.CompareExchange(ref _next, index + 1, index) != index)
            throw new ProviderPreparationException();
        return _phases[index];
    }
}
