using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Providers.Conformance.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Core.Tests.ProviderServices;

/// <summary>
/// <see cref="ProviderServiceResolver"/> is the host's only route to a provider-hosted service
/// (#5286): it asks every registered contributor, names no provider, and returns <c>null</c> when no
/// provider offers the service or when more than one claims it.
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
    public void Resolve_SingleClaimantAmongDecliners_Binds()
    {
        var resolver = Resolver([new DecliningContributor(), new AlphaContributor(), new OtherDecliningContributor()]);

        resolver.Resolve(ProviderServiceKinds.WebSearchMcp, "any").ShouldNotBeNull().Endpoint.ShouldBe("https://alpha.example");
    }

    [Fact]
    public void Resolve_TwoContributorsClaimTheSameService_FailsClosedAndLogsBothClaimants()
    {
        var logger = new CapturingLogger();
        var resolver = Resolver([new ZuluContributor(), new DecliningContributor(), new AlphaContributor()], logger);

        resolver.Resolve(ProviderServiceKinds.WebSearchMcp, "shared").ShouldBeNull();

        var entry = logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Error);
        entry.Message.ShouldContain(typeof(AlphaContributor).FullName!);
        entry.Message.ShouldContain(typeof(ZuluContributor).FullName!);
        entry.Message.ShouldContain(ProviderServiceKinds.WebSearchMcp);
        entry.Message.ShouldContain("shared");
    }

    [Fact]
    public void Resolve_ContributorsClaimingDifferentInstances_EachBindTheirOwn()
    {
        var logger = new CapturingLogger();
        var resolver = Resolver(
            [new InstanceContributor("north", "https://north.example"), new OtherInstanceContributor("south", "https://south.example")],
            logger);

        resolver.Resolve(ProviderServiceKinds.WebSearchMcp, "north").ShouldNotBeNull().Endpoint.ShouldBe("https://north.example");
        resolver.Resolve(ProviderServiceKinds.WebSearchMcp, "south").ShouldNotBeNull().Endpoint.ShouldBe("https://south.example");
        logger.Entries.ShouldBeEmpty();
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

        new ProviderServiceResolver([contributor], host, host, host, NullLogger<ProviderServiceResolver>.Instance).Resolve(ProviderServiceKinds.WebSearchMcp, "any");

        var context = contributor.LastContext.ShouldNotBeNull();
        context.Instances.ShouldBeSameAs(host);
        context.Endpoints.ShouldBeSameAs(host);
        context.Credentials.ShouldBeSameAs(host);
    }

    private static ProviderServiceResolver Resolver(
        IEnumerable<IProviderServiceContributor> contributors,
        ILogger<ProviderServiceResolver>? logger = null)
        => new(
            contributors,
            FakeProviderHost.Empty,
            FakeProviderHost.Empty,
            FakeProviderHost.Empty,
            logger ?? NullLogger<ProviderServiceResolver>.Instance);

    private class FixedContributor(string endpoint) : IProviderServiceContributor
    {
        public ProviderServiceBinding? Bind(string serviceKind, string providerInstance, ProviderServiceContext context)
            => new(endpoint, _ => Task.FromResult<string?>("credential"));
    }

    private sealed class AlphaContributor() : FixedContributor("https://alpha.example");

    private sealed class ZuluContributor() : FixedContributor("https://zulu.example");

    private class DecliningContributor : IProviderServiceContributor
    {
        public ProviderServiceBinding? Bind(string serviceKind, string providerInstance, ProviderServiceContext context) => null;
    }

    private sealed class OtherDecliningContributor : DecliningContributor;

    private class InstanceContributor(string instance, string endpoint) : IProviderServiceContributor
    {
        public ProviderServiceBinding? Bind(string serviceKind, string providerInstance, ProviderServiceContext context)
            => providerInstance == instance ? new(endpoint, _ => Task.FromResult<string?>("credential")) : null;
    }

    private sealed class OtherInstanceContributor(string instance, string endpoint) : InstanceContributor(instance, endpoint);

    private sealed class CapturingLogger : ILogger<ProviderServiceResolver>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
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
