using System.Collections.Concurrent;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Contracts.Memory;
using Microsoft.Extensions.Logging;

namespace BotNexus.Memory.Tests;

/// <summary>
/// Doubles shared by the in-memory and file-backed MemoryIndexer swept-session tests; linked into
/// BotNexus.Memory.Integration.Tests so the two suites cannot drift.
/// </summary>
internal static class MemoryIndexerTestDoubles
{
    internal static GatewaySession CreateSession(string sessionId, string agentId)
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

    internal sealed record LogRecord(LogLevel Level, string Message, Exception? Exception);

    internal sealed class RecordingLogger : ILogger<MemoryIndexer>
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

    internal sealed class ThrowingMemoryFactory : IAgentMemoryFactory
    {
        public IAgentMemory Create(string agentId, string? providerName = null)
            => throw new NotSupportedException();

        public IReadOnlyList<string> GetRegisteredProviders() => [];
    }

    internal sealed class TestSessionLifecycleEvents : ISessionLifecycleEvents
    {
        public event Func<SessionLifecycleEvent, CancellationToken, Task>? SessionChanged;

        public Task RaiseAsync(SessionLifecycleEvent lifecycleEvent, CancellationToken cancellationToken = default)
            => SessionChanged?.Invoke(lifecycleEvent, cancellationToken) ?? Task.CompletedTask;
    }
}
