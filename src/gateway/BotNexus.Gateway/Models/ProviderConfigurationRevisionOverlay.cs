using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Gateway.Models;

/// <summary>
/// The startup revision with only the refused instances taken from a newer revision. Catalogue
/// composition recomposes from it when a reload changed some instances while it ran: the changed
/// instances get the newer configuration, so the latest edit wins instead of their discovery being
/// skipped until restart, while every other instance stays on the startup revision its transport was
/// built from.
/// </summary>
internal static class ProviderConfigurationRevisionOverlay
{
    /// <summary>Overlays <paramref name="refused"/> instances of <paramref name="startup"/> with <paramref name="latest"/>.</summary>
    /// <param name="startup">The revision the transports were built from.</param>
    /// <param name="latest">A revision captured after the refusals.</param>
    /// <param name="refused">The instance names a lookup was refused for.</param>
    public static ProviderConfigurationRevision Create(
        ProviderConfigurationRevision startup,
        ProviderConfigurationRevision latest,
        IReadOnlyCollection<string> refused)
    {
        var refusedNames = new HashSet<string>(refused, StringComparer.OrdinalIgnoreCase);
        // Refused names the startup revision declares take the latest declaration (or none, once
        // removed). Other refused names (aliases, defaults) resolve through the declarations, so they
        // need no declaration of their own.
        var replaced = new HashSet<string>(
            startup.Instances.Select(instance => instance.Name).Where(refusedNames.Contains),
            StringComparer.OrdinalIgnoreCase);
        var kept = startup.Instances.Select(instance => instance.Name).Where(name => !replaced.Contains(name)).ToList();

        var instances = startup.Instances
            .Select(instance => replaced.Contains(instance.Name)
                ? latest.Instances.FirstOrDefault(candidate => string.Equals(candidate.Name, instance.Name, StringComparison.OrdinalIgnoreCase))
                : instance)
            .OfType<ConfiguredProviderInstance>()
            .ToList();

        return new ProviderConfigurationRevision(
            instances,
            new OverlaidModels(startup.ConfiguredModels, latest.ConfiguredModels, replaced),
            new OverlaidAuthentication(startup.Authentication, latest.Authentication, replaced),
            new OverlaidLiveness(startup.Liveness, latest.Liveness, replaced, kept));
    }

    private sealed class OverlaidModels(IConfiguredModelSource startup, IConfiguredModelSource latest, HashSet<string> replaced)
        : IConfiguredModelSource
    {
        public IReadOnlyList<LlmModel> GetConfiguredModels(string instanceName)
            => (replaced.Contains(instanceName) ? latest : startup).GetConfiguredModels(instanceName);
    }

    private sealed class OverlaidAuthentication(
        IProviderInstanceAuthenticationSource startup,
        IProviderInstanceAuthenticationSource latest,
        HashSet<string> replaced)
        : IProviderInstanceAuthenticationSource
    {
        public IReadOnlyList<AuthenticatedProviderInstance> GetAuthenticatedInstances(string providerType)
            => startup.GetAuthenticatedInstances(providerType)
                .Where(instance => !replaced.Contains(instance.Instance.Name))
                .Concat(latest.GetAuthenticatedInstances(providerType).Where(instance => replaced.Contains(instance.Instance.Name)))
                .ToList();
    }

    // A replaced instance is current while the latest revision still holds; a kept one while the
    // startup revision does. Any other name may resolve through any declaration, so it is current only
    // while the latest revision holds for it and no kept declaration has moved on, never a mix.
    private sealed class OverlaidLiveness(
        IProviderConfigurationRevisionLiveness startup,
        IProviderConfigurationRevisionLiveness latest,
        HashSet<string> replaced,
        IReadOnlyList<string> kept)
        : IProviderConfigurationRevisionLiveness
    {
        private readonly HashSet<string> _kept = new(kept, StringComparer.OrdinalIgnoreCase);

        public bool IsCurrent(string providerInstance)
        {
            if (replaced.Contains(providerInstance))
                return latest.IsCurrent(providerInstance);
            if (_kept.Contains(providerInstance))
                return startup.IsCurrent(providerInstance);
            return latest.IsCurrent(providerInstance) && kept.All(startup.IsCurrent);
        }
    }
}