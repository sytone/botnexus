using BotNexus.Agent.Providers.Core.Models;
namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Optional provider-owned resolution query; resolution does not grant execution permission.</summary>
public interface IProviderModelResolver
{
    /// <summary>Resolves one selected model from admitted inputs; cancellation and denial propagate.</summary>
    Task<ProviderModelResolution> ResolveAsync(ProviderModelResolutionRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Reports whether <paramref name="concrete"/> is a model this resolver may hand inference to. The host
    /// re-checks every resolved model against this predicate before streaming, so a resolver must admit only
    /// wire APIs it owns and must reject its own synthetic selection API. Called on each preparation, so
    /// implementations must be allocation-free.
    /// </summary>
    bool AdmitsConcrete(LlmModel concrete);
}
