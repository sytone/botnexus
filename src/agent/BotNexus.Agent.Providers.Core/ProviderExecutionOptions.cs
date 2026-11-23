using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Core;

/// <summary>Provider-owned policy for credentials, wire setup, and transport execution.</summary>
public record class ProviderExecutionOptions
{
    /// <summary>Fresh host-selected non-secret account attribution; null only for unbound ordinary static calls.</summary>
    public ProviderExecution.ProviderAccountIdentity? AccountIdentity { get; init; }
    /// <summary>Opaque trusted prepared binding; null for ordinary static execution.</summary>
    public ProviderExecution.PreparedProviderInvocation? PreparedInvocation { get; init; }
    /// <summary>Opaque per-request reference paired with the binding; copied by forwarding only.</summary>
    public ProviderExecution.PreparedProviderRequest? PreparedRequest { get; init; }
    /// <summary>Credential supplied to the provider; null permits provider ambient resolution.</summary>
    public string? ApiKey { get; init; }
    /// <summary>Wire transport selected for the provider.</summary>
    public Transport Transport { get; init; } = Transport.Sse;
    /// <summary>Additional provider request headers.</summary>
    public Dictionary<string, string>? Headers { get; init; }
    /// <summary>Provider payload customization hook.</summary>
    public Func<object, LlmModel, Task<object?>>? OnPayload { get; init; }
    /// <summary>Provider-specific execution metadata.</summary>
    public Dictionary<string, object>? Metadata { get; init; }
    /// <summary>Maximum provider-internal retry delay in milliseconds.</summary>
    public int MaxRetryDelayMs { get; init; } = 60_000;
    /// <summary>First-token setup timeout in milliseconds; zero disables it.</summary>
    public int StreamSetupTimeoutMs { get; init; }
    /// <summary>Maximum idle interval between response-body reads; null uses provider defaults.</summary>
    public int? StreamIdleTimeoutMs { get; init; }
}
