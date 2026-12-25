using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
namespace BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
/// <summary>Concrete host-prepared context and bounded intent. Optional opaque invocation is mandatory for leased origin.</summary>
public sealed record PreparedProviderExecution(LlmModel Model, AgentContext Context, GenerationOptions Generation,
    ProviderExecutionOptions? Execution, PreparedProviderInvocation? Invocation = null)
{
    /// <summary>Optional staged host publication. Core accepts after returned history/context/bounds validation; rejects on failure. Not diagnostic isolation.</summary>
    public IPreparedExecutionPublication? Publication { get; init; }
}
