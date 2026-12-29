using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Models;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Tests.Models;

/// <summary>
/// Catalogue composition reads endpoints and credentials from live authorities while its instances
/// come from the startup revision. These pin that a value is only returned while the live
/// configuration still matches that revision, including a reload during the delegated lookup and a
/// lookup through a key that names no declaration of its own.
/// </summary>
public sealed class RevisionBoundProviderPortsTests
{
    private const string TenantEndpoint = "https://copilot-api.acme.ghe.com";
    private const string TenantHost = "acme.ghe.com";

    [Fact]
    public async Task UnchangedInstance_ReturnsTheAuthoritiesValues()
    {
        var config = new ReloadingConfig(Copilot("copilot-work", host: null));
        var authority = new FakeAuthority(TenantEndpoint);
        var ports = Bind(config, authority);

        ports.GetApiEndpoint("copilot-work").ShouldBe(TenantEndpoint);
        (await ports.GetApiKeyAsync("copilot-work", CancellationToken.None)).ShouldBe("key");
        (await ports.ResolveProviderCredentialAsync("copilot-work", CancellationToken.None)).ApiKey.ShouldBe("key");
    }

    [Fact]
    public async Task ReloadDuringTheDelegatedLookup_ReturnsNothing()
    {
        var config = new ReloadingConfig(Copilot("copilot-work", host: null));
        var authority = new FakeAuthority(TenantEndpoint)
        {
            DuringLookup = () => config.Value = Copilot("copilot-work", TenantHost),
        };
        var ports = Bind(config, authority);

        ports.GetApiEndpoint("copilot-work").ShouldBeNull();
        authority.Lookups.ShouldBe(1);

        config.Value = Copilot("copilot-work", host: null);
        (await ports.GetApiKeyAsync("copilot-work", CancellationToken.None)).ShouldBeNull();

        config.Value = Copilot("copilot-work", host: null);
        var credential = await ports.ResolveProviderCredentialAsync("copilot-work", CancellationToken.None);
        credential.ApiKey.ShouldBeNull();
        credential.Issuer.ShouldBeNull();
        authority.Lookups.ShouldBe(3);
    }

    [Fact]
    public async Task KeyWithoutItsOwnDeclaration_ReturnsNothingOnceAnyDeclarationChanged()
    {
        var config = new ReloadingConfig(Copilot("copilot", host: null));
        var authority = new FakeAuthority(TenantEndpoint);
        var ports = Bind(config, authority);

        ports.GetApiEndpoint("github-copilot").ShouldBe(TenantEndpoint);

        config.Value = Copilot("copilot", TenantHost);

        ports.GetApiEndpoint("github-copilot").ShouldBeNull();
        (await ports.GetApiKeyAsync("github-copilot", CancellationToken.None)).ShouldBeNull();
        (await ports.ResolveProviderCredentialAsync("github-copilot", CancellationToken.None)).ApiKey.ShouldBeNull();
    }

    private static RevisionBoundProviderPorts Bind(ReloadingConfig config, FakeAuthority authority) => new(
        new PlatformConfigProviderConfigurationRevisionSource(config).Capture(),
        new PlatformConfigProviderInstanceSource(config),
        authority,
        authority);

    private static PlatformConfig Copilot(string key, string? host) => new()
    {
        Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
        {
            [key] = new() { Type = "github-copilot", Host = host },
        },
    };

    private sealed class FakeAuthority(string endpoint) : IProviderEndpointResolver, IProviderCredentialSource
    {
        public Action DuringLookup { get; init; } = () => { };

        public int Lookups { get; private set; }

        public string? GetApiEndpoint(string providerInstance)
        {
            Lookup();
            return endpoint;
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
            return new ProviderCredential("key", new ProviderCredentialIssuer(TenantHost));
        }

        private void Lookup()
        {
            Lookups++;
            DuringLookup();
        }
    }

    private sealed class ReloadingConfig(PlatformConfig value) : IOptionsMonitor<PlatformConfig>
    {
        public PlatformConfig Value { get; set; } = value;
        public PlatformConfig CurrentValue => Value;
        public PlatformConfig Get(string? name) => Value;
        public IDisposable? OnChange(Action<PlatformConfig, string?> listener) => null;
    }
}
