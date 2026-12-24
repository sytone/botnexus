using System.Collections.Concurrent;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Contracts.Memory;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace BotNexus.Memory.Integration.Tests;

/// <summary>
/// #3542 over a real SQLite file: the indexer must skip a session whose agent directory was
/// swept after its store was cached, rather than letting SQLite fail to open the deleted file.
/// </summary>
public sealed class MemoryIndexerSweptSessionTests
{
    [Fact]
    public async Task OnSessionClosed_WhenWorkspaceReapedAfterStoreWasCached_SkipsBeforeSqlite()
    {
        // #3542 end-to-end over a REAL SQLite store: create and initialize the store (so it is
        // cached and _initialized, and will therefore not recreate its own directory), then sweep
        // the agent directory the way #2237 does. Before the fix this reached SQLite and threw
        // SQLITE_CANTOPEN (SQLite Error 14) into the indexer's catch.
        var root = Path.Combine(Path.GetTempPath(), "botnexus-3542-" + Guid.NewGuid().ToString("N"));
        var agentDirectory = Path.Combine(root, "agents", "agent-reaped");
        Directory.CreateDirectory(Path.Combine(agentDirectory, "data"));

        await using var factory = new MemoryStoreFactory(
            agentId => Path.Combine(root, "agents", agentId, "data", "memory.sqlite"));

        var store = factory.Create(AgentId.From("agent-reaped"));
        await store.InitializeAsync();

        SqlitePoolCleanup.ClearPoolFor(Path.Combine(agentDirectory, "data", "memory.sqlite"));
        Directory.Delete(agentDirectory, recursive: true);

        var lifecycle = new TestSessionLifecycleEvents();
        var logger = new RecordingLogger();
        var indexer = new MemoryIndexer(new ThrowingMemoryFactory(), factory, lifecycle, logger);
        await indexer.StartAsync(CancellationToken.None);

        try
        {
            var session = CreateSession("reaped-1", "agent-reaped");
            await lifecycle.RaiseAsync(new SessionLifecycleEvent(
                "reaped-1", "agent-reaped", SessionLifecycleEventType.Closed, session));

            var record = await logger.WaitForAsync(LogLevel.Debug);

            record.Message.ShouldContain("reaped-1");
            logger.Records.ShouldNotContain(entry => entry.Level == LogLevel.Error);
            logger.Records.ShouldNotContain(entry => entry.Exception is SqliteException);
        }
        finally
        {
            await indexer.StopAsync(CancellationToken.None);
            SqlitePoolCleanup.ClearPoolsUnder(root);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static GatewaySession CreateSession(string sessionId, string agentId)
    {
        var session = new GatewaySession
        {
            SessionId = SessionId.From(sessionId),
            AgentId = AgentId.From(agentId)
        };

        session.AddEntries(
        [
            new SessionEntry { Role = MessageRole.User, Content = "Hello" },
            new SessionEntry { Role = MessageRole.Assistant, Content = "Hi there" }
        ]);

        return session;
    }

    private sealed record LogRecord(LogLevel Level, string Message, Exception? Exception);

    private sealed class RecordingLogger : ILogger<MemoryIndexer>
    {
        private readonly ConcurrentQueue<LogRecord> _records = new();
        private readonly ConcurrentDictionary<LogLevel, TaskCompletionSource<LogRecord>> _waiters = new();

        public IReadOnlyList<LogRecord> Records => _records.ToList();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var record = new LogRecord(logLevel, formatter(state, exception), exception);
            _records.Enqueue(record);
            Waiter(logLevel).TrySetResult(record);
        }

        public async Task<LogRecord> WaitForAsync(LogLevel level)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await Waiter(level).Task.WaitAsync(cts.Token);
        }

        private TaskCompletionSource<LogRecord> Waiter(LogLevel level)
            => _waiters.GetOrAdd(level, _ => new TaskCompletionSource<LogRecord>(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    private sealed class ThrowingMemoryFactory : IAgentMemoryFactory
    {
        public IAgentMemory Create(string agentId, string? providerName = null)
            => throw new NotSupportedException();

        public IReadOnlyList<string> GetRegisteredProviders() => [];
    }

    private sealed class TestSessionLifecycleEvents : ISessionLifecycleEvents
    {
        public event Func<SessionLifecycleEvent, CancellationToken, Task>? SessionChanged;

        public Task RaiseAsync(SessionLifecycleEvent lifecycleEvent, CancellationToken cancellationToken = default)
            => SessionChanged?.Invoke(lifecycleEvent, cancellationToken) ?? Task.CompletedTask;
    }
}
