namespace BotNexus.Agent.Providers.Core.ProviderExecution;

/// <summary>A host-coordinated follow-on phase of a provider execution plan.</summary>
public enum ProviderPhaseKind
{
    /// <summary>A tool-free review of the settled primary answer.</summary>
    Review,

    /// <summary>A tool-enabled repair continuation after a review asked for changes.</summary>
    Repair
}
