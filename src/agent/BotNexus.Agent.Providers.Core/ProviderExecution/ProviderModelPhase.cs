using BotNexus.Agent.Providers.Core.Models;
namespace BotNexus.Agent.Providers.Core.ProviderExecution;

/// <summary>
/// One provider-selected follow-on phase. The lease is a non-owning view of the primary lease: the
/// primary resolution owns any shared routing state, and a phase lease must hold nothing that
/// outlives it.
/// </summary>
/// <param name="Kind">The phase this model executes.</param>
/// <param name="Model">The concrete model for the phase.</param>
/// <param name="Lease">The phase's private lease (for example a per-phase call role).</param>
public sealed record ProviderModelPhase(ProviderPhaseKind Kind, LlmModel Model, IProviderExecutionLease Lease);
