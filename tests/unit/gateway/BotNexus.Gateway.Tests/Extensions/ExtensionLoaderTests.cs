using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Text.Json;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Gateway.Abstractions.Activity;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Channels;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Extensions;
using BotNexus.Gateway.Abstractions.Events;
using BotNexus.Gateway.Abstractions.Hooks;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Agents;
using BotNexus.Gateway.Dispatching;
using BotNexus.Gateway.Extensions;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Hooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.IO.Abstractions;

namespace BotNexus.Gateway.Tests.Extensions;

public sealed class ExtensionLoaderTests : IDisposable
{
    private readonly string _rootPath;

    public ExtensionLoaderTests()
    {
        _rootPath = Path.Combine(Path.GetTempPath(), "botnexus-extension-loader-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_rootPath);
    }

    [Fact]
    public async Task DiscoverAsync_ReturnsValidExtensions_AndSkipsMissingOrInvalidManifests()
    {
        var valid = Path.Combine(_rootPath, "valid");
        Directory.CreateDirectory(valid);
        await File.WriteAllTextAsync(Path.Combine(valid, "botnexus-extension.json"), JsonSerializer.Serialize(new ExtensionManifest
        {
            Id = "valid-extension",
            Name = "Valid",
            Version = "1.0.0",
            EntryAssembly = "entry.dll",
            ExtensionTypes = ["channel"]
        }));
        await File.WriteAllTextAsync(Path.Combine(valid, "entry.dll"), "placeholder");

        var missingManifest = Path.Combine(_rootPath, "missing-manifest");
        Directory.CreateDirectory(missingManifest);

        var invalid = Path.Combine(_rootPath, "invalid");
        Directory.CreateDirectory(invalid);
        await File.WriteAllTextAsync(Path.Combine(invalid, "botnexus-extension.json"), """{"id":"","name":"Broken","version":"1.0.0"}""");

        var loader = CreateLoader(new ServiceCollection());

        var discovered = await loader.DiscoverAsync(_rootPath);

        discovered.ShouldHaveSingleItem();
        discovered[0].Manifest.Id.ShouldBe("valid-extension");
    }

    [Fact]
    public async Task DiscoverAsync_RejectsUnknownConfigurationScope()
    {
        var extensionDirectory = Path.Combine(_rootPath, "bad-scope");
        Directory.CreateDirectory(extensionDirectory);
        await File.WriteAllTextAsync(Path.Combine(extensionDirectory, "entry.dll"), "placeholder");
        await File.WriteAllTextAsync(Path.Combine(extensionDirectory, "botnexus-extension.json"),
            """{"id":"bad-scope","name":"Bad scope","version":"1.0.0","entryAssembly":"entry.dll","extensionTypes":["tool"],"configurationScopes":["tenant"],"configSchema":[{"id":"enabled"}]}""");

        var discovered = await CreateLoader(new ServiceCollection()).DiscoverAsync(_rootPath);

        discovered.ShouldNotContain(item => item.Manifest.Id == "bad-scope");
    }

    [Fact]
    public async Task DiscoverAsync_RejectsNumericConfigurationScope()
    {
        var extensionDirectory = Path.Combine(_rootPath, "numeric-scope");
        Directory.CreateDirectory(extensionDirectory);
        await File.WriteAllTextAsync(Path.Combine(extensionDirectory, "entry.dll"), "placeholder");
        await File.WriteAllTextAsync(Path.Combine(extensionDirectory, "botnexus-extension.json"),
            """{"id":"numeric-scope","name":"Numeric scope","version":"1.0.0","entryAssembly":"entry.dll","extensionTypes":["tool"],"configurationScopes":[0],"configSchema":[{"id":"enabled"}]}""");

        var discovered = await CreateLoader(new ServiceCollection()).DiscoverAsync(_rootPath);

        discovered.ShouldNotContain(item => item.Manifest.Id == "numeric-scope");
    }

    [Fact]
    public async Task DiscoverAsync_AllowsMediaHandlerExtensionType()
    {
        var mediaHandler = Path.Combine(_rootPath, "media-handler");
        Directory.CreateDirectory(mediaHandler);
        await File.WriteAllTextAsync(Path.Combine(mediaHandler, "entry.dll"), "placeholder");
        await File.WriteAllTextAsync(Path.Combine(mediaHandler, "botnexus-extension.json"), JsonSerializer.Serialize(new ExtensionManifest
        {
            Id = "media-handler-extension",
            Name = "Media Handler",
            Version = "1.0.0",
            EntryAssembly = "entry.dll",
            ExtensionTypes = ["media-handler"]
        }));

        var loader = CreateLoader(new ServiceCollection());

        var discovered = await loader.DiscoverAsync(_rootPath);

        discovered.ShouldContain(x => x.Manifest.Id == "media-handler-extension");
    }

    [Fact]
    public async Task LoadAsync_RegistersDiscoveredTypes_InCollectibleAssemblyLoadContext_AndSupportsUnload()
    {
        var extensionDirectory = Path.Combine(_rootPath, "telegram-extension");
        Directory.CreateDirectory(extensionDirectory);

        var telegramAssembly = ResolveTelegramAssemblyPath();
        var copiedAssemblyName = Path.GetFileName(telegramAssembly);
        File.Copy(telegramAssembly, Path.Combine(extensionDirectory, copiedAssemblyName), overwrite: true);

        await File.WriteAllTextAsync(Path.Combine(extensionDirectory, "botnexus-extension.json"), JsonSerializer.Serialize(new ExtensionManifest
        {
            Id = "telegram-extension",
            Name = "Telegram Extension",
            Version = "1.0.0",
            EntryAssembly = copiedAssemblyName,
            ExtensionTypes = ["channel"]
        }));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        var loader = CreateLoader(services);
        var discovered = await loader.DiscoverAsync(_rootPath);

        var result = await loader.LoadAsync(discovered.Single());

        result.Success.ShouldBeTrue();
        result.RegisteredServices.ShouldContain(service => service.StartsWith("IChannelAdapter->", StringComparison.Ordinal));
        var adapterDescriptor = services.Single(d => d.ServiceType == typeof(IChannelAdapter));
        adapterDescriptor.ImplementationFactory.ShouldNotBeNull(
            "the channel contract should alias the concrete singleton shared by all implemented contracts");
        var concreteDescriptor = services.Single(d =>
            d.ServiceType != typeof(IChannelAdapter)
            && d.ServiceType == d.ImplementationType
            && typeof(IChannelAdapter).IsAssignableFrom(d.ServiceType));
        var implementationType = concreteDescriptor.ImplementationType
            ?? throw new InvalidOperationException("Expected concrete implementation type.");
        implementationType.FullName.ShouldNotBeNull();
        var fullName = implementationType.FullName ?? throw new InvalidOperationException("Expected implementation full name.");
        fullName.ShouldContain("TelegramChannelAdapter");

        var loadContext = AssemblyLoadContext.GetLoadContext(implementationType.Assembly);
        loadContext.ShouldNotBeNull();
        var context = loadContext ?? throw new InvalidOperationException("Expected load context.");
        context.IsCollectible.ShouldBeTrue();
        loadContext.ShouldNotBe(AssemblyLoadContext.Default);

        using (var provider = services.BuildServiceProvider())
        {
            var channelAdapter = provider.GetRequiredService<IChannelAdapter>();
            var eventSink = provider.GetRequiredService<IConversationEventSink>();
            eventSink.ShouldBeSameAs(channelAdapter,
                "multi-contract channel implementations must be one singleton, not one instance per contract");
        }

        loader.GetLoaded().Where(x => x.ExtensionId == "telegram-extension").ShouldHaveSingleItem();
        await loader.UnloadAsync("telegram-extension");
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        loader.GetLoaded().ShouldBeEmpty();
    }

    [Fact]
    public async Task LoadAsync_WithBadAssembly_ReturnsFailure()
    {
        var extensionDirectory = Path.Combine(_rootPath, "bad-assembly");
        Directory.CreateDirectory(extensionDirectory);

        await File.WriteAllTextAsync(Path.Combine(extensionDirectory, "not-an-assembly.dll"), "this is not a dll");
        await File.WriteAllTextAsync(Path.Combine(extensionDirectory, "botnexus-extension.json"), JsonSerializer.Serialize(new ExtensionManifest
        {
            Id = "bad-assembly",
            Name = "Bad Assembly",
            Version = "1.0.0",
            EntryAssembly = "not-an-assembly.dll",
            ExtensionTypes = ["channel"]
        }));

        var loader = CreateLoader(new ServiceCollection());
        var discovered = await loader.DiscoverAsync(_rootPath);

        var result = await loader.LoadAsync(discovered.Single(x => x.Manifest.Id == "bad-assembly"));

        result.Success.ShouldBeFalse();
        result.Error.ShouldNotBeNullOrWhiteSpace();
    }

    /// <summary>
    /// A provider module that throws after registering part of its services must fail the load and
    /// leave the host container exactly as it was, applied marker included, so the provider is
    /// neither reported as loaded nor half-configured.
    /// </summary>
    [Fact]
    public async Task LoadAsync_ProviderModuleThrowsAfterRegistering_FailsAndRollsBackItsRegistrations()
    {
        var extensionDirectory = Path.Combine(_rootPath, "throwing-provider");
        Directory.CreateDirectory(extensionDirectory);
        const string assemblyName = "Acme.ThrowingProviderModule";
        EmitThrowingProviderModule(assemblyName, Path.Combine(extensionDirectory, assemblyName + ".dll"));
        await File.WriteAllTextAsync(Path.Combine(extensionDirectory, "botnexus-extension.json"), JsonSerializer.Serialize(new ExtensionManifest
        {
            Id = "throwing-provider",
            Name = "Throwing Provider",
            Version = "1.0.0",
            EntryAssembly = assemblyName + ".dll",
            ExtensionTypes = ["tool"]
        }));

        var services = new ServiceCollection();
        services.AddLogging();
        var before = services.ToList();
        var loader = CreateLoader(services);
        var discovered = await loader.DiscoverAsync(_rootPath);

        var result = await loader.LoadAsync(discovered.Single(x => x.Manifest.Id == "throwing-provider"));

        result.Success.ShouldBeFalse();
        result.Error.ShouldBe("module failed after registering");
        services.ShouldBe(before);
        services.ShouldNotContain(d => d.ServiceType == typeof(IProviderModule));
        services.ShouldNotContain(d => d.ServiceType == typeof(Uri));
        loader.GetLoaded().ShouldBeEmpty();
    }
    [Fact]
    public async Task DiscoverAsync_WithMissingEntryAssembly_SkipsExtension()
    {
        var extensionDirectory = Path.Combine(_rootPath, "missing-entry");
        Directory.CreateDirectory(extensionDirectory);
        await File.WriteAllTextAsync(Path.Combine(extensionDirectory, "botnexus-extension.json"), JsonSerializer.Serialize(new ExtensionManifest
        {
            Id = "missing-entry",
            Name = "Missing Entry",
            Version = "1.0.0",
            EntryAssembly = "missing.dll",
            ExtensionTypes = ["channel"]
        }));

        var loader = CreateLoader(new ServiceCollection());

        var discovered = await loader.DiscoverAsync(_rootPath);

        discovered.ShouldNotContain(x => x.Manifest.Id == "missing-entry");
    }

    [Fact]
    public async Task LoadAsync_SignalRExtension_HubType_ActivatesFromBuiltProvider()
    {
        var extensionDirectory = Path.Combine(_rootPath, "signalr-extension");
        Directory.CreateDirectory(extensionDirectory);
        CopySignalRExtensionArtifacts(extensionDirectory);

        await File.WriteAllTextAsync(Path.Combine(extensionDirectory, "botnexus-extension.json"), JsonSerializer.Serialize(new ExtensionManifest
        {
            Id = "botnexus-signalr",
            Name = "SignalR Channel",
            Version = "1.0.0",
            EntryAssembly = "BotNexus.Extensions.Channels.SignalR.dll",
            ExtensionTypes = ["channel", "endpoint-contributor"]
        }));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Mock.Of<IAgentSupervisor>());
        services.AddSingleton(Mock.Of<IAgentRegistry>());
        services.AddSingleton(Mock.Of<ISessionStore>());
        services.AddSingleton(Mock.Of<IChannelDispatcher>());
        services.AddSingleton(Mock.Of<IInboundMessageOrchestrator>());
        services.AddSingleton(Mock.Of<IActivityBroadcaster>());
        services.AddSingleton(Mock.Of<ISessionCompactor>());
        services.AddSingleton(Mock.Of<ISessionCompactionCoordinator>());
        services.AddSingleton(Mock.Of<ISessionWarmupService>());
        services.AddSingleton(Mock.Of<IConversationDispatcher>());
        services.AddSingleton(Mock.Of<IConversationRouter>());
        services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<CompactionOptions>>(
            new TestOptionsMonitor<CompactionOptions>(new CompactionOptions()));

        var loader = CreateLoader(services);
        var discovered = await loader.DiscoverAsync(_rootPath);
        var loadResult = await loader.LoadAsync(discovered.Single(x => x.Manifest.Id == "botnexus-signalr"));

        loadResult.Success.ShouldBeTrue(loadResult.Error);

        var endpointContributor = services
            .Where(descriptor => descriptor.ServiceType == typeof(IEndpointContributor))
            .Select(descriptor => descriptor.ImplementationType)
            .LastOrDefault(type => type?.Assembly.GetName().Name == "BotNexus.Extensions.Channels.SignalR");

        endpointContributor.ShouldNotBeNull("dynamic SignalR extension should register endpoint contributors from the extension assembly");

        var hubType = endpointContributor!.Assembly.GetType("BotNexus.Extensions.Channels.SignalR.GatewayHub");
        hubType.ShouldNotBeNull("GatewayHub should be loadable from the dynamic SignalR extension assembly");

        using var provider = services.BuildServiceProvider();

        Should.NotThrow(() => ActivatorUtilities.CreateInstance(provider, hubType!));
    }

