using System.IO.Abstractions.TestingHelpers;
using BotNexus.Agent.Providers.Core.ModelFamilies;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Agents;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Contracts.Memory;
using BotNexus.Gateway.Context;
using BotNexus.Gateway.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;

namespace BotNexus.Gateway.Tests.Agents;

/// <summary>
/// A registered <see cref="IContextContributor"/> must actually reach the assembled system prompt
/// (#3667, acceptance criterion 2).
/// </summary>
/// <remarks>
/// <para>
/// Every assertion here goes <b>through the composer</b> - <see cref="SystemContextBuilder.Build"/>
/// and <see cref="WorkspaceContextBuilder"/> - never through <see cref="ContextPipeline"/> directly.
/// That distinction is the whole point of this file: <c>ContextPipeline</c> already honoured
/// contributors correctly in isolation before #3667, and <c>PromptPrimitivesTests</c> already
/// covered it. A pipeline-level test would have passed on the broken tree and proved nothing. The
/// defect was that the sole production composer never called <c>AddContributors</c>, so only a
/// composer-level assertion can detect it or its regression.
/// </para>
/// </remarks>
public sealed class PromptContributorWiringTests
{
    private const string ContributionMarker = "CONTRIBUTED-BY-EXTENSION-3667";

    /// <summary>
    /// The direct-composer assertion: hand the builder a contributor and its lines must appear.
    /// </summary>
    [Fact]
    public void RegisteredContributor_ReachesTheAssembledSystemContext()
    {
        var prompt = SystemContextBuilder.Build(BuildParams(
            new TestContributor(500, "Extension Block", [ContributionMarker])));

        prompt.ShouldContain("## Extension Block");
        prompt.ShouldContain(
            ContributionMarker,
            Case.Sensitive,
            "A contributor handed to SystemContextBuilder must reach the assembled prompt. Before " +
            "#3667 the builder never called ContextPipeline.AddContributors, so this content was " +
            "silently dropped with no error and no log line.");
    }

    /// <summary>
    /// Anti-vacuity for the assertion above: the marker must be absent when no contributor is
    /// supplied, or the test would pass on any prompt containing arbitrary text.
    /// </summary>
    [Fact]
    public void WithNoContributors_TheMarkerIsAbsentAndThePromptStillBuilds()
    {
        var prompt = SystemContextBuilder.Build(BuildParams());

        prompt.ShouldNotContain(ContributionMarker);
        prompt.ShouldNotBeNullOrWhiteSpace(
            "Supplying no contributors must remain a no-op, not an empty prompt.");
    }

    /// <summary>
    /// Legacy contributors retain their mutual ordering, but no longer enter the stable prefix
    /// without an explicit ownership/placement contract.
    /// </summary>
    [Fact]
    public void ContributorPriority_OrdersAgainstBuiltInSections()
    {
        var prompt = SystemContextBuilder.Build(BuildParams(
            new TestContributor(5, "Early", ["EARLY-3667"]),
            new TestContributor(9000, "Late", ["LATE-3667"])));

        var early = prompt.IndexOf("EARLY-3667", StringComparison.Ordinal);
        var runtime = prompt.IndexOf("<runtime>", StringComparison.Ordinal);
        var late = prompt.IndexOf("LATE-3667", StringComparison.Ordinal);

        early.ShouldBeGreaterThanOrEqualTo(0);
        runtime.ShouldBeGreaterThanOrEqualTo(0, "Sanity: the runtime block must be present.");
        late.ShouldBeGreaterThanOrEqualTo(0);

        early.ShouldBeGreaterThan(runtime, "Undeclared extension content belongs in the dynamic context.");
        late.ShouldBeGreaterThan(runtime, "A contributor priced above every section key renders last.");
        early.ShouldBeLessThan(late);
    }

    /// <summary>
    /// A contributor whose <c>ShouldInclude</c> returns false contributes nothing. This proves the
    /// wiring hands the real <see cref="ContextResolutionContext"/> through rather than short-circuiting it.
    /// </summary>
    [Fact]
    public void ContributorThatOptsOut_ContributesNothing()
    {
        var prompt = SystemContextBuilder.Build(BuildParams(
            new TestContributor(500, "Excluded", [ContributionMarker], include: false)));

        prompt.ShouldNotContain(ContributionMarker);
    }

