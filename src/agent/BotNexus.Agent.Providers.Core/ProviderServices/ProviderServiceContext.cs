using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Core.ProviderServices;

/// <summary>
/// Provider-neutral inputs an <see cref="IProviderServiceContributor"/> needs to bind a service.
/// Every port reads the host's CURRENT state when invoked, so a credential function captured in a
/// binding sees configuration and sign-in changes made after the binding was created.
/// </summary>
/// <param name="Instances">The configured provider instances.</param>
/// <param name="Endpoints">Resolves each instance's effective API endpoint override.</param>
/// <param name="Credentials">Resolves each instance's current credential with its issuer.</param>
public sealed record ProviderServiceContext(
    IProviderInstanceSource Instances,
    IProviderEndpointResolver Endpoints,
    IProviderCredentialSource Credentials);
