using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.ProviderExecution;

namespace BotNexus.Agent.Providers.Copilot.Fusion;

/// <summary>
/// The routing session minted by one Copilot <c>/auto</c> call. Copilot bills and attributes the
/// concrete inference to Fusion only when the same session token accompanies every request of the
/// run, so the token lives exactly as long as the prepared run and never past its stated expiry.
/// </summary>
internal sealed class CopilotFusionLease(string sessionToken, DateTimeOffset expiresAt, TimeProvider time) : IProviderExecutionLease
{
    private int _disposed;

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

    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

    // The token is a bearer-style routing credential; it must never reach logs via ToString.
    public override string ToString() => "Copilot Fusion lease";
}