    /// <summary>
    /// The end-to-end assertion: a contributor registered in a real DI container reaches the prompt
    /// through <see cref="WorkspaceContextBuilder"/>, which is the production collection site. This
    /// is the clause-2 proof - the previous tests show the builder honours contributors it is
    /// given, this one shows something actually gives them to it.
    /// </summary>
    [Fact]
    public async Task ContributorRegisteredInDi_ReachesThePromptThroughWorkspaceContextBuilder()
    {
        var workspacePath = Path.Combine(Path.GetTempPath(), "bn-3667-" + Guid.NewGuid().ToString("N"), "workspace");
        var homePath = Path.Combine(Path.GetTempPath(), "bn-3667-home-" + Guid.NewGuid().ToString("N"));
        var fileSystem = new MockFileSystem();
        fileSystem.Directory.CreateDirectory(workspacePath);
        fileSystem.Directory.CreateDirectory(homePath);

        var workspaceManager = new MemoryInjectionToolPolicyTests.StubWorkspaceManager(workspacePath);

        var services = new ServiceCollection();
        services.AddSingleton<IContextContributor>(
            new TestContributor(500, "Extension Block", [ContributionMarker]));
        using var provider = services.BuildServiceProvider();

        // Resolve the contract from a real container, exactly as the composition root does. The
        // point under test is that WorkspaceContextBuilder accepts the resolved set and threads it
        // to the builder - not that ServiceCollection can round-trip a singleton.
        var builder = new WorkspaceContextBuilder(
            workspaceManager,
            fileSystem,
            new BotNexusHome(fileSystem, homePath),
            Substitute.For<IConversationStore>(),
            Substitute.For<ISessionStore>(),
            new NotSupportedMemoryFactory(),
            new DefaultToolPolicyProvider(
                new StaticOptionsMonitor<PlatformConfig>(new PlatformConfig()),
                NullLogger<DefaultToolPolicyProvider>.Instance),
            provider.GetServices<IContextContributor>());

        var prompt = await builder.BuildSystemContextAsync(
            new AgentDescriptor
            {
                AgentId = AgentId.From("contributor-agent"),
                DisplayName = "Contributor Agent",
                ModelId = "test-model",
                ApiProvider = "test-provider"
            },
            executionContext: null);

        prompt.ShouldContain(
            ContributionMarker,
            Case.Sensitive,
            "An IContextContributor resolved from the container must reach the prompt assembled by " +
            "WorkspaceContextBuilder. This is the production path #3667 wired; without the " +
            "AddContributors call it is silently dropped.");
    }

    /// <summary>
    /// The provider-family fallback (#3104) reaches instruction-file variant selection through the
    /// DI-selected constructor: a vanity model id served by a provider instance whose package
    /// declares a family loads that family's variant, and without the declaration the base file
    /// stays in force.
    /// </summary>
    [Theory]
    [InlineData(true, "COPILOT-AGENTS", "BASE-AGENTS")]
    [InlineData(false, "BASE-AGENTS", "COPILOT-AGENTS")]
    public async Task ProviderFamilyHint_SelectsTheFamilyVariant_ForAVanityModelId(
        bool withHint,
        string expected,
        string unexpected)
    {
        var workspacePath = Path.Combine(Path.GetTempPath(), "bn-5290-" + Guid.NewGuid().ToString("N"), "workspace");
        var homePath = Path.Combine(Path.GetTempPath(), "bn-5290-home-" + Guid.NewGuid().ToString("N"));
        var fileSystem = new MockFileSystem();
        fileSystem.Directory.CreateDirectory(homePath);
        fileSystem.Directory.CreateDirectory(workspacePath);
        fileSystem.File.WriteAllText(Path.Combine(workspacePath, "AGENTS.md"), "BASE-AGENTS");
        fileSystem.File.WriteAllText(Path.Combine(workspacePath, "AGENTS.copilot.md"), "COPILOT-AGENTS");

        var builder = new WorkspaceContextBuilder(
            new MemoryInjectionToolPolicyTests.StubWorkspaceManager(workspacePath),
            fileSystem,
            new BotNexusHome(fileSystem, homePath),
            Substitute.For<IConversationStore>(),
            Substitute.For<ISessionStore>(),
            new NotSupportedMemoryFactory(),
            new DefaultToolPolicyProvider(
                new StaticOptionsMonitor<PlatformConfig>(new PlatformConfig()),
                NullLogger<DefaultToolPolicyProvider>.Instance),
            [],
            providerFamilyHints: withHint ? new ProviderModelFamilyHints([new VendorFamilyHint()], NullLogger<ProviderModelFamilyHints>.Instance) : null);

        var prompt = await builder.BuildSystemContextAsync(
            new AgentDescriptor
            {
                AgentId = AgentId.From("family-agent"),
                DisplayName = "Family Agent",
                ModelId = "house-blend-v2",
                ApiProvider = "vendor-x"
            },
            executionContext: null);

        prompt.ShouldContain(expected);
        prompt.ShouldNotContain(unexpected);
    }

