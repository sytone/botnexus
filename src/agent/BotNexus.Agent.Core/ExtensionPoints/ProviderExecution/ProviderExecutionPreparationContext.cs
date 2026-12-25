using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
namespace BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
/// <summary>Run-local original selection, active prepared output, admitted routing inputs and bounded generation intent.</summary>
public sealed record ProviderExecutionPreparationContext(LlmModel ConfiguredModel, AgentContext Context,
    GenerationOptions Generation, ProviderExecutionOptions? Execution, ProviderInvocationRun Run,
    PreparedProviderExecution? Previous, string? RoutingPrompt, bool HasImage);