    [Fact]
    public async Task LoadAsync_SignalRExtension_RegistersHubAuthorizationPolicyAndUserIdProvider()
    {
        var extensionDirectory = Path.Combine(_rootPath, "signalr-extension");
        Directory.CreateDirectory(extensionDirectory);
        CopySignalRExtensionArtifacts(extensionDirectory);

        await File.WriteAllTextAsync(Path.Combine(extensionDirectory, "botnexus-extension.json"), JsonSerializer.Serialize(new ExtensionManifest
        {
            Id = "botnexus-signalr",
            Name = "SignalR Channel",
            Version = "1.0.0",
            EntryAssembly = "BotNexus.Extensions.Channels.SignalR.dll",
            ExtensionTypes = ["channel", "endpoint-contributor"]
        }));

        var services = new ServiceCollection();
        services.AddLogging();

        var loader = CreateLoader(services);
        var discovered = await loader.DiscoverAsync(_rootPath);
        var loadResult = await loader.LoadAsync(discovered.Single(x => x.Manifest.Id == "botnexus-signalr"));

        loadResult.Success.ShouldBeTrue(loadResult.Error);

        // The claims-based IUserIdProvider must override SignalR's connection-id default.
        var userIdProvider = services
            .Where(descriptor => descriptor.ServiceType == typeof(Microsoft.AspNetCore.SignalR.IUserIdProvider))
            .Select(descriptor => descriptor.ImplementationType)
            .LastOrDefault(type => type?.FullName == "BotNexus.Extensions.Channels.SignalR.ClaimsUserIdProvider");

        userIdProvider.ShouldNotBeNull(
            "SignalR extension load should register ClaimsUserIdProvider as the IUserIdProvider");

        // The hub's [Authorize(Policy = "SignalRHubAuth")] attribute requires the named policy to
        // be registered, otherwise AuthorizationMiddleware throws and negotiate returns HTTP 500.
        using var provider = services.BuildServiceProvider();
        var policyProvider = provider.GetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationPolicyProvider>();
        var policy = await policyProvider.GetPolicyAsync("SignalRHubAuth");

        policy.ShouldNotBeNull(
            "SignalR extension load should register the 'SignalRHubAuth' authorization policy required by GatewayHub");
    }

