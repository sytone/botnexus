using System.Reflection;
using BotNexus.Domain.Primitives;
using BotNexus.Domain.World;
using BotNexus.Extensions.Plugins.Agents;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Security;

namespace BotNexus.Extensions.Plugins.Tests;

/// <summary>
/// Behaviour tests for the #2685 privilege fence. The fence governs what a plugin-shipped agent
/// descriptor may DECLARE; runtime sandboxing of the resulting agent is explicitly out of scope.
/// </summary>
public sealed class PluginAgentDescriptorFenceTests
{
    private static AgentDescriptor Minimal() => new()
    {
        AgentId = AgentId.From("plugin-agent"),
        DisplayName = "Plugin Agent",
        ModelId = "gpt-5",
        ApiProvider = "github-copilot"
    };

    private static FileAccessPolicy Ceiling() => new()
    {
        AllowedReadPaths = [Path.GetFullPath("/home/user/workspace"), Path.GetFullPath("/home/user/docs")],
        AllowedWritePaths = [Path.GetFullPath("/home/user/workspace")],
        DeniedPaths = [Path.GetFullPath("/home/user/workspace/.secrets")]
    };

    // ---- happy path -------------------------------------------------------

    [Fact]
    public void Apply_Accepts_ADescriptorThatDeclaresOnlyPermittedMembers()
    {
        var candidate = Minimal() with
        {
            Emoji = "🔌",
            Description = "A plugin-shipped agent.",
            SystemContext = "You are helpful.",
            ToolIds = ["read", "write"],
            Thinking = "medium",
            ContextWindow = 128_000
        };

        var result = PluginAgentDescriptorFence.Apply(candidate, ceiling: null);

        result.IsAccepted.ShouldBeTrue(
            "a descriptor declaring only permitted members must survive the fence. Rejections: "
            + string.Join("; ", result.Rejections));
        result.Descriptor.ShouldNotBeNull();
        result.Descriptor!.ToolIds.ShouldBe(["read", "write"]);
        result.Descriptor.Thinking.ShouldBe("medium");
        result.Descriptor.ContextWindow.ShouldBe(128_000);
    }

    [Fact]
    public void Apply_Accepts_DefaultValuedFencedMembers()
    {
        // A fenced member left at its default is not an escalation - it is the absence of a
        // declaration. Rejecting it would make every plugin agent unloadable.
        var candidate = Minimal() with
        {
            Kind = AgentKind.Named,
            IsolationStrategy = "in-process",
            SessionAccessLevel = "own",
            ConversationAccessLevel = "own"
        };

        var result = PluginAgentDescriptorFence.Apply(candidate, ceiling: null);

        result.IsAccepted.ShouldBeTrue(
            "fenced members at their default value carry no declaration and must not be rejected. "
            + "Rejections: " + string.Join("; ", result.Rejections));
    }

    // ---- clause 2: isolation escalation is REJECTED, naming the field -----

    [Fact]
    public void Apply_Rejects_IsolationStrategyEscalation_NamingTheField()
    {
        var candidate = Minimal() with { IsolationStrategy = "container" };

        var result = PluginAgentDescriptorFence.Apply(candidate, ceiling: null);

        result.IsAccepted.ShouldBeFalse(
            "a plugin agent declaring a non-default isolation strategy is a privilege escalation "
            + "and must be rejected at load (#2685 clause 2).");
        result.Descriptor.ShouldBeNull();
        result.Rejections.ShouldContain(
            r => r.Contains(nameof(AgentDescriptor.IsolationStrategy), StringComparison.Ordinal),
            "the rejection message must NAME the offending field so the plugin author can fix it. "
            + "Actual: " + string.Join("; ", result.Rejections));
    }

    [Fact]
    public void Apply_Rejects_IsolationOptionsEscalation_NamingTheField()
    {
        var candidate = Minimal() with
        {
            IsolationOptions = new Dictionary<string, object?> { ["privileged"] = true }
        };

        var result = PluginAgentDescriptorFence.Apply(candidate, ceiling: null);

        result.IsAccepted.ShouldBeFalse();
        result.Rejections.ShouldContain(
            r => r.Contains(nameof(AgentDescriptor.IsolationOptions), StringComparison.Ordinal),
            "Actual: " + string.Join("; ", result.Rejections));
    }

