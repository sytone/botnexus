namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Opaque admitted execution lifetime; reference identity, not a serialized run-id string, binds invocation.</summary>
public sealed class ProviderInvocationRun : IDisposable
{
    private int _disposed;
    private ProviderInvocationRun() { }
    /// <summary>Trusted execution owners mint one reference per admitted run.</summary>
    public static ProviderInvocationRun Create() => new();
    internal bool IsActive => Volatile.Read(ref _disposed) == 0;
    /// <summary>Invalidates every invocation/request tied to this run.</summary>
    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
}
