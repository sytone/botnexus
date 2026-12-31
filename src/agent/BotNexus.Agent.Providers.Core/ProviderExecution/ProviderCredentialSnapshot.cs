using System.Security.Cryptography;
using System.Text;

namespace BotNexus.Agent.Providers.Core.ProviderExecution;

/// <summary>
/// Host-held capability for one persisted credential. Only the holder can issue identities or
/// link a replacement. Neither the public supplier nor an issued identity exposes this object.
/// </summary>
public sealed class ProviderCredentialSnapshot
{
    private readonly object _marker = new();
    private readonly object? _previous;
    private readonly byte[] _keyDigest;
    internal object Supplier { get; } = new();

    /// <summary>Starts a new lineage on load, including a reload of identical credential text.</summary>
    public ProviderCredentialSnapshot(string key)
    {
        _keyDigest = SHA256.HashData(Encoding.UTF8.GetBytes(key));
    }

    private ProviderCredentialSnapshot(string key, object previous) : this(key) => _previous = previous;

    /// <summary>Links one committed refresh without retaining older credentials or the chain of snapshots.</summary>
    public ProviderCredentialSnapshot AfterRefresh(string key) => new(key, _marker);

    /// <summary>Issues attribution under an immutable host policy comparison key.</summary>
    public ProviderAccountIdentity Issue(string instance, string generation, string endpoint,
        string authenticationMode, object ownership)
    {
        ArgumentNullException.ThrowIfNull(ownership);
        return new(instance, this, generation, endpoint, authenticationMode, ownership);
    }

    internal bool Succeeds(ProviderCredentialSnapshot? prior) => prior is not null && ReferenceEquals(_previous, prior._marker);

    internal bool AcceptsKey(string? key) => !string.IsNullOrWhiteSpace(key)
        && CryptographicOperations.FixedTimeEquals(_keyDigest, SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
