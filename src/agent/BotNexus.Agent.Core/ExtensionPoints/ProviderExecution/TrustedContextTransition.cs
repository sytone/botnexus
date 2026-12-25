using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core.ProviderExecution;
namespace BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
/// <summary>Opaque single-use trusted history transition. Only its originating live compaction boundary may consume it.</summary>
public sealed class TrustedContextTransition
{
    private readonly TrustedContextCompactionRequest _request;
    private readonly ProviderInvocationRun _run;
    private int _consumed;
    internal AgentContext Context { get; }
    internal int PriorHistoryCount { get; }
    internal TrustedContextTransition(TrustedContextCompactionRequest request, ProviderInvocationRun run, AgentContext context, int priorHistoryCount)
    { _request = request; _run = run; Context = context; PriorHistoryCount = priorHistoryCount; }
    internal void Consume(TrustedContextCompactionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(request, _request) || !_run.IsActive || Interlocked.Exchange(ref _consumed, 1) != 0)
            throw new ProviderPreparationException();
    }
}
