using BotNexus.Agent.Core.Types;

namespace BotNexus.Agent.Core.Loop;

internal sealed class ToolStartupDispatcher(int maxConcurrentStartups)
{
    internal static ToolStartupDispatcher Shared { get; } = new(16);
    private readonly SemaphoreSlim _admission = new(maxConcurrentStartups, maxConcurrentStartups);

    internal async Task<AgentToolResult> RunAsync(Func<Task<AgentToolResult>> execute, CancellationToken cancellationToken)
    {
        await _admission.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<AgentToolResult> execution;
        try
        {
            // Only the synchronous prefix needs a dedicated worker. Abandoning the caller
            // must not release its admission, while an asynchronous human wait must not retain it.
            execution = await Task.Factory.StartNew(
                execute, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                .ConfigureAwait(false);
        }
        finally
        {
            _admission.Release();
        }

        return await execution.ConfigureAwait(false);
    }
}
