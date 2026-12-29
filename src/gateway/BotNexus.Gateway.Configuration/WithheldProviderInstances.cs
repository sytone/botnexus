using System.Collections.Immutable;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// The provider instances the startup catalogue composition left without models until the next
/// restart, because their configuration changed during startup in a way the transports (built once,
/// from the startup revision) cannot serve. Every later catalogue writer consults it, so an overlay
/// from the live configuration never gives such an instance models that inference would then fail on.
/// </summary>
public sealed class WithheldProviderInstances
{
    private ImmutableHashSet<string> _instances = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Withholds <paramref name="instanceKeys"/> for the rest of the process lifetime.</summary>
    /// <param name="instanceKeys">Every key that names a withheld instance, aliases included.</param>
    public void Withhold(IEnumerable<string> instanceKeys)
    {
        ArgumentNullException.ThrowIfNull(instanceKeys);
        ImmutableInterlocked.Update(ref _instances, (current, keys) => current.Union(keys), instanceKeys);
    }

    /// <summary><c>true</c> when <paramref name="instanceKey"/> names an instance withheld until restart.</summary>
    /// <param name="instanceKey">A provider instance key, matched case-insensitively.</param>
    public bool Contains(string instanceKey)
    {
        ArgumentNullException.ThrowIfNull(instanceKey);
        return _instances.Contains(instanceKey);
    }
}
