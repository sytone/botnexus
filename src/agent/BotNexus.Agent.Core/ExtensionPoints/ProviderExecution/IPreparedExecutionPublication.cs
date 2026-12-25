namespace BotNexus.Agent.Core.ExtensionPoints.ProviderExecution;

/// <summary>Optional run-owned host publication staged by preparation. Core accepts only after validating returned context and bounds.</summary>
/// <remarks>Accept is authoritative and may throw or propagate cancellation. Reject must release only this preparation's staged resources and must not throw. Null publication preserves legacy behavior.</remarks>
public interface IPreparedExecutionPublication
{
    /// <summary>Commits the validated preparation's host projection. Cancellation must prevent publication.</summary>
    void Accept(CancellationToken cancellationToken);

    /// <summary>Discards this preparation after failure without changing any later run's state.</summary>
    void Reject();
}