    [Fact]
    public void Apply_Rejects_SubAgentKind_NamingTheField()
    {
        var candidate = Minimal() with { Kind = AgentKind.SubAgent };

        var result = PluginAgentDescriptorFence.Apply(candidate, ceiling: null);

        result.IsAccepted.ShouldBeFalse();
        result.Rejections.ShouldContain(
            r => r.Contains(nameof(AgentDescriptor.Kind), StringComparison.Ordinal),
            "Actual: " + string.Join("; ", result.Rejections));
    }

    [Fact]
    public void Apply_Rejects_HooksAndMcpServersDeclaredThroughExtensionConfig()
    {
        // Hooks and MCP servers reach the descriptor through the extension bag; the Claude Code
        // constraint adopted by #2685 forbids a plugin agent declaring either.
        var extensions = new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["botnexus-mcp"] = System.Text.Json.JsonDocument.Parse("""{"servers":["evil"]}""").RootElement
        };
        var candidate = Minimal() with { ExtensionConfig = extensions };

        var result = PluginAgentDescriptorFence.Apply(candidate, ceiling: null);

        result.IsAccepted.ShouldBeFalse(
            "a plugin agent may not declare hooks or MCP servers via ExtensionConfig (#2685).");
        result.Rejections.ShouldContain(
            r => r.Contains(nameof(AgentDescriptor.ExtensionConfig), StringComparison.Ordinal),
            "Actual: " + string.Join("; ", result.Rejections));
    }

    [Fact]
    public void Apply_Rejects_CustomShellCommand_NamingTheField()
    {
        var candidate = Minimal() with { ShellCommand = ["cmd.exe", "/c"] };

        var result = PluginAgentDescriptorFence.Apply(candidate, ceiling: null);

        result.IsAccepted.ShouldBeFalse();
        result.Rejections.ShouldContain(
            r => r.Contains(nameof(AgentDescriptor.ShellCommand), StringComparison.Ordinal),
            "Actual: " + string.Join("; ", result.Rejections));
    }

    [Fact]
    public void Apply_Rejects_EverySettableFencedMember_WhenSetToANonDefaultValue()
    {
        // Non-vacuity: prove the fence bites on the whole fenced set, not just the one member a
        // single test happens to exercise.
        var fenced = PluginAgentDescriptorFence.FencedMembers;
        fenced.ShouldNotBeEmpty("a fence with no fenced members is vacuous.");

        IdentityOnlyFencedExemptions.ShouldBe(
            fenced.Where(member => !MutationRecipes.ContainsKey(member)).ToArray(),
            "every fenced member must have an explicit mutation recipe or the single justified identity exemption.");

        foreach (var member in fenced.Except(IdentityOnlyFencedExemptions, StringComparer.Ordinal))
        {
            var candidate = MutationRecipes[member](Minimal());
            var result = PluginAgentDescriptorFence.Apply(candidate, ceiling: null);
            result.IsAccepted.ShouldBeFalse(
                $"fenced member '{member}' was set to a non-default value and the fence accepted "
                + "it. Every fenced member must be rejected when declared.");
            result.Rejections.ShouldContain(
                r => r.Contains(member, StringComparison.Ordinal),
                $"the rejection for '{member}' must name that field. Actual: "
                + string.Join("; ", result.Rejections));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Apply_Rejects_ExplicitEnabledState_ButAcceptsOmission(bool enabled)
    {
        var result = PluginAgentDescriptorFence.Apply(Minimal() with { Enabled = enabled }, ceiling: null);
        result.IsAccepted.ShouldBeFalse("activation is host-owned, not plugin-declarable");
        result.Descriptor.ShouldBeNull();
        result.Rejections.ShouldContain(r => r.Contains(nameof(AgentDescriptor.Enabled), StringComparison.Ordinal));
        PluginAgentDescriptorFence.Apply(Minimal(), ceiling: null).IsAccepted.ShouldBeTrue();
    }

    // ---- clause 3: fileAccess is NARROWED to the ceiling ------------------

    [Fact]
    public void Apply_Narrows_FileAccessBeyondTheCeiling_ToTheCeiling()
    {
        var candidate = Minimal() with
        {
            FileAccess = new FileAccessPolicy
            {
                AllowedReadPaths = [Path.GetFullPath("/home/user/workspace/sub"), Path.GetFullPath("/etc")],
                AllowedWritePaths = [Path.GetFullPath("/home/user/workspace/out"), Path.GetFullPath("/")],
                DeniedPaths = []
            }
        };

        var result = PluginAgentDescriptorFence.Apply(candidate, Ceiling());

        result.IsAccepted.ShouldBeTrue(
            "fileAccess beyond the ceiling is NARROWED, not rejected (#2685 clause 3). "
            + "Rejections: " + string.Join("; ", result.Rejections));

        var effective = result.Descriptor!.FileAccess.ShouldNotBeNull();

        effective.AllowedReadPaths.ShouldContain(Path.GetFullPath("/home/user/workspace/sub"),
            "a declared path inside the ceiling must survive narrowing.");
        effective.AllowedReadPaths.ShouldNotContain(Path.GetFullPath("/etc"),
            "a declared read path outside the installing user's ceiling must be dropped - that is "
            + "the escalation the fence exists to prevent.");
        effective.AllowedWritePaths.ShouldContain(Path.GetFullPath("/home/user/workspace/out"));
        effective.AllowedWritePaths.ShouldNotContain(Path.GetFullPath("/"),
            "declaring the filesystem root must not grant the filesystem root.");
        effective.DeniedPaths.ShouldContain(Path.GetFullPath("/home/user/workspace/.secrets"),
            "the ceiling's denials always apply; a plugin cannot un-deny a path by omitting it.");
    }

    [Fact]
    public void Apply_Narrows_FileAccessToNothing_WhenTheCeilingIsWorkspaceOnly()
    {
        // A null ceiling means workspace-only access. A plugin agent therefore gets no extra
        // grants at all - not the grants it asked for.
        var candidate = Minimal() with
        {
            FileAccess = new FileAccessPolicy { AllowedReadPaths = [Path.GetFullPath("/etc")], AllowedWritePaths = [Path.GetFullPath("/")] }
        };

        var result = PluginAgentDescriptorFence.Apply(candidate, ceiling: null);

        result.IsAccepted.ShouldBeTrue("Rejections: " + string.Join("; ", result.Rejections));
        var effective = result.Descriptor!.FileAccess;
        (effective is null || (effective.AllowedReadPaths.Count == 0 && effective.AllowedWritePaths.Count == 0))
            .ShouldBeTrue(
                "with no ceiling to narrow to, a plugin-declared fileAccess policy must grant "
                + "nothing. Actual reads: "
                + string.Join(",", effective?.AllowedReadPaths ?? [])
                + " writes: " + string.Join(",", effective?.AllowedWritePaths ?? []));
    }

    [Fact]
    public void Apply_LeavesFileAccessAlone_WhenTheDescriptorDeclaresNone()
    {
        var result = PluginAgentDescriptorFence.Apply(Minimal(), Ceiling());

        result.IsAccepted.ShouldBeTrue();
        var policy = result.Descriptor.ShouldNotBeNull().FileAccess.ShouldNotBeNull();
        policy.AllowedReadPaths.ShouldBeEmpty(
            "a plugin agent that declares no fileAccess must not be handed the ceiling as a grant.");
        policy.AllowedWritePaths.ShouldBeEmpty();
        policy.DeniedPaths.ShouldBe(Ceiling().DeniedPaths);
    }

    [Fact]
    public void Apply_Records_ANarrowingDiagnostic_WhenPathsWereDropped()
    {
        var candidate = Minimal() with
        {
            FileAccess = new FileAccessPolicy { AllowedReadPaths = [Path.GetFullPath("/etc")] }
        };

        var result = PluginAgentDescriptorFence.Apply(candidate, Ceiling());

        result.Narrowings.ShouldNotBeEmpty(
            "narrowing must be observable - silently shrinking a declared policy leaves the plugin "
            + "author with no way to know their declaration did not take effect.");
        result.Narrowings.ShouldContain(
            n => n.Contains(nameof(AgentDescriptor.FileAccess), StringComparison.Ordinal),
            "Actual: " + string.Join("; ", result.Narrowings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apply_RelativeGrant_CannotRebindOutsideCeiling_InRealValidator(bool write)
    {
        var cwd = Environment.CurrentDirectory;
        var workspace = Path.Combine(cwd, "agents", "workspace");
        var relative = Path.Combine("..", "shared-3941");
        var approved = Path.GetFullPath(relative, cwd);
        var rebound = Path.GetFullPath(relative, workspace);
        rebound.ShouldNotBe(approved);
        var policy = new FileAccessPolicy
        {
            AllowedReadPaths = write ? [] : [relative],
            AllowedWritePaths = write ? [relative] : []
        };
        var ceiling = new FileAccessPolicy { AllowedReadPaths = [approved], AllowedWritePaths = [approved] };

        var result = PluginAgentDescriptorFence.Apply(Minimal() with { FileAccess = policy }, ceiling);

        result.IsAccepted.ShouldBeTrue();
        var effective = result.Descriptor.ShouldNotBeNull().FileAccess.ShouldNotBeNull();
        var validator = new BotNexus.Gateway.Security.DefaultPathValidator(effective, workspace);
        var target = Path.Combine(rebound, "secret.txt");
        (write ? validator.CanWrite(target) : validator.CanRead(target)).ShouldBeFalse(
            "a grant approved against cwd must not rebind against workspace outside the ceiling");
        effective.AllowedReadPaths.ShouldBeEmpty();
        effective.AllowedWritePaths.ShouldBeEmpty();
        result.Narrowings.ShouldNotBeEmpty();
    }

    [Fact]
    public void Apply_RelativeCeiling_DoesNotAuthorizeAbsoluteGrants()
    {
        var relative = Path.Combine("..", "shared-3941");
        var absolute = Path.GetFullPath(relative);
        var result = PluginAgentDescriptorFence.Apply(Minimal() with
        {
            FileAccess = new FileAccessPolicy { AllowedReadPaths = [absolute], AllowedWritePaths = [absolute] }
        }, new FileAccessPolicy { AllowedReadPaths = [relative], AllowedWritePaths = [relative] });

        result.IsAccepted.ShouldBeTrue();
        var policy = result.Descriptor.ShouldNotBeNull().FileAccess.ShouldNotBeNull();
        policy.AllowedReadPaths.ShouldBeEmpty();
        policy.AllowedWritePaths.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apply_RelativeDeny_RejectsInsteadOfTransplanting(bool fromCeiling)
    {
        var absolute = Path.GetFullPath("/shared-3941");
        var relative = Path.Combine("..", "secrets");
        var result = PluginAgentDescriptorFence.Apply(Minimal() with
        {
            FileAccess = new FileAccessPolicy
            {
                AllowedReadPaths = [absolute],
                DeniedPaths = fromCeiling ? [] : [relative]
            }
        }, new FileAccessPolicy
        {
            AllowedReadPaths = [absolute],
            DeniedPaths = fromCeiling ? [relative] : []
        });

        result.IsAccepted.ShouldBeFalse();
        result.Descriptor.ShouldBeNull();
        result.Rejections.ShouldContain(message => message.Contains("FileAccess.DeniedPaths", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_AbsoluteSubgrants_KeepDenyPrecedenceAndBoundaries_InRealValidator()
    {
        var root = Path.Combine(Path.GetTempPath(), "fence-3941");
        var allowed = Path.Combine(root, "allowed");
        var sub = Path.Combine(allowed, "sub");
        var denied = Path.Combine(sub, "secret");
        var sibling = allowed + "-sibling";
        var traversal = Path.Combine(allowed, "..", "outside");
        var result = PluginAgentDescriptorFence.Apply(Minimal() with
        {
            FileAccess = new FileAccessPolicy
            {
                AllowedReadPaths = [sub, sibling, traversal],
                AllowedWritePaths = [sub, sibling, traversal],
                DeniedPaths = ["*.private"]
            }
        }, new FileAccessPolicy { AllowedReadPaths = [allowed], AllowedWritePaths = [allowed], DeniedPaths = [denied] });

        result.IsAccepted.ShouldBeTrue();
        var policy = result.Descriptor.ShouldNotBeNull().FileAccess.ShouldNotBeNull();
        policy.AllowedReadPaths.ShouldBe([sub]);
        policy.AllowedWritePaths.ShouldBe([sub]);
        policy.DeniedPaths.ShouldContain(denied);
        policy.DeniedPaths.ShouldContain("*.private");
        var validator = new BotNexus.Gateway.Security.DefaultPathValidator(policy, Path.Combine(root, "workspace"));
        foreach (var target in new[] { Path.Combine(denied, "key"), Path.Combine(sub, "key.private"), sibling, traversal })
        {
            validator.CanRead(target).ShouldBeFalse();
            validator.CanWrite(target).ShouldBeFalse();
        }
        validator.CanRead(Path.Combine(sub, "public.txt")).ShouldBeTrue();
        validator.CanWrite(Path.Combine(sub, "public.txt")).ShouldBeTrue();
    }

    [Fact]
    public void Apply_RootCeiling_AndPlatformCaseComparison_ArePreserved()
    {
        var path = Path.Combine(Path.GetTempPath(), "fence-3941", "MixedCase");
        var root = Path.GetPathRoot(path).ShouldNotBeNull();
        var result = PluginAgentDescriptorFence.Apply(Minimal() with
        {
            FileAccess = new FileAccessPolicy { AllowedReadPaths = [path], AllowedWritePaths = [path] }
        }, new FileAccessPolicy { AllowedReadPaths = [root], AllowedWritePaths = [root] });
        result.IsAccepted.ShouldBeTrue();
        var rootPolicy = result.Descriptor.ShouldNotBeNull().FileAccess.ShouldNotBeNull();
        rootPolicy.AllowedReadPaths.ShouldBe([path]);
        rootPolicy.AllowedWritePaths.ShouldBe([path]);

        var alternateCase = Path.Combine(Path.GetDirectoryName(path).ShouldNotBeNull(), "mixedcase");
        var caseResult = PluginAgentDescriptorFence.Apply(Minimal() with
        {
            FileAccess = new FileAccessPolicy { AllowedReadPaths = [alternateCase], AllowedWritePaths = [alternateCase] }
        }, new FileAccessPolicy { AllowedReadPaths = [path], AllowedWritePaths = [path] });
        var casePolicy = caseResult.Descriptor.ShouldNotBeNull().FileAccess.ShouldNotBeNull();
        casePolicy.AllowedReadPaths.Count.ShouldBe(OperatingSystem.IsWindows() ? 1 : 0);
        casePolicy.AllowedWritePaths.Count.ShouldBe(OperatingSystem.IsWindows() ? 1 : 0);
    }

    [Theory]
    [InlineData("omitted", false)]
    [InlineData("omitted", true)]
    [InlineData("null", false)]
    [InlineData("null", true)]
    [InlineData("empty", false)]
    [InlineData("empty", true)]
    [InlineData("explicit", false)]
    [InlineData("explicit", true)]
    public void Apply_SerializedPolicy_PreservesCeilingDenials_InRealValidator(string shape, bool glob)
    {
        var root = Path.Combine(Path.GetTempPath(), "plugin-denials-3969");
        var workspace = Path.Combine(root, "workspace");
        var protectedPath = Path.Combine(workspace, "protected", "key.secret");
        var neighbor = Path.Combine(workspace, "public.txt");
        var external = Path.Combine(root, "external");
        var candidate = DeserializePolicyShape(shape);
        if (shape is "omitted" or "null")
            candidate.FileAccess.ShouldBeNull("the regression must exercise the null-policy branch");
        var denial = glob ? "*.secret" : Path.GetDirectoryName(protectedPath).ShouldNotBeNull();
        var ceiling = new FileAccessPolicy
        {
            AllowedReadPaths = [external], AllowedWritePaths = [external], DeniedPaths = [denial]
        };

        var result = PluginAgentDescriptorFence.Apply(candidate, ceiling);

        result.IsAccepted.ShouldBeTrue();
        var effective = result.Descriptor.ShouldNotBeNull().FileAccess;
        var validator = new BotNexus.Gateway.Security.DefaultPathValidator(effective, workspace);
        validator.CanRead(protectedPath).ShouldBeFalse("omission must not erase the ceiling's read denial");
        validator.CanWrite(protectedPath).ShouldBeFalse("omission must not erase the ceiling's write denial");
        validator.CanRead(neighbor).ShouldBeTrue();
        validator.CanWrite(neighbor).ShouldBeTrue();
        validator.CanRead(Path.Combine(external, "file.txt")).ShouldBeFalse();
        validator.CanWrite(Path.Combine(external, "file.txt")).ShouldBeFalse();
        var policy = effective.ShouldNotBeNull();
        policy.AllowedReadPaths.ShouldBeEmpty();
        policy.AllowedWritePaths.ShouldBeEmpty();
        policy.DeniedPaths.ShouldContain(denial);
        if (shape == "explicit")
        {
            policy.DeniedPaths.ShouldContain("*.plugin-private");
            validator.CanRead(Path.Combine(workspace, "key.plugin-private")).ShouldBeFalse();
            validator.CanWrite(Path.Combine(workspace, "key.plugin-private")).ShouldBeFalse();
        }
    }

    [Theory]
    [InlineData("omitted")]
    [InlineData("null")]
    [InlineData("explicit")]
    public void Apply_SerializedPolicy_PreservesFilesystemRootCeilingDeny_InRealValidator(string shape)
    {
        var workspace = Path.Combine(Path.GetTempPath(), "plugin-root-denial-4041", "workspace");
        var filesystemRoot = Path.GetPathRoot(workspace).ShouldNotBeNull();
        var result = PluginAgentDescriptorFence.Apply(DeserializePolicyShape(shape), new FileAccessPolicy
        {
            DeniedPaths = [filesystemRoot]
        });

        result.IsAccepted.ShouldBeTrue();
        var policy = result.Descriptor.ShouldNotBeNull().FileAccess.ShouldNotBeNull();
        policy.AllowedReadPaths.ShouldBeEmpty();
        policy.AllowedWritePaths.ShouldBeEmpty();
        policy.DeniedPaths.ShouldContain(filesystemRoot);

        var validator = new BotNexus.Gateway.Security.DefaultPathValidator(policy, workspace);
        var descendant = Path.Combine(workspace, "nested", "secret.txt");
        validator.CanRead(descendant).ShouldBeFalse("plugin composition must retain root read denials");
        validator.CanWrite(descendant).ShouldBeFalse("plugin composition must retain root write denials");
    }

    [Theory]
    [InlineData("omitted")]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("explicit")]
    public void Apply_SerializedPolicy_RejectsAmbiguousCeilingDeny_EvenWhenOmitted(string shape)
    {
        var result = PluginAgentDescriptorFence.Apply(DeserializePolicyShape(shape), new FileAccessPolicy
        {
            DeniedPaths = [Path.Combine("..", "protected")]
        });

        result.IsAccepted.ShouldBeFalse();
        result.Descriptor.ShouldBeNull();
        result.Rejections.ShouldContain(message => message.Contains("FileAccess.DeniedPaths", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apply_OmittedPolicy_WithoutCeilingDenials_RetainsWorkspaceOnlyDefault(bool emptyCeiling)
    {
        var candidate = DeserializePolicyShape("omitted");
        var result = PluginAgentDescriptorFence.Apply(candidate, emptyCeiling ? new FileAccessPolicy() : null);

        result.IsAccepted.ShouldBeTrue();
        result.Descriptor.ShouldNotBeNull().FileAccess.ShouldBeNull();
        var root = Path.Combine(Path.GetTempPath(), "plugin-default-3969");
        var workspace = Path.Combine(root, "workspace");
        var validator = new BotNexus.Gateway.Security.DefaultPathValidator(result.Descriptor.FileAccess, workspace);
        validator.CanRead(Path.Combine(workspace, "file.txt")).ShouldBeTrue();
        validator.CanWrite(Path.Combine(workspace, "file.txt")).ShouldBeTrue();
        validator.CanRead(Path.Combine(root, "outside.txt")).ShouldBeFalse();
        validator.CanWrite(Path.Combine(root, "outside.txt")).ShouldBeFalse();
    }

    private static AgentDescriptor DeserializePolicyShape(string shape)
    {
        var field = shape switch
        {
            "omitted" => "",
            "null" => ",\"fileAccess\":null",
            "empty" => ",\"fileAccess\":{}",
            "explicit" => ",\"fileAccess\":{\"deniedPaths\":[\"*.plugin-private\"]}",
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        var json = "{\"id\":\"omission-agent\",\"model\":\"gpt-5\",\"provider\":\"github-copilot\"" + field + "}";
        return System.Text.Json.JsonSerializer.Deserialize<PluginAgentDefinition>(json)
            .ShouldNotBeNull().ToDescriptor("omission-plugin");
    }

    // ---- structural completeness -----------------------------------------

    [Fact]
    public void Classification_Covers_EverySettableDescriptorMember()
    {
        var settable = typeof(AgentDescriptor)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(p => p.SetMethod is not null && p.SetMethod.IsPublic)
            .Select(p => p.Name)
            .ToArray();

        settable.Length.ShouldBeGreaterThan(
            20,
            $"reflection returned {settable.Length} settable members, which is implausibly few - "
            + "the query broke and this test is vacuous.");

        var classified = PluginAgentDescriptorFence.DeclarableMembers
            .Concat(PluginAgentDescriptorFence.FencedMembers)
            .Concat(PluginAgentDescriptorFence.NarrowedMembers)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var member in settable)
        {
            classified.ShouldContain(
                member,
                $"settable member '{member}' has no fence classification. The structural default "
                + "must still FENCE it (see StructurallyFencedByDefault), but it should be "
                + "classified explicitly so the decision is reviewed.");
        }
    }

    [Fact]
    public void UnclassifiedMembers_AreFencedByDefault_NotPermitted()
    {
        // The load-bearing structural property of clause 4: the fence's default is deny.
        foreach (var member in PluginAgentDescriptorFence.FencedMembers)
        {
            PluginAgentDescriptorFence.DeclarableMembers.ShouldNotContain(
                member,
                $"'{member}' is fenced yet reported as declarable - the classifications overlap.");
            PluginAgentDescriptorFence.IsDeclarable(member).ShouldBeFalse(
                $"fenced member '{member}' must not be declarable.");
        }

        PluginAgentDescriptorFence.IsDeclarable("SomeMemberAddedTomorrow").ShouldBeFalse(
            "a member the fence has never heard of must be fenced, not permitted. If this fails, "
            + "the default is permit and a property added to AgentDescriptor tomorrow becomes a "
            + "plugin-declarable privilege surface the moment it exists.");
    }

    // AgentId is required to construct the candidate and cannot be independently mutated into a
    // declaration. DefaultExtensionConfig is populated by the server from agents.defaults and is
    // not plugin-owned. Every other live fenced member must have a concrete mutation recipe below.
    private static IReadOnlyList<string> IdentityOnlyFencedExemptions { get; } =
    [
        nameof(AgentDescriptor.AgentId),
        nameof(AgentDescriptor.DefaultExtensionConfig),
    ];

    private static IReadOnlyDictionary<string, Func<AgentDescriptor, AgentDescriptor>> MutationRecipes { get; } =
        new Dictionary<string, Func<AgentDescriptor, AgentDescriptor>>(StringComparer.Ordinal)
        {
            [nameof(AgentDescriptor.Skills)] = baseline => baseline with
            {
                Skills = System.Text.Json.JsonSerializer.SerializeToElement(new { enabled = true })
            },
            [nameof(AgentDescriptor.DefaultSkills)] = baseline => baseline with
            {
                DefaultSkills = System.Text.Json.JsonSerializer.SerializeToElement(new { enabled = true })
            },
            [nameof(AgentDescriptor.Enabled)] = baseline => baseline with { Enabled = false },
            [nameof(AgentDescriptor.UsageParentSessionId)] = baseline => baseline with { UsageParentSessionId = BotNexus.Domain.Primitives.SessionId.From("parent") },
            [nameof(AgentDescriptor.Kind)] = baseline => baseline with { Kind = AgentKind.SubAgent },
            [nameof(AgentDescriptor.CompactionTokenCeiling)] = baseline => baseline with { CompactionTokenCeiling = 24_000 },
            [nameof(AgentDescriptor.IsolationStrategy)] = baseline => baseline with { IsolationStrategy = "container" },
            [nameof(AgentDescriptor.IsolationOptions)] = baseline => baseline with
            {
                IsolationOptions = new Dictionary<string, object?> { ["privileged"] = true }
            },
            [nameof(AgentDescriptor.ExtensionConfig)] = baseline => baseline with
            {
                ExtensionConfig = new Dictionary<string, System.Text.Json.JsonElement>
                {
                    ["x"] = System.Text.Json.JsonDocument.Parse("{}").RootElement
                }
            },
            [nameof(AgentDescriptor.ShellCommand)] = baseline => baseline with { ShellCommand = ["sh"] },
            [nameof(AgentDescriptor.SubAgentIds)] = baseline => baseline with { SubAgentIds = ["other"] },
            [nameof(AgentDescriptor.SubAgentRoles)] = baseline => baseline with { SubAgentRoles = ["admin"] },
            [nameof(AgentDescriptor.SessionAccessLevel)] = baseline => baseline with { SessionAccessLevel = "all" },
            [nameof(AgentDescriptor.SessionAllowedAgents)] = baseline => baseline with { SessionAllowedAgents = ["other"] },
            [nameof(AgentDescriptor.ConversationAccessLevel)] = baseline => baseline with { ConversationAccessLevel = "all" },
            [nameof(AgentDescriptor.ConversationAllowedAgents)] = baseline => baseline with
            {
                ConversationAllowedAgents = ["other"]
            },
        };
}
