namespace BotNexus.Agent.Providers.Core.ProviderExecution;

/// <summary>Non-secret selected-account attribution. Supplier identity is an opaque host-owned reference, never credential text.</summary>
public sealed class ProviderAccountIdentity
{
    /// <summary>Configured provider instance, compared exactly.</summary>
    public string Instance { get; }
    /// <summary>Opaque supplier reference compared by identity, not a public account label.</summary>
    public object Supplier { get; }
    /// <summary>Supplier generation; rotations invalidate the binding.</summary>
    public string Generation { get; }
    /// <summary>Normalized absolute HTTPS endpoint with no credentials, query or fragment.</summary>
    public string Endpoint { get; }
    /// <summary>Explicit provider authentication mode, compared exactly.</summary>
    public string AuthenticationMode { get; }
    /// <summary>Creates immutable non-secret account attribution. Invalid or ambiguous input fails closed.</summary>
    public ProviderAccountIdentity(string instance, object supplier, string generation, string endpoint, string authenticationMode)
    {
        if (string.IsNullOrWhiteSpace(instance) || instance.Length > 128 || instance.Any(char.IsControl)
            || supplier is null || string.IsNullOrWhiteSpace(generation) || generation.Length > 128 || generation.Any(char.IsControl)
            || string.IsNullOrWhiteSpace(authenticationMode) || authenticationMode.Length > 128 || authenticationMode.Any(char.IsControl)
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ProviderPreparationException();
        Instance = instance; Supplier = supplier; Generation = generation;
        Endpoint = uri.AbsoluteUri.TrimEnd('/'); AuthenticationMode = authenticationMode;
    }
    private readonly ProviderCredentialSnapshot? _snapshot;
    private readonly object? _ownership;

    internal ProviderAccountIdentity(string instance, ProviderCredentialSnapshot snapshot, string generation,
        string endpoint, string authenticationMode, object ownership)
        : this(instance, snapshot.Supplier, generation, endpoint, authenticationMode)
    {
        _snapshot = snapshot;
        _ownership = ownership;
    }

    /// <summary>Checks the exact private snapshot and policy, not just the publicly visible supplier label.</summary>
    public bool IsCurrent(ProviderAccountIdentity current) => _snapshot is not null && Matches(current);

    internal bool AcceptsKey(string? key) => _snapshot is null || _snapshot.AcceptsKey(key);

    internal bool IsRefreshOf(ProviderAccountIdentity prior) => _snapshot is not null
        && _snapshot.Succeeds(prior._snapshot) && SameAccount(prior);

    private bool SameAccount(ProviderAccountIdentity other) => Instance == other.Instance
        && Generation == other.Generation && Endpoint == other.Endpoint
        && AuthenticationMode == other.AuthenticationMode && Equals(_ownership, other._ownership);

    internal bool Matches(ProviderAccountIdentity? other) => other is not null && SameAccount(other)
        && ReferenceEquals(Supplier, other.Supplier) && ReferenceEquals(_snapshot, other._snapshot);
    /// <inheritdoc/>
    public override string ToString() => "Provider account identity";
}
