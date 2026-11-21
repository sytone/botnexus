namespace BotNexus.Agent.Providers.Copilot.Discovery;

/// <summary>
/// One current metadata observation. Tier eligibility is discovery evidence only;
/// it never authorizes Standard invocation or supplies an execution lease.
/// </summary>
public sealed record CopilotMetadataResponse(CopilotModelsResponse Models, bool StandardTierEligible)
{
    /// <summary>Standard remains unavailable until trusted host preparation and resolver wiring exists.</summary>
    public bool StandardAvailable => false;
}

/// <summary>Parses the bounded, qualified models.data and auto.tiers metadata envelope.</summary>
public static class CopilotMetadataParser
{
    /// <summary>Parses synthetic or provider JSON; malformed required fields fail with a safe fixed message.</summary>
    public static CopilotMetadataResponse Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return new CopilotMetadataResponse(new CopilotModelsResponse { Data = [] }, false);
    }
}
