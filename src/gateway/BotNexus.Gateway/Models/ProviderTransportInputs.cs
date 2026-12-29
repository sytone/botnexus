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
    /// for <paramref name="providerInstance"/> from <paramref name="latest"/>. A declared instance is
    /// compared by its own declaration; any other name (an alias or an implicit instance) may resolve
    /// through any declaration, so it is compared by the whole provider section, and an instance
    /// declared in only one of the revisions has changed.
    /// </summary>
    /// <param name="startup">The revision the transports were built from.</param>
    /// <param name="latest">A revision captured after the startup one.</param>
    /// <param name="providerInstance">The instance key.</param>
    public static bool AreUnchanged(ProviderConfigurationRevision startup, ProviderConfigurationRevision latest, string providerInstance)
    {
        var before = ConfiguredProviderInstance.Find(startup.Instances, providerInstance);
        var after = ConfiguredProviderInstance.Find(latest.Instances, providerInstance);
        if (before is null && after is null)
            return startup.Instances.Select(instance => Of(startup, instance))
                .SequenceEqual(latest.Instances.Select(instance => Of(latest, instance)));

        return before is not null && after is not null && Of(startup, before) == Of(latest, after);
    }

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
