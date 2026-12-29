using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Models;

namespace BotNexus.Gateway.Tests.Models;

/// <summary>
/// Catalogue composition reads endpoints and credentials from live authorities while its instances
/// come from the startup revision. These pin that a value is only returned while the asked instance is
/// still current in that revision, checked after the delegated lookup, and that a refused instance is
/// recorded so the composition can recompose it.
/// </summary>
public sealed class RevisionBoundProviderPortsTests
{
    private const string Endpoint = "https://copilot-api.acme.ghe.com";

    [Fact]
    public async Task CurrentRevision_ReturnsTheAuthoritiesValues()
    {
        var authority = new FakeAuthority();
        var ports = new RevisionBoundProviderPorts(new FakeLiveness(), OwnKey, authority, authority);

        ports.GetApiEndpoint("copilot-work").ShouldBe(Endpoint);
        (await ports.GetApiKeyAsync("copilot-work", CancellationToken.None)).ShouldBe("key");
        (await ports.ResolveProviderCredentialAsync("copilot-work", CancellationToken.None)).ApiKey.ShouldBe("key");
        ports.Refused.ShouldBeEmpty();
    }

    [Fact]
    public async Task StaleInstance_ReturnsNothingAndIsRecordedAsRefused()
    {
        var authority = new FakeAuthority();
        var ports = new RevisionBoundProviderPorts(new FakeLiveness("copilot-work"), OwnKey, authority, authority);

        ports.GetApiEndpoint("copilot-work").ShouldBeNull();
        (await ports.GetApiKeyAsync("copilot-work", CancellationToken.None)).ShouldBeNull();
        (await ports.ResolveProviderCredentialAsync("copilot-work", CancellationToken.None)).ApiKey.ShouldBeNull();
        ports.Refused.ShouldBe(["copilot-work"]);
    }

    [Fact]
    public async Task AnotherInstanceGoingStale_DoesNotWithholdThisInstancesValues()
    {
        var authority = new FakeAuthority();
        var ports = new RevisionBoundProviderPorts(new FakeLiveness("openai"), OwnKey, authority, authority);

        ports.GetApiEndpoint("copilot-work").ShouldBe(Endpoint);
        (await ports.ResolveProviderCredentialAsync("copilot-work", CancellationToken.None)).ApiKey.ShouldBe("key");
        (await ports.GetApiKeyAsync("openai", CancellationToken.None)).ShouldBeNull();
        ports.Refused.ShouldBe(["openai"]);
    }

    [Fact]
    public async Task InstanceGoesStaleDuringTheLookup_ReturnsNothing()
    {
        var liveness = new FakeLiveness();
        var authority = new FakeAuthority { DuringLookup = () => liveness.Stale.Add("copilot-work") };
        var ports = new RevisionBoundProviderPorts(liveness, OwnKey, authority, authority);

        ports.GetApiEndpoint("copilot-work").ShouldBeNull();

        liveness.Stale.Clear();
        (await ports.GetApiKeyAsync("copilot-work", CancellationToken.None)).ShouldBeNull();

        liveness.Stale.Clear();
        var credential = await ports.ResolveProviderCredentialAsync("copilot-work", CancellationToken.None);
        credential.ApiKey.ShouldBeNull();
        credential.Issuer.ShouldBeNull();
        authority.Lookups.ShouldBe(3);
    }

    // The canonical instance resolves through its legacy alias declaration, so editing the alias
    // makes the canonical instance's values stale too.
    [Fact]
    public async Task AliasOfTheInstanceGoingStale_WithholdsTheInstancesValues()
    {
        var authority = new FakeAuthority();
        var ports = new RevisionBoundProviderPorts(
            new FakeLiveness("copilot"),
            name => name == "github-copilot" ? ["copilot", "github-copilot"] : [name],
            authority,
            authority);

        ports.GetApiEndpoint("github-copilot").ShouldBeNull();
        (await ports.GetApiKeyAsync("github-copilot", CancellationToken.None)).ShouldBeNull();
        ports.Refused.ShouldBe(["github-copilot"]);
    }

    private static IReadOnlyList<string> OwnKey(string name) => [name];

    private sealed class FakeLiveness(params string[] stale) : IProviderConfigurationRevisionLiveness
    {
        public HashSet<string> Stale { get; } = new(stale, StringComparer.OrdinalIgnoreCase);

        public bool IsCurrent(string providerInstance) => !Stale.Contains(providerInstance);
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