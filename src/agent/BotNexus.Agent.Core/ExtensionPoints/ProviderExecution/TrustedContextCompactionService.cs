using BotNexus.Agent.Core.Types;
namespace BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;
/// <summary>Stages an optional trusted durable history replacement at the live loop compaction boundary.
/// Null means no change. Cancellation and authoritative failures propagate. Hosts must not commit external state here.</summary>
/// <param name="request">The current run-bound compaction opportunity.</param>
/// <param name="cancellationToken">The live run cancellation.</param>
/// <returns>A single-use transition created by this request, or null.</returns>
public delegate Task<TrustedContextTransition?> TrustedContextCompactionService(TrustedContextCompactionRequest request, CancellationToken cancellationToken);
