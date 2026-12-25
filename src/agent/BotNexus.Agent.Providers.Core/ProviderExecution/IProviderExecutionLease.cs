namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Provider-owned opaque lifetime. Implementations keep credentials/tokens private and never serialize them.</summary>
public interface IProviderExecutionLease : IDisposable
{
    /// <summary>Revalidates the bound provider lifetime against fresh execution policy; denial and cancellation propagate.</summary>
    ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken);
}
