namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Terminal preparation/policy/lease denial; never an authentication-refresh or transient retry signal.</summary>
public sealed class ProviderPreparationException : InvalidOperationException
{
    /// <summary>Creates a fixed safe terminal denial without provider/private input.</summary>
    public ProviderPreparationException() : base("Provider execution is not prepared for this run and request.") { }
}
