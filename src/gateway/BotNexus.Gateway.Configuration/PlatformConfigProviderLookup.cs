namespace BotNexus.Gateway.Configuration;

// The exact-then-case-insensitive lookup ConfiguredProviderInstance.Find applies, so a provider and the
// host's configuration ports never disagree about which declaration an instance key names.
internal static class PlatformConfigProviderLookup
{
    public static KeyValuePair<string, ProviderConfig>? Find(PlatformConfig config, string instanceName)
    {
        if (config.Providers is not { Count: > 0 } providers)
            return null;

        foreach (var comparison in (ReadOnlySpan<StringComparison>)[StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase])
        {
            foreach (var declaration in providers)
            {
                if (string.Equals(declaration.Key, instanceName, comparison))
                    return declaration;
            }
        }

        return null;
    }
}
