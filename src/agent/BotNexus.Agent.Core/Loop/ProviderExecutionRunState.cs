using BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
namespace BotNexus.Agent.Core.Loop;
internal sealed class ProviderExecutionRunState(LlmModel configured) : IDisposable
{
    internal LlmModel Configured { get; } = configured;
    internal ProviderInvocationRun Run { get; } = ProviderInvocationRun.Create();
    internal PreparedProviderExecution? Previous { get; set; }
    internal ProviderPhaseKind? PendingPhase { get; set; }
    private IReadOnlyList<BotNexus.Agent.Core.Types.AgentMessage> _priorHistory = [];
    internal int PriorHistoryCount => _priorHistory.Count;
    internal void SetPriorHistory(IReadOnlyList<BotNexus.Agent.Core.Types.AgentMessage> messages) => _priorHistory = messages.ToArray();
    internal void CommitTransition(int priorHistoryCount, IReadOnlyList<BotNexus.Agent.Core.Types.AgentMessage> messages)
    {
        if (!Run.IsActive || priorHistoryCount != messages.Count)
            throw new ProviderPreparationException();
        _priorHistory = messages.ToArray();
    }
    internal void ValidatePriorHistory(IReadOnlyList<BotNexus.Agent.Core.Types.AgentMessage> messages)
    {
        if (messages.Count < _priorHistory.Count || !_priorHistory.SequenceEqual(messages.Take(_priorHistory.Count)))
            throw new ProviderPreparationException();
    }
    public void Dispose() { Run.Dispose(); Previous?.Invocation?.Dispose(); }
}
