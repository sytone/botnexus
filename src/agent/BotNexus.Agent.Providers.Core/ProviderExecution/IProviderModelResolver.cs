using BotNexus.Agent.Providers.Core.Models;
namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Optional provider-owned resolution query; resolution does not grant execution permission.</summary>
public interface IProviderModelResolver
{
    /// <summary>Resolves one selected model from admitted inputs; cancellation and denial propagate.</summary>
    Task<ProviderModelResolution> ResolveAsync(ProviderModelResolutionRequest request, CancellationToken cancellationToken);
}
