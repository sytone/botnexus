using BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
namespace BotNexus.Agent.Core.Loop;
internal sealed class ProviderExecutionRunState(LlmModel configured) : IDisposable
{
    internal LlmModel Configured { get; } = configured;
    internal ProviderInvocationRun Run { get; } = ProviderInvocationRun.Create();
    internal PreparedProviderExecution? Previous { get; set; }
    public void Dispose() { Run.Dispose(); Previous?.Invocation?.Dispose(); }
}
