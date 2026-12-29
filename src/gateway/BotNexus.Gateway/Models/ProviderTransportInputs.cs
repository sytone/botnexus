using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Gateway.Models;

/// <summary>
/// Decides whether an instance's catalogue can be recomposed from a newer configuration revision
/// while the provider transports stay as they were built at startup. Transports are built once, from
/// the startup revision, and a transport may pin what that revision declared for an instance (its
/// type, chat API, enablement, endpoint and authentication). The catalogue of an instance whose
/// pinned declaration changed would therefore advertise models its transport cannot serve, so such an
/// instance is left for the next restart.
/// </summary>
/// <remarks>
/// The authentication authority host is the one declaration value no transport pins: the host
/// resolves the instance's endpoint and credential for it per request, through the same ports the
/// catalogue uses. An instance moved to another authority is therefore recomposed on it.
/// </remarks>
internal static class ProviderTransportInputs
{
    /// <summary>
    /// <c>true</c> when the transports built from <paramref name="startup"/> would be built identically
    /// from <paramref name="latest"/> for the instance named by <paramref name="keys"/>: every key an
    /// operator may declare the instance under (its canonical key and each alias) is undeclared in both
    /// revisions or declared in both with the same pinned values. A key declared in only one of the
    /// revisions has changed.
    /// </summary>
    /// <param name="startup">The revision the transports were built from.</param>
    /// <param name="latest">A revision captured after the startup one.</param>
    /// <param name="keys">Every key that names the instance.</param>
    public static bool AreUnchanged(ProviderConfigurationRevision startup, ProviderConfigurationRevision latest, IReadOnlyList<string> keys)
        => keys.All(key =>
        {
            var before = ConfiguredProviderInstance.Find(startup.Instances, key);
            var after = ConfiguredProviderInstance.Find(latest.Instances, key);
            return (before, after) switch
            {
                (null, null) => true,
                ({ } b, { } a) => Of(startup, b) == Of(latest, a),
                _ => false,
            };
        });

    private static Pinned Of(ProviderConfigurationRevision revision, ConfiguredProviderInstance instance)
    {
        var authentication = instance.Type is { } type
            ? revision.Authentication.GetAuthenticatedInstances(type)
                .FirstOrDefault(candidate => string.Equals(candidate.Instance.Name, instance.Name, StringComparison.Ordinal))
                ?.Authentication
            : null;
        return new Pinned(
            instance with { Host = null },
            authentication?.Type,
            authentication?.ClientId,
            authentication?.ApiKey);
    }

    private sealed record Pinned(
        ConfiguredProviderInstance Instance,
        string? AuthenticationType,
        string? ClientId,
        string? ApiKey);
}
