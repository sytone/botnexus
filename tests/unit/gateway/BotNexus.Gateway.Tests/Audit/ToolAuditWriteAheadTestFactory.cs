using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Audit;
using BotNexus.Gateway.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Tests.Audit;

/// <summary>
/// Builds the write-ahead under test for the audit deadline suites. Shared (linked) between the
/// unit project and the integration project, which owns the file-backed locked-SQLite case.
/// </summary>
internal static class ToolAuditWriteAheadTestFactory
{
    /// <summary>Hard persistence deadline used by every audit deadline test.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(100);

    /// <summary>Creates a write-ahead for <c>agent-a</c>/<c>session-a</c> over <paramref name="store"/>.</summary>
    public static ToolAuditWriteAhead Create(
        ISessionStore store,
        Func<Func<Task<SessionAppendMutationResult>>, Task<SessionAppendMutationResult>>? dispatchReadAppend = null,
        TimeProvider? timeProvider = null) => new(
        store,
        DefaultToolAuditSink.Instance,
        new SecretRedactor(),
        AgentId.From("agent-a"),
        SessionId.From("session-a"),
        NullLogger.Instance,
        Deadline,
        dispatchReadAppend,
        timeProvider);

    /// <summary>Builds a single-argument tool argument map.</summary>
    public static IReadOnlyDictionary<string, object?> Args(string name, string value) =>
        new Dictionary<string, object?> { [name] = value };
}
