namespace BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
/// <summary>Authoritative trusted host resolve-authorize-prepare operation. Null configuration preserves static behavior.</summary>
public delegate Task<PreparedProviderExecution> ProviderExecutionPreparer(ProviderExecutionPreparationContext context, CancellationToken cancellationToken);
