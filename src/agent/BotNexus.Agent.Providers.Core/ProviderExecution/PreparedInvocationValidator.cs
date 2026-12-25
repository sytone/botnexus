namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Trusted host policy revalidation; it is authoritative and exceptions/cancellation propagate.</summary>
public delegate ValueTask PreparedInvocationValidator(ProviderExecutionOptions? execution, CancellationToken cancellationToken);
