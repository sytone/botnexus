using System.Text;
using System.Text.RegularExpressions;
using BotNexus.Gateway.Agents;

namespace BotNexus.Gateway.Tests.Agents;

public sealed class SystemContextBuilderSnapshotTests
{
    [Fact]
    public void BuildMemorySection_FullPromptInjection_EmitsBehavioralGuidance()
    {
        var lines = InvokeBuildMemorySection(isMinimal: false, "full");

        lines.ShouldNotBeEmpty();
        var text = string.Join('\n', lines).ToLowerInvariant();
        text.ShouldContain("memory");
    }

    [Fact]
    public void BuildMemorySection_SummaryPromptInjection_EmitsConciseGuidanceOnly()
    {
        var full = InvokeBuildMemorySection(isMinimal: false, "full");
        var summary = InvokeBuildMemorySection(isMinimal: false, "summary");

        summary.ShouldNotBeEmpty();
        summary.Count.ShouldBeLessThan(full.Count);
    }

    [Fact]
    public void BuildMemorySection_NonePromptInjection_ReturnsNoMemorySection()
    {
        var lines = InvokeBuildMemorySection(isMinimal: false, "none");
        lines.ShouldBeEmpty();
    }

    [Fact]
    public void BuildMemorySection_MinimalPromptMode_ReturnsNoMemorySection()
    {
        var lines = InvokeBuildMemorySection(isMinimal: true, "full");
        lines.ShouldBeEmpty();
    }

