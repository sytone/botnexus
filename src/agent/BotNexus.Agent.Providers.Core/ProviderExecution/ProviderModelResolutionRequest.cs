using BotNexus.Agent.Providers.Core.Models;
namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Current admitted provider input, semantic intent and fresh execution policy; no host prompt loading.</summary>
public sealed record ProviderModelResolutionRequest(LlmModel SelectedModel, Context Context, GenerationOptions Generation, ProviderExecutionOptions? Execution);
