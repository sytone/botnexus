using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Agents;
using BotNexus.Gateway.Contracts.Memory;
using NSubstitute;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;

namespace BotNexus.Gateway.Tests;

public sealed class WorkspaceContextBuilderTests
{
    private readonly MockFileSystem _fileSystem = new();

    [Fact]
    public async Task PromptSession_UsesEffectiveToolsAndRefreshesChangedFiles()
    {
        var workspacePath = CreateWorkspace(("SOUL.md", "PERSONA_BEFORE"));
        var builder = new WorkspaceContextBuilder(new StubWorkspaceManager(workspacePath), _fileSystem);
        var session = builder.CreatePromptSession(new AgentDescriptor
        {
            AgentId = BotNexus.Domain.Primitives.AgentId.From("refresh-test"),
            DisplayName = "Refresh test",
            ModelId = "test",
            ApiProvider = "test"
        }, null, null);
        var first = await session.BuildAsync(["read"], newInteraction: true);
        first.ShouldNotContain("<conversations>");

        var path = Path.Combine(workspacePath, "SOUL.md");
        _fileSystem.File.WriteAllText(path, "PERSONA_AFTER");
        var second = await session.BuildAsync(["read", "conversation"], newInteraction: false);
        second.ShouldContain("PERSONA_AFTER");
        second.ShouldNotContain("PERSONA_BEFORE");
        second.ShouldContain("<conversations>");

        var stamp = _fileSystem.File.GetLastWriteTimeUtc(path);
        _fileSystem.File.WriteAllText(path, "PERSONA_OTHER");
        _fileSystem.File.SetLastWriteTimeUtc(path, stamp);
        var third = await session.BuildAsync(["read"], newInteraction: true);
        third.ShouldContain("PERSONA_OTHER");
        third.ShouldNotContain("<conversations>");
    }

    [Fact]
    public async Task PromptSession_RetainsConsumedBootstrapUntilTheNextInteraction()
    {
        var workspacePath = CreateWorkspace(("BOOTSTRAP.md", "FIRST_RUN_BOOTSTRAP"));
        var builder = new WorkspaceContextBuilder(new StubWorkspaceManager(workspacePath), _fileSystem);
        var session = builder.CreatePromptSession(new AgentDescriptor
        {
            AgentId = BotNexus.Domain.Primitives.AgentId.From("bootstrap-session"),
            DisplayName = "Bootstrap",
            ModelId = "test",
            ApiProvider = "test"
        }, null, null);

        _ = await session.BuildAsync(["read"], newInteraction: true);
        _fileSystem.File.Exists(Path.Combine(workspacePath, "BOOTSTRAP.md")).ShouldBeTrue();
        (await session.BuildAsync(["read"], newInteraction: true)).ShouldContain("FIRST_RUN_BOOTSTRAP");
        _fileSystem.File.Exists(Path.Combine(workspacePath, "BOOTSTRAP.md")).ShouldBeFalse();
        (await session.BuildAsync(["read"], newInteraction: false)).ShouldContain("FIRST_RUN_BOOTSTRAP");
        (await session.BuildAsync(["read"], newInteraction: true)).ShouldNotContain("FIRST_RUN_BOOTSTRAP");
    }

