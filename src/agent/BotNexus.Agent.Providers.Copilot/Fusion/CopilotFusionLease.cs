using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.ProviderExecution;

namespace BotNexus.Agent.Providers.Copilot.Fusion;

/// <summary>
/// The routing session minted by one Copilot <c>/auto</c> or <c>/model/fusion</c> call. Copilot bills
/// and attributes the concrete inference to Fusion only when the same session token accompanies every
/// request of the run, so the token lives exactly as long as the prepared run and never past its
/// stated expiry. Hydrafusion plans also name the role of the step being executed.
/// </summary>
internal sealed class CopilotFusionLease(string sessionToken, DateTimeOffset expiresAt, TimeProvider time, string? callRole = null)
    : IProviderExecutionLease
{
    private int _disposed;
    private readonly CancellationTokenSource _ended = new();

    /// <summary>Signals pending transport work when this lifetime ends.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public CancellationToken Ended => _ended.Token;

    /// <summary>The hydrafusion plan-step role sent with each request, or null for Standard routing.</summary>
    public string? CallRole { get; } = callRole;

    public CancellationTokenSource CreateDeadline()
    {
        var remaining = expiresAt - time.GetUtcNow();
        if (remaining <= TimeSpan.Zero || remaining.TotalMilliseconds > uint.MaxValue - 1)
            throw new ProviderPreparationException();
        return new CancellationTokenSource(remaining, time);
    }

    public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetSessionToken(out _))
            throw new ProviderPreparationException();
        return ValueTask.CompletedTask;
    }

    /// <summary>Returns the routing token while the lease is live and unexpired.</summary>
    public bool TryGetSessionToken(out string token)
    {
        token = Volatile.Read(ref _disposed) == 0 && time.GetUtcNow() < expiresAt ? sessionToken : string.Empty;
        return token.Length > 0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            _ended.Cancel(throwOnFirstException: false);
        }
        catch (AggregateException)
        {
            // All callbacks have run. A transport callback must not interrupt sibling cleanup
            // or expose its exception details through run disposal.
        }
    }

    // The token is a bearer-style routing credential; it must never reach logs via ToString.
    public override string ToString() => "Copilot Fusion lease";
}
