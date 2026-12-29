using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Models;

namespace BotNexus.Gateway.Tests.Models;

/// <summary>
/// Catalogue composition reads endpoints and credentials from live authorities while its instances
/// come from the startup revision. These pin that a value is only returned while that revision is
/// current, checked both before and after the delegated lookup.
/// </summary>
public sealed class RevisionBoundProviderPortsTests
{
    private const string Endpoint = "https://copilot-api.acme.ghe.com";

    [Fact]
    public async Task CurrentRevision_ReturnsTheAuthoritiesValues()
    {
        var authority = new FakeAuthority();
        var ports = new RevisionBoundProviderPorts(new FakeLiveness(), authority, authority);

        ports.GetApiEndpoint("copilot-work").ShouldBe(Endpoint);
        (await ports.GetApiKeyAsync("copilot-work", CancellationToken.None)).ShouldBe("key");
        (await ports.ResolveProviderCredentialAsync("copilot-work", CancellationToken.None)).ApiKey.ShouldBe("key");
    }

    [Fact]
    public async Task StaleRevision_ReturnsNothingWithoutAskingTheAuthorities()
    {
        var authority = new FakeAuthority();
        var ports = new RevisionBoundProviderPorts(new FakeLiveness { IsCurrent = false }, authority, authority);

        ports.GetApiEndpoint("copilot-work").ShouldBeNull();
        (await ports.GetApiKeyAsync("copilot-work", CancellationToken.None)).ShouldBeNull();
        (await ports.ResolveProviderCredentialAsync("copilot-work", CancellationToken.None)).ApiKey.ShouldBeNull();
        authority.Lookups.ShouldBe(0);
    }

    [Fact]
    public async Task RevisionGoesStaleDuringTheLookup_ReturnsNothing()
    {
        var liveness = new FakeLiveness();
        var authority = new FakeAuthority { DuringLookup = () => liveness.IsCurrent = false };
        var ports = new RevisionBoundProviderPorts(liveness, authority, authority);

        ports.GetApiEndpoint("copilot-work").ShouldBeNull();

        liveness.IsCurrent = true;
        (await ports.GetApiKeyAsync("copilot-work", CancellationToken.None)).ShouldBeNull();

        liveness.IsCurrent = true;
        var credential = await ports.ResolveProviderCredentialAsync("copilot-work", CancellationToken.None);
        credential.ApiKey.ShouldBeNull();
        credential.Issuer.ShouldBeNull();
        authority.Lookups.ShouldBe(3);
    }

    private sealed class FakeLiveness : IProviderConfigurationRevisionLiveness
    {
        public bool IsCurrent { get; set; } = true;
    }

    private sealed class FakeAuthority : IProviderEndpointResolver, IProviderCredentialSource
    {
        public Action DuringLookup { get; init; } = () => { };

        public int Lookups { get; private set; }

        public string? GetApiEndpoint(string providerInstance)
        {
            Lookup();
            return Endpoint;
        }

        public async Task<string?> GetApiKeyAsync(string providerInstance, CancellationToken cancellationToken)
        {
            await Task.Yield();
            Lookup();
            return "key";
        }

        public async Task<ProviderCredential> ResolveProviderCredentialAsync(string providerInstance, CancellationToken cancellationToken)
        {
            await Task.Yield();
            Lookup();
            return new ProviderCredential("key", new ProviderCredentialIssuer("acme.ghe.com"));
        }

        private void Lookup()
        {
            Lookups++;
            DuringLookup();
        }
    }
}