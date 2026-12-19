using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.ProviderExecution;

namespace BotNexus.Agent.Providers.Copilot.Fusion;

/// <summary>
/// The routing session minted by one Copilot <c>/auto</c> or <c>/model/fusion</c> call. Copilot bills
/// and attributes the concrete inference to Fusion only when the same session token accompanies every
/// request of the run, so the token lives exactly as long as the prepared run and never past its
/// stated expiry. Hydrafusion plans also name the role of the step being executed.
/// </summary>
internal sealed class CopilotFusionLease : IProviderExecutionLease
{
    private readonly string _sessionToken;
    private readonly DateTimeOffset _expiresAt;
    private readonly TimeProvider _time;
    private readonly CopilotFusionLease? _owner;
    private int _disposed;

    public CopilotFusionLease(string sessionToken, DateTimeOffset expiresAt, TimeProvider time, string? callRole = null)
    {
        _sessionToken = sessionToken;
        _expiresAt = expiresAt;
        _time = time;
        CallRole = callRole;
    }

    private CopilotFusionLease(CopilotFusionLease owner, string callRole)
        : this(string.Empty, owner._expiresAt, owner._time, callRole) => _owner = owner;

    /// <summary>The hydrafusion plan-step role sent with each request, or null for Standard routing.</summary>
    public string? CallRole { get; }

    /// <summary>
    /// A non-owning view for a later plan step: it shares this lease's session token under its own
    /// role, ends when this lease ends, and its own disposal releases nothing.
    /// </summary>
    public CopilotFusionLease ForStep(string callRole) => new(_owner ?? this, callRole);

    public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetSessionToken(out _))
            throw new ProviderPreparationException();
        return ValueTask.CompletedTask;
    }

    /// <summary>Returns the routing token while the owning lease is live and unexpired.</summary>
    public bool TryGetSessionToken(out string token)
    {
        if (_owner is not null)
            return _owner.TryGetSessionToken(out token);
        token = Volatile.Read(ref _disposed) == 0 && _time.GetUtcNow() < _expiresAt ? _sessionToken : string.Empty;
        return token.Length > 0;
    }

    public void Dispose()
    {
        if (_owner is null)
            Interlocked.Exchange(ref _disposed, 1);
    }

    // The token is a bearer-style routing credential; it must never reach logs via ToString.
    public override string ToString() => "Copilot Fusion lease";
}