    [Fact]
    public async Task BuildSystemContextAsync_StandardPromptFiles_LoadInOrderAndDeleteBootstrap()
    {
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "AGENTS"),
            ("SOUL.md", "SOUL"),
            ("TOOLS.md", "TOOLS"),
            ("BOOTSTRAP.md", "BOOTSTRAP"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider",
            });

            result.ShouldContain("AGENTS");
            result.ShouldContain("BOOTSTRAP");
            result.ShouldContain("TOOLS");
            result.ShouldContain("SOUL");
            _fileSystem.File.Exists(Path.Combine(workspacePath, "BOOTSTRAP.md")).ShouldBeFalse();
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_WithDeniedStandardPromptPath_ExcludesExactMatchAndKeepsNeighbor()
    {
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "ALLOWED NEIGHBOR SENTINEL"),
            ("SOUL.md", "EXACT DENIED SENTINEL"));
        try
        {
            var descriptor = new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("policy-test"),
                DisplayName = "Policy Test",
                ModelId = "test-model",
                ApiProvider = "test-provider",
                FileAccess = new FileAccessPolicy
                {
                    DeniedPaths = [Path.Combine(workspacePath, "SOUL.md")]
                }
            };

            var result = await new WorkspaceContextBuilder(new StubWorkspaceManager(workspacePath), _fileSystem)
                .BuildSystemContextAsync(descriptor);

            result.ShouldContain("ALLOWED NEIGHBOR SENTINEL");
            result.ShouldNotContain("EXACT DENIED SENTINEL");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_WhenResolvedVariantIsDenied_DoesNotFallBackToBaseFile()
    {
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "BASE SENTINEL"),
            ("AGENTS.gpt-5.md", "DENIED VARIANT SENTINEL"),
            ("SOUL.md", "ALLOWED VARIANT NEIGHBOR"));
        try
        {
            var descriptor = new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("variant-policy-test"),
                DisplayName = "Variant Policy Test",
                ModelId = "gpt-5",
                ApiProvider = "test-provider",
                FileAccess = new FileAccessPolicy
                {
                    DeniedPaths = [Path.Combine(workspacePath, "AGENTS.gpt-5.md")]
                }
            };

            var result = await new WorkspaceContextBuilder(new StubWorkspaceManager(workspacePath), _fileSystem)
                .BuildSystemContextAsync(descriptor);

            result.ShouldContain("ALLOWED VARIANT NEIGHBOR");
            result.ShouldNotContain("DENIED VARIANT SENTINEL");
            result.ShouldNotContain("BASE SENTINEL");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_WhenResolvedBootstrapVariantIsDenied_DoesNotReadOrDeleteIt()
    {
        var workspacePath = CreateWorkspace(("BOOTSTRAP.gpt-5.md", "DENIED BOOTSTRAP SENTINEL"));
        var bootstrapPath = Path.Combine(workspacePath, "BOOTSTRAP.gpt-5.md");
        try
        {
            var descriptor = new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("bootstrap-policy-test"),
                DisplayName = "Bootstrap Policy Test",
                ModelId = "gpt-5",
                ApiProvider = "test-provider",
                FileAccess = new FileAccessPolicy
                {
                    DeniedPaths = [bootstrapPath]
                }
            };

            var result = await new WorkspaceContextBuilder(new StubWorkspaceManager(workspacePath), _fileSystem)
                .BuildSystemContextAsync(descriptor);

            result.ShouldNotContain("DENIED BOOTSTRAP SENTINEL");
            _fileSystem.File.Exists(bootstrapPath).ShouldBeTrue();
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_WithLegacyInlineInstructions_ExportsWithoutInjectingThem()
    {
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "AGENTS"),
            ("SOUL.md", "SOUL"),
            ("TOOLS.md", "TOOLS"),
            ("BOOTSTRAP.md", "BOOTSTRAP"),
            ("IDENTITY.md", "IDENTITY"),
            ("USER.md", "USER"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider",
                SystemContext = "INLINE"
            });

            result.ShouldContain("AGENTS");
            result.ShouldContain("SOUL");
            result.ShouldContain("TOOLS");
            result.ShouldContain("BOOTSTRAP");
            result.ShouldContain("IDENTITY");
            result.ShouldContain("USER");
            result.ShouldNotContain("INLINE");
            var exports = _fileSystem.Directory.GetFiles(workspacePath, "legacy-system-context-*.txt");
            _fileSystem.File.ReadAllText(exports.ShouldHaveSingleItem()).ShouldBe("INLINE");
            _fileSystem.File.Exists(Path.Combine(workspacePath, "BOOTSTRAP.md")).ShouldBeFalse();
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_TrailguideIncludesUserOwnedCustomOverlay()
    {
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "CANONICAL AGENTS"),
            ("SOUL.md", "CANONICAL SOUL"),
            ("TRAILGUIDE.custom.md", "USER CUSTOMIZATION"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("nexus-trailguide"),
                DisplayName = "Nexus Trailguide",
                ModelId = "test-model",
                ApiProvider = "test-provider"
            });

            result.ShouldContain("CANONICAL AGENTS");
            result.ShouldContain("CANONICAL SOUL");
            result.ShouldContain("USER CUSTOMIZATION");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_OrdinaryAgentDoesNotLoadTrailguideCustomOverlay()
    {
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "AGENTS"),
            ("TRAILGUIDE.custom.md", "TRAILGUIDE ONLY"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("ordinary-agent"),
                DisplayName = "Ordinary",
                ModelId = "test-model",
                ApiProvider = "test-provider"
            });

            result.ShouldContain("AGENTS");
            result.ShouldNotContain("TRAILGUIDE ONLY");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_WithAgentRootPath_ResolvesWorkspaceSubdirectory()
    {
        var workspacePath = CreateWorkspace(("AGENTS.md", "AGENTS"));
        var agentRootPath = Path.GetDirectoryName(workspacePath)!;
        try
        {
            var manager = new StubWorkspaceManager(agentRootPath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider"
            });

            result.ShouldContain("AGENTS");
            result.ShouldContain("BotNexus");
        }
        finally
        {
            _fileSystem.Directory.Delete(agentRootPath, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_DefaultPrompt_IncludesMemorySummaryAndRecentDailyMemoryFiles()
    {
        var todayFileName = $"{DateTime.Now:yyyy-MM-dd}.md";
        var yesterdayFileName = $"{DateTime.Now.AddDays(-1):yyyy-MM-dd}.md";
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "AGENTS"),
            ("SOUL.md", "SOUL"),
            ("TOOLS.md", "TOOLS"),
            ("BOOTSTRAP.md", "BOOTSTRAP"),
            ("IDENTITY.md", "IDENTITY"),
            ("USER.md", "USER"),
            ("MEMORY.md", "LONG-TERM MEMORY"),
            (Path.Combine("memory", todayFileName), "TODAY MEMORY ENTRY"),
            (Path.Combine("memory", yesterdayFileName), "YESTERDAY MEMORY ENTRY"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider"
            });

            result.ShouldContain("LONG-TERM MEMORY");
            result.ShouldContain("TODAY MEMORY ENTRY");
            result.ShouldContain("YESTERDAY MEMORY ENTRY");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_DefaultPrompt_IncludesRecentDailyMemoryFiles()
    {
        var today = DateTime.Now.Date;
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "AGENTS"),
            ("SOUL.md", "SOUL"),
            (Path.Combine("memory", $"{today:yyyy-MM-dd}.md"), "TODAY MEMORY ENTRY"),
            (Path.Combine("memory", $"{today.AddDays(-1):yyyy-MM-dd}.md"), "YESTERDAY MEMORY ENTRY"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider",
            });

            result.ShouldContain("AGENTS");
            result.ShouldContain("TODAY MEMORY ENTRY");
            result.ShouldContain("YESTERDAY MEMORY ENTRY");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_DefaultPromptWithMemoryFactory_IncludesDailyNotes()
    {
        var workspacePath = CreateWorkspace(("AGENTS.md", "AGENTS"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var homePath = Path.Combine(Path.GetTempPath(), "botnexus-home-" + Guid.NewGuid().ToString("N"));
            _fileSystem.Directory.CreateDirectory(homePath);
            var home = new BotNexusHome(_fileSystem, homePath);

            var memoryContext = new AgentMemoryContext(
                null,
                [new AgentMemoryDailyNote(DateOnly.FromDateTime(DateTime.Now), "Daily note from IAgentMemory")],
                50);
            var builder = new WorkspaceContextBuilder(
                manager, _fileSystem, home,
                Substitute.For<IConversationStore>(), Substitute.For<ISessionStore>(),
                new StubAgentMemoryFactory(memoryContext));

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider",
            });

            result.ShouldContain("AGENTS");
            result.ShouldContain("Daily note from IAgentMemory");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_DailyMemoryPass_EmitsEachNoteOnce()
    {
        var today = DateTime.Now.Date;
        var yesterday = today.AddDays(-1);
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "AGENTS"),
            (Path.Combine("memory", $"{today:yyyy-MM-dd}.md"), "TODAY MEMORY ENTRY"),
            (Path.Combine("memory", $"{yesterday:yyyy-MM-dd}.md"), "YESTERDAY MEMORY ENTRY"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider",
            });

            // Both notes arrive through the automatic daily-memory pass; each must appear once.
            result.ShouldContain("YESTERDAY MEMORY ENTRY");
            CountOccurrences(result, "TODAY MEMORY ENTRY").ShouldBe(1);
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_WithPromptInjectionNone_SkipsRecentDailyMemoryFiles()
    {
        var today = DateTime.Now.Date;
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "AGENTS"),
            (Path.Combine("memory", $"{today:yyyy-MM-dd}.md"), "TODAY MEMORY ENTRY"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);
            var memoryConfig = new MemoryAgentConfig { Enabled = true };

            // Positive control: the same workspace does surface the daily note
            // when injection is left at its default, so the negative assertion below is meaningful.
            var descriptor = new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider",
                Memory = memoryConfig
            };
            (await builder.BuildSystemContextAsync(descriptor)).ShouldContain("TODAY MEMORY ENTRY");

            SetPromptInjection(memoryConfig, "none");
            var result = await builder.BuildSystemContextAsync(descriptor);

            result.ShouldContain("AGENTS");
            result.ShouldNotContain("TODAY MEMORY ENTRY");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_WithPromptInjectionNone_DoesNotLoadDailyNotes()
    {
        var today = DateTime.Now.Date;
        var yesterday = today.AddDays(-1);
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "AGENTS"),
            (Path.Combine("memory", $"{today:yyyy-MM-dd}.md"), "TODAY MEMORY ENTRY"),
            (Path.Combine("memory", $"{yesterday:yyyy-MM-dd}.md"), "YESTERDAY MEMORY ENTRY"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);
            var memoryConfig = new MemoryAgentConfig { Enabled = true };
            SetPromptInjection(memoryConfig, "none");

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider",
                Memory = memoryConfig
            });

            // With custom prompt-file selection retired, `none` suppresses all automatic daily-note injection.
            result.ShouldNotContain("TODAY MEMORY ENTRY");
            result.ShouldNotContain("YESTERDAY MEMORY ENTRY");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = haystack.IndexOf(needle, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = haystack.IndexOf(needle, index + needle.Length, StringComparison.Ordinal);
        }

        return count;
    }

    [Fact]
    public async Task BuildSystemContextAsync_DefaultPrompt_WithMemoryPromptInjectionNone_SkipsMemorySummaryAndRecentDailyFiles()
    {
        var todayFileName = $"{DateTime.Now:yyyy-MM-dd}.md";
        var yesterdayFileName = $"{DateTime.Now.AddDays(-1):yyyy-MM-dd}.md";
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "AGENTS"),
            ("SOUL.md", "SOUL"),
            ("TOOLS.md", "TOOLS"),
            ("BOOTSTRAP.md", "BOOTSTRAP"),
            ("IDENTITY.md", "IDENTITY"),
            ("USER.md", "USER"),
            ("MEMORY.md", "LONG-TERM MEMORY"),
            (Path.Combine("memory", todayFileName), "TODAY MEMORY ENTRY"),
            (Path.Combine("memory", yesterdayFileName), "YESTERDAY MEMORY ENTRY"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);
            var memoryConfig = new MemoryAgentConfig { Enabled = true };
            SetPromptInjection(memoryConfig, "none");

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider",
                Memory = memoryConfig
            });

            result.ShouldContain("AGENTS");
            result.ShouldNotContain("LONG-TERM MEMORY");
            result.ShouldNotContain("TODAY MEMORY ENTRY");
            result.ShouldNotContain("YESTERDAY MEMORY ENTRY");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_DefaultPrompt_WithMemoryEnabledAndPromptInjectionOmitted_PreservesFullMemoryBehavior()
    {
        var todayFileName = $"{DateTime.Now:yyyy-MM-dd}.md";
        var yesterdayFileName = $"{DateTime.Now.AddDays(-1):yyyy-MM-dd}.md";
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "AGENTS"),
            ("SOUL.md", "SOUL"),
            ("TOOLS.md", "TOOLS"),
            ("BOOTSTRAP.md", "BOOTSTRAP"),
            ("IDENTITY.md", "IDENTITY"),
            ("USER.md", "USER"),
            ("MEMORY.md", "LONG-TERM MEMORY"),
            (Path.Combine("memory", todayFileName), "TODAY MEMORY ENTRY"),
            (Path.Combine("memory", yesterdayFileName), "YESTERDAY MEMORY ENTRY"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider",
                Memory = new MemoryAgentConfig { Enabled = true }
            });

            result.ShouldContain("LONG-TERM MEMORY");
            result.ShouldContain("TODAY MEMORY ENTRY");
            result.ShouldContain("YESTERDAY MEMORY ENTRY");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_DefaultPrompt_LoadsRecentDailyMemoryFilesFromOverridePathInDeterministicOrder()
    {
        var todayFileName = $"{DateTime.Now:yyyy-MM-dd}.md";
        var yesterdayFileName = $"{DateTime.Now.AddDays(-1):yyyy-MM-dd}.md";
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "AGENTS"),
            ("SOUL.md", "SOUL"),
            ("TOOLS.md", "TOOLS"),
            ("BOOTSTRAP.md", "BOOTSTRAP"),
            ("IDENTITY.md", "IDENTITY"),
            ("USER.md", "USER"),
            ("MEMORY.md", "LONG-TERM MEMORY"),
            (Path.Combine("journals", todayFileName), "OVERRIDE TODAY"),
            (Path.Combine("journals", yesterdayFileName), "OVERRIDE YESTERDAY"),
            (Path.Combine("memory", todayFileName), "DEFAULT MEMORY SHOULD NOT LOAD"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider",
                Memory = new MemoryAgentConfig { Enabled = true, Path = "journals" }
            });

            result.ShouldContain("LONG-TERM MEMORY");
            result.ShouldContain("OVERRIDE TODAY");
            result.ShouldContain("OVERRIDE YESTERDAY");
            result.ShouldNotContain("DEFAULT MEMORY SHOULD NOT LOAD");

            var memoryIndex = result.IndexOf("## MEMORY.md", StringComparison.Ordinal);
            var todayIndex = result.IndexOf($"## journals/{todayFileName}", StringComparison.Ordinal);
            var yesterdayIndex = result.IndexOf($"## journals/{yesterdayFileName}", StringComparison.Ordinal);
            memoryIndex.ShouldBeGreaterThanOrEqualTo(0);
            yesterdayIndex.ShouldBeGreaterThan(memoryIndex);
            todayIndex.ShouldBeGreaterThan(yesterdayIndex);
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_DefaultPrompt_WithFileOverride_UsesOverrideDirectoryForRecentDailyFiles()
    {
        var todayFileName = $"{DateTime.Now:yyyy-MM-dd}.md";
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "AGENTS"),
            ("SOUL.md", "SOUL"),
            ("TOOLS.md", "TOOLS"),
            ("BOOTSTRAP.md", "BOOTSTRAP"),
            ("IDENTITY.md", "IDENTITY"),
            ("USER.md", "USER"),
            (Path.Combine("journals", todayFileName), "FILE OVERRIDE TODAY"),
            (Path.Combine("memory", todayFileName), "DEFAULT MEMORY SHOULD NOT LOAD"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider",
                Memory = new MemoryAgentConfig { Enabled = true, Path = Path.Combine("journals", "daily.md") }
            });

            result.ShouldContain("FILE OVERRIDE TODAY");
            result.ShouldNotContain("DEFAULT MEMORY SHOULD NOT LOAD");
            result.ShouldContain($"## journals/{todayFileName}");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_WithWorldMd_InjectsWorldContentBeforeAgents()
    {
        var homePath = Path.Combine(Path.GetTempPath(), "botnexus-home-world-test-" + Guid.NewGuid().ToString("N"));
        _fileSystem.Directory.CreateDirectory(homePath);
        _fileSystem.File.WriteAllText(Path.Combine(homePath, "WORLD.md"), "WORLD INSTRUCTIONS");

        var workspacePath = CreateWorkspace(("AGENTS.md", "AGENTS"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var home = new BotNexusHome(_fileSystem, homePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem, home);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider"
            });

            result.ShouldContain("WORLD INSTRUCTIONS");
            result.ShouldContain("AGENTS");

            // WORLD.md header should appear before AGENTS.md header
            var worldIndex = result.IndexOf("## WORLD.md", StringComparison.Ordinal);
            var agentsIndex = result.IndexOf("## AGENTS.md", StringComparison.Ordinal);
            worldIndex.ShouldBeGreaterThanOrEqualTo(0);
            agentsIndex.ShouldBeGreaterThan(worldIndex);
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_WithoutWorldMd_SkipsSilently()
    {
        var homePath = Path.Combine(Path.GetTempPath(), "botnexus-home-no-world-" + Guid.NewGuid().ToString("N"));
        _fileSystem.Directory.CreateDirectory(homePath);
        // No WORLD.md created

        var workspacePath = CreateWorkspace(("AGENTS.md", "AGENTS"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var home = new BotNexusHome(_fileSystem, homePath);
            var builder = new WorkspaceContextBuilder(manager, _fileSystem, home);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("farnsworth"),
                DisplayName = "Farnsworth",
                ModelId = "test-model",
                ApiProvider = "test-provider"
            });

            result.ShouldContain("AGENTS");
            result.ShouldNotContain("WORLD");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_ConcurrentFirstTurnsConsumeBootstrapExactlyOnce()
    {
        var fileSystem = new HeldBootstrapReadFileSystem();
        var workspacePath = Path.Combine(Path.GetTempPath(), "botnexus-bootstrap-race", Guid.NewGuid().ToString("N"), "workspace");
        fileSystem.Directory.CreateDirectory(workspacePath);
        fileSystem.File.WriteAllText(Path.Combine(workspacePath, "SOUL.md"), "SOUL");
        var bootstrapPath = Path.Combine(workspacePath, "BOOTSTRAP.md");
        fileSystem.File.WriteAllText(bootstrapPath, "FIRST_RUN_BOOTSTRAP");
        fileSystem.BootstrapPath = bootstrapPath;
        var builder = new WorkspaceContextBuilder(new StubWorkspaceManager(workspacePath), fileSystem);
        var descriptor = new AgentDescriptor
        {
            AgentId = BotNexus.Domain.Primitives.AgentId.From("bootstrap-race"),
            DisplayName = "Bootstrap race",
            ModelId = "test-model",
            ApiProvider = "test-provider",
        };

        // The first turn holds its bootstrap read open. The second turn runs on this thread until
        // it first yields: before the gate it would pass its own existence check and consume the
        // file underneath the first reader; with the gate it waits for the first turn's consumption.
        var first = Task.Run(() => builder.BuildSystemContextAsync(descriptor));
        await fileSystem.FirstBootstrapReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = builder.BuildSystemContextAsync(descriptor);
        fileSystem.ReleaseFirstBootstrapRead.TrySetResult();

        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));

        results.Count(static prompt => prompt.Contains("FIRST_RUN_BOOTSTRAP", StringComparison.Ordinal)).ShouldBe(1);
        results.ShouldAllBe(static prompt => prompt.Contains("SOUL", StringComparison.Ordinal));
        fileSystem.File.Exists(bootstrapPath).ShouldBeFalse();
    }

    private sealed class HeldBootstrapReadFileSystem : MockFileSystem
    {
        private readonly IFile _file;

        public HeldBootstrapReadFileSystem() => _file = new HeldFile(this);

        public override IFile File => _file;

        public string BootstrapPath { get; set; } = string.Empty;

        public TaskCompletionSource FirstBootstrapReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseFirstBootstrapRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _bootstrapReads;

        private sealed class HeldFile(HeldBootstrapReadFileSystem owner) : MockFile(owner)
        {
            public override async Task<string> ReadAllTextAsync(string path, CancellationToken cancellationToken = default)
            {
                if (string.Equals(path, owner.BootstrapPath, StringComparison.OrdinalIgnoreCase)
                    && Interlocked.Increment(ref owner._bootstrapReads) == 1)
                {
                    owner.FirstBootstrapReadEntered.TrySetResult();
                    await owner.ReleaseFirstBootstrapRead.Task.WaitAsync(cancellationToken);
                }

                return base.ReadAllText(path);
            }
        }
    }

    private sealed class StubWorkspaceManager : IAgentWorkspaceManager
    {
        private readonly string _workspacePath;

        public StubWorkspaceManager(string workspacePath)
        {
            _workspacePath = workspacePath;
        }

        public Task<AgentWorkspace> LoadWorkspaceAsync(string agentName, CancellationToken ct = default)
            => Task.FromResult(new AgentWorkspace(agentName, Soul: string.Empty, Identity: string.Empty, User: string.Empty, Memory: string.Empty));

        public Task SaveMemoryAsync(string agentName, string content, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task SaveMemoryAsync(string agentName, string? filePath, string content, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task SaveMemoryAsync(
            string agentName,
            string? filePath,
            string content,
            string? memoryPathOverride,
            CancellationToken ct = default)
            => Task.CompletedTask;

        public string GetWorkspacePath(string agentName)
            => _workspacePath;
    }

    private string CreateWorkspace(params (string FileName, string Content)[] files)
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "botnexus-workspace-context-tests", Guid.NewGuid().ToString("N"));
        var workspacePath = Path.Combine(rootPath, "workspace");
        _fileSystem.Directory.CreateDirectory(workspacePath);

        foreach (var (fileName, content) in files)
        {
            var normalizedFileName = fileName
                .Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);
            var filePath = Path.Combine(workspacePath, normalizedFileName);
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(directory))
                _fileSystem.Directory.CreateDirectory(directory);
            _fileSystem.File.WriteAllText(filePath, content);
        }

        return workspacePath;
    }

    private static void SetPromptInjection(MemoryAgentConfig config, string mode)
    {
        var property = typeof(MemoryAgentConfig).GetProperty("PromptInjection");
        property.ShouldNotBeNull("MemoryAgentConfig.PromptInjection should exist for memory prompt-injection behavior.");
        property!.SetValue(config, mode);
    }

    [Fact]
    public async Task BuildSystemContextAsync_WithAgentMemoryFactory_DelegatesToGetPromptContextAsync()
    {
        var workspacePath = CreateWorkspace(("AGENTS.md", "AGENTS"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var homePath = Path.Combine(Path.GetTempPath(), "botnexus-home-" + Guid.NewGuid().ToString("N"));
            _fileSystem.Directory.CreateDirectory(homePath);
            var home = new BotNexusHome(_fileSystem, homePath);

            var memoryContext = new AgentMemoryContext(
                null,
                [new AgentMemoryDailyNote(DateOnly.FromDateTime(DateTime.Now), "Daily note from IAgentMemory")],
                50);
            var mockFactory = new StubAgentMemoryFactory(memoryContext);
            var builder = new WorkspaceContextBuilder(
                manager, _fileSystem, home,
                Substitute.For<IConversationStore>(), Substitute.For<ISessionStore>(),
                mockFactory);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("test-agent"),
                DisplayName = "Test",
                ModelId = "test-model",
                ApiProvider = "test-provider"
            });

            result.ShouldContain("Daily note from IAgentMemory");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_WhenMemoryFactoryThrowsNotSupported_FallsBackToFileLoading()
    {
        var today = DateTime.Now.Date;
        var todayFileName = $"memory/{today:yyyy-MM-dd}.md";
        var workspacePath = CreateWorkspace(
            ("AGENTS.md", "AGENTS"),
            (todayFileName, "File-based daily note"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var homePath = Path.Combine(Path.GetTempPath(), "botnexus-home-" + Guid.NewGuid().ToString("N"));
            _fileSystem.Directory.CreateDirectory(homePath);
            var home = new BotNexusHome(_fileSystem, homePath);

            var mockFactory = new StubAgentMemoryFactory(throwNotSupported: true);
            var builder = new WorkspaceContextBuilder(
                manager, _fileSystem, home,
                Substitute.For<IConversationStore>(), Substitute.For<ISessionStore>(),
                mockFactory);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("test-agent"),
                DisplayName = "Test",
                ModelId = "test-model",
                ApiProvider = "test-provider"
            });

            result.ShouldContain("File-based daily note");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_WithMemoryFactoryAndPromptInjectionNone_SkipsMemoryLoading()
    {
        var workspacePath = CreateWorkspace(("AGENTS.md", "AGENTS"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var homePath = Path.Combine(Path.GetTempPath(), "botnexus-home-" + Guid.NewGuid().ToString("N"));
            _fileSystem.Directory.CreateDirectory(homePath);
            var home = new BotNexusHome(_fileSystem, homePath);

            var memoryContext = new AgentMemoryContext(
                null,
                [new AgentMemoryDailyNote(DateOnly.FromDateTime(DateTime.Now), "Should not appear")],
                50);
            var mockFactory = new StubAgentMemoryFactory(memoryContext);
            var builder = new WorkspaceContextBuilder(
                manager, _fileSystem, home,
                Substitute.For<IConversationStore>(), Substitute.For<ISessionStore>(),
                mockFactory);

            var memory = new MemoryAgentConfig();
            SetPromptInjection(memory, "none");
            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("test-agent"),
                DisplayName = "Test",
                ModelId = "test-model",
                ApiProvider = "test-provider",
                Memory = memory
            });

            result.ShouldNotContain("Should not appear");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    [Fact]
    public async Task BuildSystemContextAsync_WithMemoryFactory_MapsMultipleDailyNotesInOrder()
    {
        var workspacePath = CreateWorkspace(("AGENTS.md", "AGENTS"));
        try
        {
            var manager = new StubWorkspaceManager(workspacePath);
            var homePath = Path.Combine(Path.GetTempPath(), "botnexus-home-" + Guid.NewGuid().ToString("N"));
            _fileSystem.Directory.CreateDirectory(homePath);
            var home = new BotNexusHome(_fileSystem, homePath);

            var today = DateOnly.FromDateTime(DateTime.Now);
            var yesterday = today.AddDays(-1);
            var memoryContext = new AgentMemoryContext(
                null,
                [
                    new AgentMemoryDailyNote(today, "Today note"),
                    new AgentMemoryDailyNote(yesterday, "Yesterday note")
                ],
                100);
            var mockFactory = new StubAgentMemoryFactory(memoryContext);
            var builder = new WorkspaceContextBuilder(
                manager, _fileSystem, home,
                Substitute.For<IConversationStore>(), Substitute.For<ISessionStore>(),
                mockFactory);

            var result = await builder.BuildSystemContextAsync(new AgentDescriptor
            {
                AgentId = BotNexus.Domain.Primitives.AgentId.From("test-agent"),
                DisplayName = "Test",
                ModelId = "test-model",
                ApiProvider = "test-provider"
            });

            result.ShouldContain("Today note");
            result.ShouldContain("Yesterday note");
        }
        finally
        {
            _fileSystem.Directory.Delete(Path.GetDirectoryName(workspacePath)!, recursive: true);
        }
    }

    private sealed class StubAgentMemoryFactory : IAgentMemoryFactory
    {
        private readonly AgentMemoryContext? _context;
        private readonly bool _throwNotSupported;

        public StubAgentMemoryFactory(AgentMemoryContext? context = null, bool throwNotSupported = false)
        {
            _context = context;
            _throwNotSupported = throwNotSupported;
        }

        public IAgentMemory Create(string agentId, string? providerName = null)
        {
            if (_throwNotSupported)
                throw new NotSupportedException("Provider not registered");
            return new StubAgentMemory(_context ?? AgentMemoryContext.Empty);
        }

        public IReadOnlyList<string> GetRegisteredProviders() => ["markdown"];
    }

    private sealed class StubAgentMemory : IAgentMemory
    {
        private readonly AgentMemoryContext _context;

        public StubAgentMemory(AgentMemoryContext context) => _context = context;

        public Task<AgentMemoryContext> GetPromptContextAsync(
            AgentMemoryContextRequest request, CancellationToken ct = default)
            => Task.FromResult(_context);

        public Task SaveAsync(AgentMemorySaveRequest request, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<AgentMemorySearchResult>> SearchAsync(
            AgentMemorySearchRequest request, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AgentMemorySearchResult>>([]);

        public Task<AgentMemorySearchResult?> GetAsync(string entryId, CancellationToken ct = default)
            => Task.FromResult<AgentMemorySearchResult?>(null);

        public Task OnSessionCompleteAsync(AgentMemorySessionEvent sessionEvent, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task ConsolidateAsync(AgentMemoryConsolidateRequest request, CancellationToken ct = default)
            => Task.CompletedTask;
    }
}