    private sealed class VendorFamilyHint : IProviderModelFamilyHint
    {
        public string? FamilyFor(string providerId) => providerId == "vendor-x" ? ModelFamilyDetector.Copilot : null;
    }

    /// <summary>
    /// The composition root must actually SELECT the contributor-aware constructor. Everything
    /// above proves the code path works when the constructor is used; this proves the container
    /// uses it. A wiring reachable only by a constructor DI never picks is the same silent
    /// no-contribution defect in a new place.
    /// </summary>
    [Fact]
    public void ContainerConstruction_SelectsTheContributorAwareConstructor()
    {
        var contributorConstructors = typeof(WorkspaceContextBuilder)
            .GetConstructors()
            .Where(c => c.GetParameters()
                .Any(p => p.ParameterType == typeof(IEnumerable<IContextContributor>)))
            .ToList();

        contributorConstructors.Count.ShouldBe(
            1,
            "Exactly one constructor takes the contributor set. More than one makes DI's " +
            "greediest-satisfiable choice ambiguous.");

        var contributorCtor = contributorConstructors[0];
        var widest = typeof(WorkspaceContextBuilder)
            .GetConstructors()
            .OrderByDescending(c => c.GetParameters().Length)
            .First();

        widest.ShouldBe(
            contributorCtor,
            "Microsoft.Extensions.DependencyInjection selects the constructor with the most " +
            "parameters it can satisfy. IEnumerable<T> is always satisfiable, so the contributor " +
            "constructor must remain the widest or the container will silently choose a narrower " +
            "one and contributors will stop reaching the prompt - exactly the #3667 defect.");
    }

    private static SystemContextParams BuildParams(params IContextContributor[] contributors) => new()
    {
        WorkspaceDir = Path.Combine(Path.GetTempPath(), "bn-3667-workspace"),
        ToolNames = ["read", "write", "shell"],
        SystemContextMode = SystemContextMode.Full,
        Runtime = new ContextRuntimeInfo
        {
            AgentId = "test-agent",
            Channel = "signalr"
        },
        ContextContributors = contributors
    };

    private sealed class TestContributor(
        int priority,
        string heading,
        IReadOnlyList<string> lines,
        bool include = true) : IContextContributor
    {
        public ContextSectionKind? Target => null;

        public int Priority => priority;

        public bool ShouldInclude(ContextResolutionContext context) => include;

        public ContextContribution GetContribution(ContextResolutionContext context) => new()
        {
            SectionHeading = heading,
            Lines = lines
        };
    }
}

/// <summary>
/// Memory is irrelevant to contributor wiring. Throwing <see cref="NotSupportedException"/> is the
/// documented "provider not registered" signal that <c>WorkspaceContextBuilder</c> already handles
/// by falling through to file-based loading, so this keeps SQLite and the memory stack entirely
/// out of a test about prompt composition.
/// </summary>
file sealed class NotSupportedMemoryFactory : IAgentMemoryFactory
{
    public IAgentMemory Create(string agentId, string? providerName = null)
        => throw new NotSupportedException("No memory provider is registered for this test.");

    public IReadOnlyList<string> GetRegisteredProviders() => [];
}

file sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue => value;

    public T Get(string? name) => value;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
