using BotNexus.Agent.Core.ExtensionPoints.ToolExecution;
using BotNexus.Agent.Core.ExtensionPoints.ToolResults;

namespace BotNexus.Agent.Core.Types;

/// <summary>
/// Coordinates a tool invocation's result acceptance and owned live-state invalidation.
/// </summary>
/// <remarks>
/// Flows to tool workers without changing tool signatures. Direct tool calls have no executor
/// boundary, so their result commits are accepted immediately and cancellation uses their token.
/// Disposing an unaccepted scope abandons it; callbacks run outside the scope's state lock.
/// </remarks>
public sealed class ToolExecutionScope : IDisposable
{
    private static readonly AsyncLocal<ToolExecutionScope?> Ambient = new();
    private readonly ToolExecutionScope? _previous;
    private readonly object _gate = new();
    private readonly List<IToolResultCommit> _results = [];
    private readonly List<CancellationRegistration> _cancellations = [];
    private ScopeState _state;
    private bool _disposed;

    private enum ScopeState { Pending, Accepted, Abandoned }

    private ToolExecutionScope()
    {
        _previous = Ambient.Value;
        Ambient.Value = this;
    }

    /// <summary>Begins a nested invocation scope, restoring the previous scope on disposal.</summary>
    public static ToolExecutionScope Begin() => new();

    /// <summary>Enlists an acceptance-dependent state change, or accepts it for a direct call.</summary>
    public static void RegisterResult(IToolResultCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        var scope = Ambient.Value;
        if (scope is null)
        {
            commit.Accept();
            return;
        }

        ScopeState state;
        lock (scope._gate)
        {
            state = scope._state;
            if (state == ScopeState.Pending)
            {
                scope._results.Add(commit);
                return;
            }
        }
        if (state == ScopeState.Accepted)
            commit.Accept();
        else
            commit.Abandon();
    }

    /// <summary>
    /// Registers nonblocking owned invalidation, falling back to token cancellation outside an executor.
    /// </summary>
    public static IDisposable RegisterCancellation(IToolExecutionCancellation cancellation, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(cancellation);
        var scope = Ambient.Value;
        if (scope is null)
            return token.Register(cancellation.Cancel);

        var registration = new CancellationRegistration(scope, cancellation);
        ScopeState state;
        lock (scope._gate)
        {
            state = scope._state;
            if (state == ScopeState.Pending)
                scope._cancellations.Add(registration);
        }
        if (state == ScopeState.Abandoned)
            cancellation.Cancel();
        return registration;
    }

    /// <summary>Accepts the result once publication has completed. Has no effect after abandonment.</summary>
    public void Accept()
    {
        IToolResultCommit[] results;
        lock (_gate)
        {
            if (_state != ScopeState.Pending)
                return;
            _state = ScopeState.Accepted;
            results = _results.ToArray();
            _results.Clear();
            _cancellations.Clear();
        }
        foreach (var result in results)
            result.Accept();
    }

    /// <summary>
    /// Rejects pending result state and invalidates owned live state. Cleanup failures are aggregated.
    /// </summary>
    public void Abandon()
    {
        IToolResultCommit[] results;
        CancellationRegistration[] cancellations;
        lock (_gate)
        {
            if (_state != ScopeState.Pending)
                return;
            _state = ScopeState.Abandoned;
            results = _results.ToArray();
            cancellations = _cancellations.ToArray();
            _results.Clear();
            _cancellations.Clear();
        }

        List<Exception>? failures = null;
        foreach (var result in results)
        {
            try { result.Abandon(); }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        foreach (var cancellation in cancellations)
        {
            try { cancellation.Handler.Cancel(); }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        if (failures is not null)
            throw new AggregateException("Tool-owned state invalidation failed.", failures);
    }

    /// <summary>Abandons unaccepted work and restores the enclosing ambient scope.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (ReferenceEquals(Ambient.Value, this))
            Ambient.Value = _previous;
        Abandon();
    }

    private sealed class CancellationRegistration(
        ToolExecutionScope owner, IToolExecutionCancellation handler) : IDisposable
    {
        internal IToolExecutionCancellation Handler { get; } = handler;
        public void Dispose()
        {
            lock (owner._gate)
                owner._cancellations.Remove(this);
        }
    }
}
