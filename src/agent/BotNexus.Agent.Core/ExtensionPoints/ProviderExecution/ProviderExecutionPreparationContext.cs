using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
namespace BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
/// <summary>
/// Run-local original selection, active prepared output, admitted routing inputs and bounded generation intent.
/// A non-null <paramref name="Phase"/> asks the host to bind that reserved follow-on phase of
/// <paramref name="Previous"/>'s plan instead of continuing the primary execution.
/// </summary>
public sealed record ProviderExecutionPreparationContext(LlmModel ConfiguredModel, AgentContext Context,
    GenerationOptions Generation, ProviderExecutionOptions? Execution, ProviderInvocationRun Run,
    PreparedProviderExecution? Previous, string? RoutingPrompt, bool HasImage, ProviderPhaseKind? Phase = null);
