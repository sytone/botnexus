namespace BotNexus.Agent.Providers.Core.ProviderExecution;

/// <summary>Transient provider-routing or preparation failure that may clear after bounded retry.</summary>
public sealed class ProviderTransientPreparationException : Exception
{
    public ProviderTransientPreparationException(string? detail = null)
        : base(detail ?? "Provider execution preparation is temporarily unavailable.") { }
}