    [Theory]
    [InlineData("""{"id":"botnexus-skills","enabled":false}""")]
    [InlineData("""{"Id":"BOTNEXUS-SKILLS","Enabled":false}""")]
    public async Task CoreSkillsUpgrade_DisabledManifestPreservesOptOutAndLogsMalformedUnrelatedManifest(string manifest)
    {
        var extensionRoot = Path.Combine(_rootPath, "extensions");
        var legacyDirectory = Path.Combine(extensionRoot, "skills");
        var brokenDirectory = Path.Combine(extensionRoot, "broken");
        Directory.CreateDirectory(legacyDirectory);
        Directory.CreateDirectory(brokenDirectory);
        await File.WriteAllTextAsync(Path.Combine(legacyDirectory, "botnexus-extension.json"),
            manifest);
        await File.WriteAllTextAsync(Path.Combine(brokenDirectory, "botnexus-extension.json"), "{invalid");
        var path = Path.Combine(_rootPath, "config.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            gateway = new { extensionLoader = new { path = extensionRoot, enabled = true } },
            agents = new { defaults = new { extensions = new Dictionary<string, object>
                { ["botnexus-skills"] = new { enabled = true, allowSkillCreation = false } } } }
        }));
        var warnings = new List<string>();

        await CoreSkillsUpgrade.ApplyAsync(path, new FileSystem(), DeployedProviderAuth.Validator(), (_, manifestPath) => warnings.Add(manifestPath));

        warnings.ShouldBe([Path.Combine(brokenDirectory, "botnexus-extension.json")]);
        using var migrated = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var defaults = migrated.RootElement.GetProperty("agents").GetProperty("defaults");
        defaults.GetProperty("skills").GetProperty("enabled").GetBoolean().ShouldBeFalse();
        defaults.GetProperty("skills").GetProperty("allowSkillCreation").GetBoolean().ShouldBeFalse();
        defaults.GetProperty("extensions").TryGetProperty("botnexus-skills", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task RetiredSkillsExtension_IsNeitherDiscoveredNorLoaded()
    {
        var extensionDirectory = Path.Combine(_rootPath, "skills-extension");
        Directory.CreateDirectory(extensionDirectory);
        var manifest = new ExtensionManifest
        {
            Id = "botnexus-skills",
            Name = "Skills Manager",
            Version = "1.0.0",
            EntryAssembly = "BotNexus.Skills.dll",
            ExtensionTypes = ["tool", "command"]
        };
        await File.WriteAllTextAsync(Path.Combine(extensionDirectory, "botnexus-extension.json"), JsonSerializer.Serialize(manifest));

        var workspacePath = Path.Combine(_rootPath, "workspace");
        Directory.CreateDirectory(workspacePath);

        var services = CreateSkillsServices(workspacePath, CreateDescriptor());
        var loader = CreateLoader(services);
        var discovered = await loader.DiscoverAsync(_rootPath);

        discovered.ShouldNotContain(x => x.Manifest.Id == "botnexus-skills");
        var loadResult = await loader.LoadAsync(new ExtensionInfo
        {
            Manifest = manifest,
            DirectoryPath = extensionDirectory,
            ManifestPath = Path.Combine(extensionDirectory, "botnexus-extension.json"),
            EntryAssemblyPath = Path.Combine(extensionDirectory, manifest.EntryAssembly)
        });

        loadResult.Success.ShouldBeFalse();
        loadResult.Error.ShouldNotBeNull().ShouldContain("built into core");
    }

    [Fact]
    public async Task BuildSystemContextAsync_WithCoreSkills_AppendsSkillsContextWithoutAnExtension()
    {
        var workspacePath = Path.Combine(_rootPath, "workspace");
        Directory.CreateDirectory(workspacePath);
        await File.WriteAllTextAsync(Path.Combine(workspacePath, "AGENTS.md"), "AGENTS");

        var userProfile = Path.Combine(_rootPath, "user");
        var skillPath = Path.Combine(userProfile, ".botnexus", "skills", "calendar-interaction");
        Directory.CreateDirectory(skillPath);
        await File.WriteAllTextAsync(Path.Combine(skillPath, "SKILL.md"), """
            ---
            name: calendar-interaction
            description: Calendar triage guidance
            ---
            Use this skill for meeting cleanup.
            """);

        var descriptor = CreateDescriptor();
        var workspaceManager = new StubWorkspaceManager(workspacePath);
        var services = CreateSkillsServices(workspacePath, descriptor);
        services.AddLogging();
        services.AddSingleton<IFileSystem>(new FileSystem());
        services.AddSingleton(new BotNexusHome(new FileSystem(), Path.Combine(userProfile, ".botnexus")));
        services.AddBotNexusGateway();
        using var provider = services.BuildServiceProvider();
        var hookDispatcher = provider.GetRequiredService<IHookDispatcher>();
        var initializer = ActivatorUtilities.CreateInstance<HookDispatcherInitializer>(provider);
        await initializer.StartAsync(CancellationToken.None);

        var builder = new WorkspaceContextBuilder(
            workspaceManager,
            new FileSystem(),
            hookDispatcher);

        var prompt = await builder.BuildSystemContextAsync(descriptor);

        prompt.ShouldContain("<!-- SKILLS_CONTEXT -->");
        prompt.ShouldContain("## Skills Available (not loaded)");
        prompt.ShouldContain("calendar-interaction");
    }

    private static AssemblyLoadContextExtensionLoader CreateLoader(IServiceCollection services)
        => new(services, new HookDispatcher(), NullLogger<AssemblyLoadContextExtensionLoader>.Instance, new FileSystem());

    private static AssemblyLoadContextExtensionLoader CreateLoader(IServiceCollection services, IHookDispatcher hookDispatcher)
        => new(services, hookDispatcher, NullLogger<AssemblyLoadContextExtensionLoader>.Instance, new FileSystem());

    // Emits an extension assembly whose provider module registers a service and then throws, without a
    // compiler dependency: ConfigureServices(builder) => { builder.Services.AddSingleton(typeof(Uri), typeof(Uri)); throw ...; }.
    private static void EmitThrowingProviderModule(string assemblyName, string path)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(assemblyName), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule(assemblyName)
            .DefineType("Acme.ThrowingProviderModule", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed);
        type.AddInterfaceImplementation(typeof(IProviderModule));
        type.DefineDefaultConstructor(MethodAttributes.Public);

        var contract = typeof(IProviderModule).GetMethod(nameof(IProviderModule.ConfigureServices))
            ?? throw new InvalidOperationException("IProviderModule.ConfigureServices not found.");
        var method = type.DefineMethod(
            contract.Name,
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
            typeof(void),
            [typeof(IProviderModuleBuilder)]);
        var getServices = typeof(IProviderModuleBuilder).GetProperty(nameof(IProviderModuleBuilder.Services))?.GetMethod
            ?? throw new InvalidOperationException("IProviderModuleBuilder.Services not found.");
        var getTypeFromHandle = typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle), [typeof(RuntimeTypeHandle)])
            ?? throw new InvalidOperationException("Type.GetTypeFromHandle not found.");
        var addSingleton = typeof(ServiceCollectionServiceExtensions).GetMethod(
                nameof(ServiceCollectionServiceExtensions.AddSingleton), [typeof(IServiceCollection), typeof(Type), typeof(Type)])
            ?? throw new InvalidOperationException("AddSingleton(Type, Type) not found.");
        var exception = typeof(InvalidOperationException).GetConstructor([typeof(string)])
            ?? throw new InvalidOperationException("InvalidOperationException(string) not found.");

        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, getServices);
        il.Emit(OpCodes.Ldtoken, typeof(Uri));
        il.Emit(OpCodes.Call, getTypeFromHandle);
        il.Emit(OpCodes.Ldtoken, typeof(Uri));
        il.Emit(OpCodes.Call, getTypeFromHandle);
        il.Emit(OpCodes.Call, addSingleton);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldstr, "module failed after registering");
        il.Emit(OpCodes.Newobj, exception);
        il.Emit(OpCodes.Throw);
        type.DefineMethodOverride(method, contract);

        type.CreateType();
        assembly.Save(path);
    }
    private static string ResolveTelegramAssemblyPath()
    {
        var localCopy = Path.Combine(AppContext.BaseDirectory, "BotNexus.Extensions.Channels.Telegram.dll");
        if (File.Exists(localCopy))
            return localCopy;

        var root = FindRepositoryRoot();
        var fallback = Path.Combine(root, "src", "extensions", "BotNexus.Extensions.Channels.Telegram", "bin", "Debug", "net10.0", "BotNexus.Extensions.Channels.Telegram.dll");
        if (File.Exists(fallback))
            return fallback;

        throw new FileNotFoundException("Unable to locate BotNexus.Extensions.Channels.Telegram.dll for extension loader tests.");
    }

    private static void CopySignalRExtensionArtifacts(string destinationDirectory)
    {
        var sourceDirectory = ResolveSignalRExtensionSourceDirectory();
        var filesToCopy = new[]
        {
            "BotNexus.Extensions.Channels.SignalR.dll",
            "BotNexus.Extensions.Channels.SignalR.pdb",
            "BotNexus.Extensions.Channels.SignalR.deps.json",
            "BotNexus.Gateway.Dispatching.dll",
            "BotNexus.Gateway.Dispatching.pdb",
            "BotNexus.Gateway.Dispatching.deps.json"
        };

        foreach (var fileName in filesToCopy)
        {
            var sourcePath = Path.Combine(sourceDirectory, fileName);
            if (!File.Exists(sourcePath))
                continue;

            File.Copy(sourcePath, Path.Combine(destinationDirectory, fileName), overwrite: true);
        }
    }

    private static string ResolveSignalRExtensionSourceDirectory()
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "BotNexus.Extensions.Channels.SignalR.dll")))
            return AppContext.BaseDirectory;

        var root = FindRepositoryRoot();
        var fallback = Path.Combine(root, "src", "extensions", "BotNexus.Extensions.Channels.SignalR", "bin", "Debug", "net10.0");
        if (File.Exists(Path.Combine(fallback, "BotNexus.Extensions.Channels.SignalR.dll")))
            return fallback;

        throw new DirectoryNotFoundException("Unable to locate SignalR extension build output for extension loader tests.");
    }

    private static ServiceCollection CreateSkillsServices(string workspacePath, AgentDescriptor descriptor)
    {
        var workspaceManager = new StubWorkspaceManager(workspacePath);
        var registry = new StubAgentRegistry(descriptor);
        var services = new ServiceCollection();
        services.AddSingleton<IAgentWorkspaceManager>(workspaceManager);
        services.AddSingleton<IAgentRegistry>(registry);
        return services;
    }

    private static AgentDescriptor CreateDescriptor() => new()
    {
        AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
        DisplayName = "Farnsworth",
        ModelId = "test-model",
        ApiProvider = "test-provider",
        Skills = JsonSerializer.SerializeToElement(new { enabled = true })
    };

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Directory.Packages.props")))
                return current.FullName;
            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Repository root could not be resolved from test base path.");
    }

    private sealed class StubWorkspaceManager(string workspacePath) : IAgentWorkspaceManager
    {
        public Task<AgentWorkspace> LoadWorkspaceAsync(string agentName, CancellationToken ct = default)
            => Task.FromResult(new AgentWorkspace(agentName, Soul: string.Empty, Identity: string.Empty, User: string.Empty, Memory: string.Empty));

        public Task SaveMemoryAsync(string agentName, string content, CancellationToken ct = default) => Task.CompletedTask;

        public Task SaveMemoryAsync(string agentName, string? filePath, string content, CancellationToken ct = default) => Task.CompletedTask;

        public Task SaveMemoryAsync(string agentName, string? filePath, string content, string? memoryPathOverride, CancellationToken ct = default) => Task.CompletedTask;

        public string GetWorkspacePath(string agentName) => workspacePath;
    }

    private sealed class StubAgentRegistry(AgentDescriptor descriptor) : IAgentRegistry
    {
        public void Register(AgentDescriptor descriptor) => throw new NotSupportedException();

        public void Unregister(BotNexus.Domain.Primitives.AgentId agentId) => throw new NotSupportedException();

        public bool Update(BotNexus.Domain.Primitives.AgentId agentId, AgentDescriptor descriptor) => throw new NotSupportedException();

        public AgentDescriptor? Get(BotNexus.Domain.Primitives.AgentId agentId)
            => descriptor.AgentId == agentId ? descriptor : null;

        public IReadOnlyList<AgentDescriptor> GetAll() => [descriptor];

        public bool Contains(BotNexus.Domain.Primitives.AgentId agentId) => descriptor.AgentId == agentId;
    }

    public void Dispose()
    {
        if (!Directory.Exists(_rootPath))
            return;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(_rootPath, recursive: true);
                return;
            }
            catch (UnauthorizedAccessException)
            {
                if (attempt == 4)
                    return;
                Thread.Sleep(100);
            }
            catch (IOException)
            {
                if (attempt == 4)
                    return;
                Thread.Sleep(100);
            }
        }
    }
}
