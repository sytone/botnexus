using BotNexus.Agent.Providers.Core.Models;
namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Opaque per-request reference minted for a prepared run; forwarding copies preserve reference identity.</summary>
public sealed class PreparedProviderRequest
{
    internal PreparedProviderInvocation Invocation { get; }
    internal Context Context { get; }
    internal GenerationOptions Generation { get; }
    internal PreparedProviderRequest(PreparedProviderInvocation invocation, Context context, GenerationOptions generation)
    { Invocation = invocation; Context = context; Generation = generation; }
    /// <inheritdoc/>
    public override string ToString() => "Prepared provider request";
}
