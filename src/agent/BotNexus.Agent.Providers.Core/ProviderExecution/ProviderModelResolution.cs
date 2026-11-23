using BotNexus.Agent.Providers.Core.Models;
namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Concrete resolution plus private lease. Leased output is not executable until trusted host binding.</summary>
public sealed class ProviderModelResolution
{
    /// <summary>Concrete immutable model descriptor; leased origin survives record copies.</summary>
    public LlmModel Model { get; private set; }
    internal IProviderExecutionLease? Lease { get; }
    internal object Origin { get; private set; } = new();
    internal void MarkDynamic() { Model = Model with { PreparedOrigin = Origin }; }
    /// <summary>Creates provider resolution; a non-null lease marks concrete output as requiring prepared invocation.</summary>
    public ProviderModelResolution(LlmModel model, IProviderExecutionLease? lease = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        Lease = lease;
        Model = lease is null ? model : model with { PreparedOrigin = Origin };
    }
    /// <inheritdoc/>
    public override string ToString() => "Provider model resolution";
}
