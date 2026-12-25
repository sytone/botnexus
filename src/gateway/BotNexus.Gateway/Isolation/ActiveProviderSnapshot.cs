using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Models;

namespace BotNexus.Gateway.Isolation;

/// <summary>One immutable host projection shared by dynamic model diagnostics and compaction.</summary>
internal sealed record ActiveProviderSnapshot(LlmModel Model, EffectiveExecutionSettings Settings,
    ProviderCapabilities Capabilities, string BasePrompt, string Prompt, ContextBudgetDiagnostics Budget);

/// <summary>Handle-owned publication fence; owned prompt identity survives between user runs.</summary>
internal sealed class ActiveProviderSnapshotState(string initialPrompt, string initialSuffix) : IDisposable
{
    private readonly object _gate = new();
    private bool _disposed;
    private ProviderInvocationRun? _run;
    private ActiveProviderSnapshot? _current;
    private string _ownedPrompt = initialPrompt;
    private string _ownedSuffix = initialSuffix;

    internal ActiveProviderSnapshot? Current { get { lock (_gate) return _current; } }

    internal void Clear()
    {
        lock (_gate) { _current = null; _run = null; }
    }

    internal string Begin(ProviderInvocationRun run, string? prompt)
    {
        lock (_gate)
        {
            _current = null;
            if (_disposed || !run.IsActive || prompt != _ownedPrompt) throw new ProviderPreparationException();
            _run = run;
            return _ownedSuffix;
        }
    }

    internal BotNexus.Agent.Core.ExtensionPoints.ProviderExecution.IPreparedExecutionPublication Stage(
        ProviderInvocationRun run, ActiveProviderSnapshot snapshot, string suffix)
        => new Publication(this, run, snapshot, suffix);

    private sealed class Publication(ActiveProviderSnapshotState owner, ProviderInvocationRun run,
        ActiveProviderSnapshot snapshot, string suffix)
        : BotNexus.Agent.Core.ExtensionPoints.ProviderExecution.IPreparedExecutionPublication
    {
        private readonly string _priorPrompt = owner._ownedPrompt;
        private readonly string _priorSuffix = owner._ownedSuffix;
        public void Accept(CancellationToken cancellationToken) => owner.Publish(run, snapshot, suffix, cancellationToken);
        public void Reject()
        {
            lock (owner._gate)
            {
                if (!ReferenceEquals(owner._run, run)) return;
                if (ReferenceEquals(owner._current, snapshot))
                {
                    owner._ownedPrompt = _priorPrompt;
                    owner._ownedSuffix = _priorSuffix;
                }
                owner._current = null;
            }
        }
    }

    private void Publish(ProviderInvocationRun run, ActiveProviderSnapshot snapshot, string suffix, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || !run.IsActive || !ReferenceEquals(_run, run)) throw new ProviderPreparationException();
            _ownedPrompt = snapshot.Prompt;
            _ownedSuffix = suffix;
            _current = snapshot;
        }
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; _current = null; _run = null; }
    }
}
