namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// The provider-neutral projection of an instance's configured authentication block. A class rather
/// than a record so the configured API key never appears in a generated <c>ToString</c>, including
/// the one of the <see cref="ConfiguredProviderInstance"/> record that carries it.
/// </summary>
public sealed class ConfiguredProviderAuthentication
{
    /// <summary>Creates the projection.</summary>
    /// <param name="type">The configured authentication type, or <c>null</c> when none is set.</param>
    /// <param name="clientId">The configured identity client id, or <c>null</c> when none is set.</param>
    /// <param name="apiKey">The instance's configured API key, or <c>null</c> when none is set.</param>
    public ConfiguredProviderAuthentication(string? type, string? clientId, string? apiKey)
    {
        Type = type;
        ClientId = clientId;
        ApiKey = apiKey;
    }

    /// <summary>The configured authentication type; its vocabulary belongs to the provider.</summary>
    public string? Type { get; }

    /// <summary>The configured identity client id, for identity-based authentication types.</summary>
    public string? ClientId { get; }

    /// <summary>The instance's configured API key, for key-based authentication types.</summary>
    public string? ApiKey { get; }

    /// <inheritdoc />
    public override string ToString() => Type ?? "(unset)";
}
