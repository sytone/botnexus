namespace BotNexus.Agent.Providers.Core.AccountUsage;

/// <summary>
/// The host's locally stored account sign-ins, read without any token exchange. Providers that
/// report account usage resolve the credential for an instance through this port so the host stays
/// the single credential authority.
/// </summary>
public interface IProviderAccountCredentialSource
{
    /// <summary>
    /// Returns the account credential for <paramref name="instance"/>, or <c>null</c> when the
    /// instance is unknown, unsupported, or its sign-in cannot be attributed to exactly one account.
    /// An unknown instance never falls back to a default account.
    /// </summary>
    /// <param name="instance">The configured instance key.</param>
    ProviderAccountCredential? ResolveAccountCredential(string instance);
}
