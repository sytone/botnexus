namespace BotNexus.Agent.Providers.Core.ProviderExecution;

/// <summary>Opaque admitted execution lifetime. Disposal invalidates all bindings and releases each anchored resolution once.</summary>
public sealed class ProviderInvocationRun : IDisposable
{
    private readonly object _gate = new();
    private readonly List<PreparedProviderInvocation> _bindings = [];
    private readonly HashSet<ProviderModelResolution> _resolutions = [];
    private bool _disposed;

    private ProviderInvocationRun() { }

    /// <summary>Trusted run owners mint one reference per admitted run.</summary>
    public static ProviderInvocationRun Create() => new();

    /// <summary>False after admitted run disposal; contains no serialized identity.</summary>
    public bool IsActive { get { lock (_gate) return !_disposed; } }

    internal void Register(PreparedProviderInvocation binding, ProviderModelResolution resolution,
        ProviderAccountIdentity account, ProviderAccountIdentity? predecessor)
    {
        lock (_gate)
        {
            if (_disposed) throw new ProviderPreparationException();
            resolution.Claim(this, account, predecessor);
            _resolutions.Add(resolution);
            _bindings.Add(binding);
        }
    }

    /// <summary>Invalidates all binding/request references and releases private leases exactly once, even after predecessor disposal.</summary>
    public void Dispose()
    {
        PreparedProviderInvocation[] bindings;
        ProviderModelResolution[] resolutions;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            bindings = _bindings.ToArray();
            resolutions = _resolutions.ToArray();
            _bindings.Clear();
            _resolutions.Clear();
        }
        foreach (var binding in bindings) binding.Dispose();
        foreach (var resolution in resolutions) resolution.End(this);
    }
}
