namespace BotNexus.Agent.Providers.Core.Composition;

/// <summary>
/// How a provider-owned HTTP client differs from the host's shared provider client. The host
/// attaches its provider handlers regardless; these options only shape the client around them.
/// </summary>
public sealed class ProviderHttpClientOptions
{
    /// <summary>The request timeout; the shared provider client's ten minutes by default.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Creates the innermost (primary) handler, or <c>null</c> for the host default. A provider sets
    /// this when it must change transport behaviour, for example refusing redirects so a trusted
    /// endpoint cannot bounce a token-bearing request to another host.
    /// </summary>
    public Func<HttpMessageHandler>? PrimaryHandlerFactory { get; init; }
}
