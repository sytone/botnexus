using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core.ProviderExecution;
namespace BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
/// <summary>A trusted host compaction opportunity. Only this live boundary can mint its transition.</summary>
public sealed class TrustedContextCompactionRequest
{
    private readonly ProviderInvocationRun _run;
    private readonly AgentMessage[] _current;
    /// <summary>The accepted live context before compaction; collections are snapshots, not mutable agent state.</summary>
    public AgentContext Context { get; }
    /// <summary>The number of protected prior-history messages, excluding this run's admitted messages.</summary>
    public int PriorHistoryCount { get; }
    internal TrustedContextCompactionRequest(ProviderInvocationRun run, AgentContext context, int priorHistoryCount)
    {
        _run = run;
        Context = context with { Messages = Array.AsReadOnly(context.Messages.ToArray()), Tools = Array.AsReadOnly(context.Tools.ToArray()) };
        PriorHistoryCount = priorHistoryCount;
        _current = context.Messages.Skip(priorHistoryCount).ToArray();
    }
    /// <summary>Stages the exact replacement prior history and base prompt/tools. Core retains the current run tail once.
    /// This does not publish state, authorize inference or bypass preparation validation.</summary>
    /// <param name="replacementHistory">The new prior history, prompt and tools; must not include the current run tail.</param>
    /// <returns>A single-use result valid only for this opportunity and admitted run.</returns>
    public TrustedContextTransition Stage(AgentContext replacementHistory)
    {
        ArgumentNullException.ThrowIfNull(replacementHistory);
        return new TrustedContextTransition(this, _run, replacementHistory with
        { Messages = Array.AsReadOnly(replacementHistory.Messages.Concat(_current).ToArray()), Tools = Array.AsReadOnly(replacementHistory.Tools.ToArray()) }, replacementHistory.Messages.Count);
    }
}
