using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Providers.Conformance.Tests;

namespace BotNexus.Agent.Providers.Core.Tests.ProviderServices;

/// <summary>
/// <see cref="ProviderServiceResolver"/> is the host's only route to a provider-hosted service
/// (#5286): it asks every registered contributor, names no provider, and returns <c>null</c> when no
/// provider offers the service.
/// </summary>
public sealed class ProviderServiceResolverTests
{
    [Fact]
    public void Resolve_WithNoContributors_ReturnsNull()
    {
        Resolver([])
            .Resolve(ProviderServiceKinds.WebSearchMcp, "any")
            .ShouldBeNull();
    }

    [Theory]
    [InlineData("", "any")]
    [InlineData(ProviderServiceKinds.WebSearchMcp, " ")]
    public void Resolve_BlankArguments_ReturnNullWithoutAskingContributors(string kind, string instance)
    {
        var contributor = new RecordingContributor("https://a.example/svc");

        Resolver([contributor])
            .Resolve(kind, instance)
            .ShouldBeNull();

        contributor.Calls.ShouldBe(0);
    }

    [Fact]
    public void Resolve_FirstContributorByTypeNameWins_RegardlessOfRegistrationOrder()
    {
        var resolver = Resolver([new ZuluContributor(), new DecliningContributor(), new AlphaContributor()]);

        resolver.Resolve(ProviderServiceKinds.WebSearchMcp, "any").ShouldNotBeNull().Endpoint.ShouldBe("https://alpha.example");
    }

    [Fact]
    public async Task Resolve_CredentialIsResolvedAtUse_NotWhenTheBindingIsCreated()
    {
        var contributor = new RecordingContributor("https://a.example/svc");
        var binding = Resolver([contributor])
            .Resolve(ProviderServiceKinds.WebSearchMcp, "any")
            .ShouldNotBeNull();

        contributor.CredentialCalls.ShouldBe(0);
        (await binding.GetCredentialAsync(CancellationToken.None)).ShouldBe("credential");
        contributor.CredentialCalls.ShouldBe(1);
    }

    [Fact]
    public void Resolve_HandsContributorsTheHostPorts()
    {
        var host = new FakeProviderHost();
        var contributor = new RecordingContributor("https://a.example/svc");

        new ProviderServiceResolver([contributor], host, host, host).Resolve(ProviderServiceKinds.WebSearchMcp, "any");

        var context = contributor.LastContext.ShouldNotBeNull();
        context.Instances.ShouldBeSameAs(host);
        context.Endpoints.ShouldBeSameAs(host);
        context.Credentials.ShouldBeSameAs(host);
    }

    private static ProviderServiceResolver Resolver(IEnumerable<IProviderServiceContributor> contributors)
        => new(contributors, FakeProviderHost.Empty, FakeProviderHost.Empty, FakeProviderHost.Empty);

    private class FixedContributor(string endpoint) : IProviderServiceContributor
    {
        public ProviderServiceBinding? Bind(string serviceKind, string providerInstance, ProviderServiceContext context)
            => new(endpoint, _ => Task.FromResult<string?>("credential"));
    }

    private sealed class AlphaContributor() : FixedContributor("https://alpha.example");

    private sealed class ZuluContributor() : FixedContributor("https://zulu.example");

    private sealed class DecliningContributor : IProviderServiceContributor
    {
        public ProviderServiceBinding? Bind(string serviceKind, string providerInstance, ProviderServiceContext context) => null;
    }

    private sealed class RecordingContributor(string endpoint) : IProviderServiceContributor
    {
        public int Calls { get; private set; }

        public int CredentialCalls { get; private set; }

        public ProviderServiceContext? LastContext { get; private set; }

        public ProviderServiceBinding? Bind(string serviceKind, string providerInstance, ProviderServiceContext context)
        {
            Calls++;
            LastContext = context;
            return new ProviderServiceBinding(endpoint, _ =>
            {
                CredentialCalls++;
                return Task.FromResult<string?>("credential");
            });
        }
    }
}
