namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Opaque admitted execution lifetime. Disposal invalidates and disposes all retained prepared bindings.</summary>
public sealed class ProviderInvocationRun : IDisposable
{
    private readonly object _gate = new();
    private readonly List<PreparedProviderInvocation> _bindings = [];
    private bool _disposed;
    private ProviderInvocationRun() { }
    /// <summary>Trusted run owners mint one reference per admitted run.</summary>
    public static ProviderInvocationRun Create() => new();
    /// <summary>False after admitted run disposal; contains no serialized identity.</summary>
    public bool IsActive { get { lock (_gate) return !_disposed; } }
    internal void Register(PreparedProviderInvocation binding)
    {
        lock (_gate)
        {
            if (_disposed) { binding.Dispose(); throw new ProviderPreparationException(); }
            _bindings.Add(binding);
        }
    }
    /// <summary>Invalidates all binding/request references and releases private leases.</summary>
    public void Dispose()
    {
        PreparedProviderInvocation[] bindings;
        lock (_gate) { if (_disposed) return; _disposed = true; bindings = _bindings.ToArray(); _bindings.Clear(); }
        foreach (var binding in bindings) binding.Dispose();
    }
}
