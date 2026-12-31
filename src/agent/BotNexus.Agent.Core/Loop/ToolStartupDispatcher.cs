using BotNexus.Agent.Core.Types;

namespace BotNexus.Agent.Core.Loop;

internal sealed class ToolStartupDispatcher(int maxConcurrentStartups)
{
    private static readonly SemaphoreSlim GlobalAdmission = new(16, 16);
    private static readonly TimeSpan AdmissionTimeout = TimeSpan.FromSeconds(1);
    private readonly SemaphoreSlim _admission = new(maxConcurrentStartups, maxConcurrentStartups);

    internal async Task<AgentToolResult> RunAsync(Func<Task<AgentToolResult>> execute, CancellationToken cancellationToken)
    {
        if (!await _admission.WaitAsync(AdmissionTimeout, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Tool startup capacity is exhausted for this agent; the tool did not start.");
        Task<AgentToolResult> execution;
        var globalAdmissionHeld = false;
        try
        {
            if (!await GlobalAdmission.WaitAsync(AdmissionTimeout, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("Process tool startup capacity is exhausted; the tool did not start.");
            globalAdmissionHeld = true;
            // Only the synchronous prefix needs a dedicated worker. Abandoning the caller
            // must not release its admission, while an asynchronous human wait must not retain it.
            execution = await Task.Factory.StartNew(
                execute, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                .ConfigureAwait(false);
        }
        finally
        {
            if (globalAdmissionHeld)
                GlobalAdmission.Release();
            _admission.Release();
        }

        return await execution.ConfigureAwait(false);
    }
}