    [Fact]
    public void ContextFileOrdering_DailyMemoryNotes_RenderAfterCacheBoundary()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ToolNames = ["read"],
            SystemContextMode = SystemContextMode.Full,
            ContextFiles =
            [
                new ContextFile("AGENTS.md", "Agent instructions"),
                new ContextFile("MEMORY.md", "Long-term memory summary"),
                new ContextFile("memory/2026-05-07.md", "Older daily note"),
                new ContextFile("memory/2026-05-08.md", "Latest daily note")
            ],
            Runtime = new ContextRuntimeInfo
            {
                AgentId = "agent-a",
                Channel = "signalr"
            }
        });

        var cacheBoundaryIndex = prompt.IndexOf("<!-- BOTNEXUS_CACHE_BOUNDARY -->", StringComparison.Ordinal);
        var memorySummaryIndex = prompt.IndexOf("## MEMORY.md", StringComparison.Ordinal);
        var olderDailyIndex = prompt.IndexOf("## memory/2026-05-07.md", StringComparison.Ordinal);
        var newerDailyIndex = prompt.IndexOf("## memory/2026-05-08.md", StringComparison.Ordinal);

        cacheBoundaryIndex.ShouldBeGreaterThanOrEqualTo(0);
        memorySummaryIndex.ShouldBeGreaterThanOrEqualTo(0);
        olderDailyIndex.ShouldBeGreaterThan(cacheBoundaryIndex);
        newerDailyIndex.ShouldBeGreaterThan(cacheBoundaryIndex);
        memorySummaryIndex.ShouldBeGreaterThan(cacheBoundaryIndex);
        memorySummaryIndex.ShouldBeLessThan(olderDailyIndex);
    }

    [Fact]
    public void Build_FullMode_DoesNotIncludeReplyTagsByDefault()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ToolNames = ["read"],
            SystemContextMode = SystemContextMode.Full
        });

        prompt.ShouldNotContain("## Reply Tags");
    }

    [Fact]
    public void Build_ShouldIncludeConversationContextWhenPurposeOrCustomTitleExists()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ConversationContext = new ConversationContext(
                "conversation-123",
                "Release Planning",
                "Coordinate sprint planning and spec reviews")
        });

        prompt.ShouldContain("## Conversation Context");
        prompt.ShouldContain("- **ID**: conversation-123");
        prompt.ShouldContain("- **Title**: Release Planning");
        prompt.ShouldContain("- **Purpose**: Coordinate sprint planning and spec reviews");
    }

    [Fact]
    public void Build_ShouldIncludeConversationTodoSectionWhenItemsExist()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ConversationContext = new ConversationContext(
                "conversation-123",
                "Release Planning",
                Purpose: null,
                Instructions: null,
                Todo: """
                    { "items": [
                      { "text": "create the conversation", "status": "done" },
                      { "text": "launch sub-agents", "status": "in_progress" }
                    ] }
                    """)
        });

        prompt.ShouldContain("<conversation_todo>");
        prompt.ShouldContain("## Conversation Todo");
        prompt.ShouldContain("[x] create the conversation");
        prompt.ShouldContain("[~] launch sub-agents");
        prompt.ShouldContain("</conversation_todo>");
    }

    [Fact]
    public void Build_ShouldOmitConversationTodoSectionWhenNoItems()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ConversationContext = new ConversationContext(
                "conversation-123",
                "Release Planning",
                Purpose: "Coordinate sprint planning",
                Instructions: null,
                Todo: null)
        });

        prompt.ShouldNotContain("## Conversation Todo");
        prompt.ShouldNotContain("<conversation_todo>");
    }

    [Fact]
    public void Build_MinimalMode_DoesNotIncludeReplyTagsByDefault()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ToolNames = ["read"],
            SystemContextMode = SystemContextMode.Minimal
        });

        prompt.ShouldNotContain("## Reply Tags");
    }

    [Fact]
    public void Build_FullMode_WrapsRuntimeContextInDelimiters()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ToolNames = ["read"],
            SystemContextMode = SystemContextMode.Full,
            Runtime = new ContextRuntimeInfo
            {
                AgentId = "agent-a",
                Host = "host-a",
                Channel = "signalr"
            },
            ReasoningLevel = "medium"
        });

        var beginIndex = prompt.IndexOf("INTERNAL_RUNTIME_CONTEXT_BEGIN", StringComparison.Ordinal);
        var runtimeLineIndex = prompt.IndexOf("Runtime: agent=agent-a", StringComparison.Ordinal);
        var reasoningIndex = prompt.IndexOf("Reasoning: thinking level medium", StringComparison.Ordinal);
        var endIndex = prompt.IndexOf("INTERNAL_RUNTIME_CONTEXT_END", StringComparison.Ordinal);

        beginIndex.ShouldBeGreaterThanOrEqualTo(0);
        endIndex.ShouldBeGreaterThan(beginIndex);
        runtimeLineIndex.ShouldBeGreaterThan(beginIndex);
        runtimeLineIndex.ShouldBeLessThan(endIndex);
        reasoningIndex.ShouldBeGreaterThan(beginIndex);
        reasoningIndex.ShouldBeLessThan(endIndex);
    }

    [Fact]
    public void Build_MinimalMode_WrapsRuntimeContextInDelimiters()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ToolNames = ["read"],
            SystemContextMode = SystemContextMode.Minimal,
            Runtime = new ContextRuntimeInfo
            {
                AgentId = "agent-a",
                Channel = "signalr"
            }
        });

        var beginIndex = prompt.IndexOf("INTERNAL_RUNTIME_CONTEXT_BEGIN", StringComparison.Ordinal);
        var endIndex = prompt.IndexOf("INTERNAL_RUNTIME_CONTEXT_END", StringComparison.Ordinal);
        var runtimeLineIndex = prompt.IndexOf("Runtime: agent=agent-a", StringComparison.Ordinal);

        beginIndex.ShouldBeGreaterThanOrEqualTo(0);
        endIndex.ShouldBeGreaterThan(beginIndex);
        runtimeLineIndex.ShouldBeGreaterThan(beginIndex);
        runtimeLineIndex.ShouldBeLessThan(endIndex);
    }

    [Fact]
    public void Build_RuntimeContextEndDelimiter_ClosesRuntimeContextBody()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ToolNames = ["read"],
            SystemContextMode = SystemContextMode.Full,
            Runtime = new ContextRuntimeInfo
            {
                AgentId = "agent-a",
                Channel = "signalr"
            },
            // #2874: the Reasoning line is now conditional on a resolvable thinking level, so this
            // test must supply one to exercise "END closes the body after the last body line".
            ReasoningLevel = "medium"
        });

        var lines = prompt
            .Replace("\r\n", "\n")
            .Split('\n')
            .Where(static line => !string.IsNullOrWhiteSpace(line))
            .ToList();

        var reasoningIndex = lines.FindIndex(static line => line.StartsWith("Reasoning:", StringComparison.Ordinal));
        var endIndex = lines.FindIndex(static line => string.Equals(line, "INTERNAL_RUNTIME_CONTEXT_END", StringComparison.Ordinal));

        // The END delimiter must close the runtime-context body: it comes immediately after the
        // last body line (the Reasoning line) and bounds the block models see.
        reasoningIndex.ShouldBeGreaterThanOrEqualTo(0);
        endIndex.ShouldBe(reasoningIndex + 1);
    }

    [Fact]
    public void Build_FullMode_MatchesSnapshot()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ExtraSystemContext = "Custom context line 1\n\nCustom context line 2",
            ToolNames = ["read", "exec", "process", "cron", "update_plan", "gateway", "message", "conversation"],
            UserTimezone = "Pacific/Auckland",
            ContextFiles =
            [
                new ContextFile("README.md", "Repo overview"),
                new ContextFile("HEARTBEAT.md", "Heartbeat context"),
                new ContextFile("AGENTS.md", "Agent instructions"),
                new ContextFile("SOUL.md", "Persona guidance")
            ],
            HeartbeatPrompt = "HEARTBEAT?",
            DocsPath = Path.Combine(Path.GetTempPath(), "repo", "docs"),
            WorkspaceNotes = ["Note one", "Note two"],
            TtsHint = "Speak naturally.",
            SystemContextMode = SystemContextMode.Full,
            Runtime = new ContextRuntimeInfo
            {
                AgentId = "agent-a",
                Host = "host-a",
                Os = "Windows",
                Arch = "x64",
                Provider = "openai",
                Model = "gpt-5",
                DefaultModel = "gpt-5-mini",
                Shell = "pwsh",
                Channel = "telegram",
                Capabilities = ["inlineButtons", "reactions"]
            },
            ModelAliasLines = ["- fast => gpt-5-mini", "- smart => gpt-5"],
            OwnerIdentity = "Owner: Jon",
            ReasoningTagHint = true,
            ReasoningLevel = "medium"
        });

        AssertMatchesSnapshot("gateway-full.prompt.txt", prompt);
    }

    [Fact]
    public void Build_MinimalMode_MatchesSnapshot()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ExtraSystemContext = "Sub-agent context",
            ToolNames = ["read", "exec", "process"],
            UserTimezone = "UTC",
            ContextFiles =
            [
                new ContextFile("HEARTBEAT.md", "Heartbeat context"),
                new ContextFile("AGENTS.md", "Agent instructions")
            ],
            HeartbeatPrompt = "HEARTBEAT?",
            DocsPath = Path.Combine(Path.GetTempPath(), "repo", "docs"),
            WorkspaceNotes = ["Minimal note"],
            TtsHint = "Speak naturally.",
            SystemContextMode = SystemContextMode.Minimal,
            Runtime = new ContextRuntimeInfo
            {
                AgentId = "agent-a",
                Host = "host-a",
                Os = "Windows",
                Arch = "x64",
                Provider = "openai",
                Model = "gpt-5",
                Shell = "pwsh",
                Channel = "signalr",
                Capabilities = ["reactions"]
            },
            ModelAliasLines = ["- fast => gpt-5-mini"],
            OwnerIdentity = "Owner: Jon",
            ReasoningTagHint = true,
            ReasoningLevel = "off"
        });

        AssertMatchesSnapshot("gateway-minimal.prompt.txt", prompt);
    }

    [Fact]
    public void Build_NoTools_MatchesSnapshot()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ToolNames = [],
            SystemContextMode = SystemContextMode.Full,
            Runtime = new ContextRuntimeInfo
            {
                AgentId = "agent-a",
                Channel = "signalr"
            }
        });

        AssertMatchesSnapshot("gateway-no-tools.prompt.txt", prompt);
    }

    [Fact]
    public void PublicStaticMembers_AreAllPascalCase()
    {
        // #1633(b): every public member of SystemContextBuilder must follow .NET PascalCase. The
        // section builders were camelCase port artifacts (buildXxx); this guards against regressing.
        var camelCase = typeof(SystemContextBuilder)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName) // exclude property/operator accessors
            .Select(m => m.Name)
            .Where(name => name.Length > 0 && char.IsLower(name[0]))
            .Distinct()
            .ToList();

        camelCase.ShouldBeEmpty(
            "SystemContextBuilder public static methods must be PascalCase; found camelCase: " + string.Join(", ", camelCase));
    }

    [Fact]
    public void Build_FullPrompt_RendersSectionsInDeclaredOrder()
    {
        // Placement precedes the within-zone order: core safety, selected capabilities, then runtime.
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ToolNames = ["read", "exec", "gateway", "memory_save"],
            SystemContextMode = SystemContextMode.Full,
            OwnerIdentity = "owner: Test User",
            UserTimezone = "America/Los_Angeles",
            Runtime = new ContextRuntimeInfo { AgentId = "agent-a", Channel = "signalr" }
        });

        int IndexOf(string anchor)
        {
            var i = prompt.IndexOf(anchor, StringComparison.Ordinal);
            i.ShouldBeGreaterThanOrEqualTo(0, $"expected prompt to contain section anchor '{anchor}'");
            return i;
        }

        var tooling = IndexOf("<tooling>");
        var safety = IndexOf("<safety>");
        var workspace = IndexOf("<workspace>");
        var cacheBoundary = IndexOf("BOTNEXUS_CACHE_BOUNDARY");
        var runtime = IndexOf("<runtime>");

        safety.ShouldBeLessThan(tooling);
        safety.ShouldBeLessThan(workspace);
        workspace.ShouldBeLessThan(cacheBoundary);
        cacheBoundary.ShouldBeLessThan(runtime);
    }

    // ---------------------------------------------------------------------------------------
    // #2938: the core prompt never told an agent it can run many conversations at once, start one
    // itself, or query across them. These tests pin each of the five capability facts to specific
    // text so the section cannot be silently gutted into a vacuous mention of the word.
    // ---------------------------------------------------------------------------------------

    private static string BuildPromptWithTools(params string[] toolNames) =>
        SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ToolNames = toolNames,
            SystemContextMode = SystemContextMode.Full,
            Runtime = new ContextRuntimeInfo { AgentId = "agent-a", Channel = "signalr" }
        });

    [Fact]
    public void Build_WithConversationTool_EmitsConversationsSection()
    {
        var prompt = BuildPromptWithTools("read", "conversation");

        prompt.ShouldContain("<conversations>");
        prompt.ShouldContain("</conversations>");
    }

    [Fact]
    public void Build_WithoutConversationTool_OmitsConversationsSection()
    {
        var prompt = BuildPromptWithTools("read", "exec");

        prompt.ShouldNotContain("<conversations>");
    }

    [Fact]
    public void Build_MinimalMode_OmitsConversationsSection()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ToolNames = ["read", "conversation"],
            SystemContextMode = SystemContextMode.Minimal,
            Runtime = new ContextRuntimeInfo { AgentId = "agent-a", Channel = "signalr" }
        });

        prompt.ShouldNotContain("<conversations>");
    }

    [Fact]
    public void Build_PromptModeNone_OmitsConversationsSection()
    {
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "repo", "workspace"),
            ToolNames = ["read", "conversation"],
            SystemContextMode = SystemContextMode.None
        });

        prompt.ShouldNotContain("<conversations>");
        prompt.ShouldNotContain("conversation");
    }

    [Fact]
    public void ConversationsSection_StatesConcurrencyIsNotSerialised()
    {
        // Clause 1: turns in different conversations run concurrently. The observed failure was an
        // agent asserting conversation-per-issue "would serialise" its work, so the prompt must deny
        // serialisation explicitly rather than merely implying parallelism.
        var section = ExtractConversationsSection(BuildPromptWithTools("read", "conversation"));

        section.ShouldContain("not serialised");
        section.ShouldContain("concurrent");
    }

    [Fact]
    public void ConversationsSection_StatesAgentCanCreateAndStartTurnsWithSpeakAsUser()
    {
        // Clause 2: creating a conversation and kicking a turn needs no cron job and no sub-agent.
        var section = ExtractConversationsSection(BuildPromptWithTools("read", "conversation"));

        section.ShouldContain("conversation new");
        section.ShouldContain("speak_as: user");
        section.ShouldContain("cron");
    }

    [Fact]
    public void ConversationsSection_StatesCrossConversationQueryAvoidsDuplicateWork()
    {
        // Clause 3: an agent can see what it is already doing instead of rebuilding external state.
        var section = ExtractConversationsSection(BuildPromptWithTools("read", "conversation"));

        section.ShouldContain("conversation list");
        section.ShouldContain("duplicate");
    }

    [Fact]
    public void ConversationsSection_StatesDurabilityAcrossSessionsAndCompaction()
    {
        // Clause 4: durable, unlike the session-scoped sub-agent registry.
        var section = ExtractConversationsSection(BuildPromptWithTools("read", "conversation"));

        section.ShouldContain("durable");
        section.ShouldContain("compaction");
        section.ShouldContain("session-scoped");
    }

    [Fact]
    public void ConversationsSection_StatesEveryConversationIsTheSameAgentIdentity()
    {
        // Clause 5: opening a conversation is not spawning a second agent. An agent that believes
        // otherwise narrates its own work as a third party's (observed 2026-08-11).
        var section = ExtractConversationsSection(BuildPromptWithTools("read", "conversation"));

        section.ShouldContain("same agent identity");
        section.ShouldContain("not a second agent");
        section.ShouldContain("spawn_subagent");
    }

    [Fact]
    public void ConversationsSection_RendersImmediatelyBeforeMessagingGuidance()
    {
        // Clause ordering: concurrency guidance must sit with routing guidance, and the <messaging>
        // section cross-references it, so <conversations> must render first.
        var prompt = BuildPromptWithTools("read", "conversation");

        var replyTagsOrEarlier = prompt.IndexOf("<workspace>", StringComparison.Ordinal);
        var conversations = prompt.IndexOf("<conversations>", StringComparison.Ordinal);
        var messaging = prompt.IndexOf("<messaging>", StringComparison.Ordinal);

        replyTagsOrEarlier.ShouldBeGreaterThanOrEqualTo(0);
        conversations.ShouldBeGreaterThan(replyTagsOrEarlier);
        messaging.ShouldBeGreaterThan(conversations);
    }

    [Fact]
    public void MessagingSection_CrossReferencesConversationsWhenConversationToolPresent()
    {
        // The <messaging> routing list previously pointed only at sessions_send and subagents, i.e.
        // away from conversations. It must now route there too.
        var prompt = BuildPromptWithTools("read", "conversation");
        var messaging = ExtractSection(prompt, "messaging");

        messaging.ShouldContain("conversation");

        var withoutTool = ExtractSection(BuildPromptWithTools("read", "exec"), "messaging");
        withoutTool.ShouldNotContain("conversation new");
    }

    [Fact]
    public void ConversationsSection_IsConcise()
    {
        // AC6: the section is platform truth, not a tutorial. Guard against it growing into an essay
        // that every agent pays for on every turn.
        var section = ExtractConversationsSection(BuildPromptWithTools("read", "conversation"));

        section.Length.ShouldBeLessThan(1400,
            "the conversations section must stay concise; it is paid for on every turn");
    }

    private static string ExtractConversationsSection(string prompt) => ExtractSection(prompt, "conversations");

    private static string ExtractSection(string prompt, string xmlTag)
    {
        var open = prompt.IndexOf($"<{xmlTag}>", StringComparison.Ordinal);
        open.ShouldBeGreaterThanOrEqualTo(0, $"expected prompt to contain <{xmlTag}>");
        var close = prompt.IndexOf($"</{xmlTag}>", open, StringComparison.Ordinal);
        close.ShouldBeGreaterThan(open, $"expected prompt to close </{xmlTag}>");
        return prompt.Substring(open, close - open);
    }

    private static void AssertMatchesSnapshot(string fileName, string actual)
    {
        var expectedPath = Path.Combine(
            FindRepositoryRoot(),
            "tests",
            "gateway",
            "BotNexus.Gateway.Tests",
            "Snapshots",
            fileName);
        var normalized = Normalize(actual);

        if (string.Equals(Environment.GetEnvironmentVariable("UPDATE_PROMPT_SNAPSHOTS"), "1", StringComparison.Ordinal))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(expectedPath)!);
            File.WriteAllText(expectedPath, normalized + "\n", Encoding.UTF8);
        }

        File.Exists(expectedPath).ShouldBeTrue($"snapshot file '{expectedPath}' must exist");
        var expected = Normalize(File.ReadAllText(expectedPath)).TrimEnd('\n');
        normalized.ShouldBe(expected);
    }

    private static string Normalize(string value)
    {
        var normalized = value.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n');
        normalized = Regex.Replace(normalized, @"^Your working directory is: .*$", "Your working directory is: <workspace>", RegexOptions.Multiline);
        normalized = Regex.Replace(normalized, @"^BotNexus docs: .*$", "BotNexus docs: <docs-path>", RegexOptions.Multiline);
        return normalized;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Directory.Packages.props")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate Directory.Packages.props from test base directory.");
    }

    private static IReadOnlyList<string> InvokeBuildMemorySection(bool isMinimal, string promptInjection)
    {
        var availableTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "memory_save", "memory_search" };
        var methods = typeof(SystemContextBuilder)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(method => string.Equals(method.Name, "BuildMemorySection", StringComparison.Ordinal))
            .ToList();
        methods.ShouldNotBeEmpty("MemoryGuidanceSection.Render should exist.");

        var threeArgMethod = methods.SingleOrDefault(method =>
        {
            var parameters = method.GetParameters();
            return parameters.Length == 3 &&
                   parameters[0].ParameterType == typeof(bool) &&
                   parameters[1].ParameterType == typeof(string) &&
                   typeof(IReadOnlySet<string>).IsAssignableFrom(parameters[2].ParameterType);
        });
        if (threeArgMethod is not null)
        {
            var result = threeArgMethod.Invoke(null, [isMinimal, promptInjection, availableTools]);
            result.ShouldNotBeNull();
            return (IReadOnlyList<string>)result!;
        }

        var twoArgMethod = methods.SingleOrDefault(method =>
        {
            var parameters = method.GetParameters();
            return parameters.Length == 2 &&
                   parameters[0].ParameterType == typeof(bool) &&
                   typeof(IReadOnlySet<string>).IsAssignableFrom(parameters[1].ParameterType);
        });

        if (twoArgMethod is not null)
        {
            if (!string.Equals(promptInjection, "full", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("MemoryGuidanceSection.Render must support memory.promptInjection (full/summary/none).");
            var result = twoArgMethod.Invoke(null, [isMinimal, availableTools]);
            result.ShouldNotBeNull();
            return (IReadOnlyList<string>)result!;
        }

        throw new InvalidOperationException("No supported MemoryGuidanceSection.Render overload found.");
    }
}
