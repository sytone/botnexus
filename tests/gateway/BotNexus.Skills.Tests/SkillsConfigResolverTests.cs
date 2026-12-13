using System.Text.Json;
using System.IO.Abstractions.TestingHelpers;
using BotNexus.Domain.Primitives;
using BotNexus.Skills;
using BotNexus.Gateway.Abstractions.Models;
using Shouldly;

namespace BotNexus.Skills.Tests;

public sealed class SkillsConfigResolverTests
{
    [Theory]
    [InlineData(null, """{"allowSkillCreation":false,"allowSkillDeletion":false,"allowSharedSkillManagement":false,"allowSymlinkedSkills":false,"trustMode":2}""", false)]
    [InlineData("""{"maxLoadedSkills":7}""", """{"protectionsEnabled":true,"allowSkillCreation":false}""", true)]
    [InlineData("""{"protectionsEnabled":false}""", """{"protectionsEnabled":true,"allowSkillCreation":false}""", false)]
    [InlineData("""{"ProtectionsEnabled":true}""", """{"protectionsEnabled":false,"allowSkillCreation":false}""", true)]
    public async Task Resolve_ProtectionsOptIn_OverridesLegacyRestrictions(
        string? named, string defaults, bool shouldBlock)
    {
        var config = SkillsConfigResolver.Resolve(Descriptor(namedJson: named, defaultJson: defaults));
        config.ShouldNotBeNull();
        var fs = new MockFileSystem();
        var root = Path.Combine(Path.GetTempPath(), "opt-in-skills");
        var manager = new SkillManagerTool(root, null, config, fs);

        var result = await manager.ExecuteAsync("opt-in-management", new Dictionary<string, object?>
        {
            ["action"] = "create", ["name"] = "hello-world", ["scope"] = "agent",
            ["content"] = "---\nname: hello-world\ndescription: A private greeting\n---\nHello, world!"
        });

        var text = string.Join("", result.Content.Select(c => c.Value));
        text.Contains("Error:", StringComparison.Ordinal).ShouldBe(shouldBlock);
        fs.File.Exists(Path.Combine(root, "hello-world", "SKILL.md")).ShouldBe(!shouldBlock);
    }

    [Theory]
    [InlineData("allowSkillCreation", false)]
    [InlineData("allowSkillCreation", true)]
    [InlineData("allowSkillDeletion", false)]
    [InlineData("allowSkillDeletion", true)]
    public async Task Resolve_WritePermission_InheritsRestrictionsUnlessExplicitlyOverridden(
        string permission, bool explicitOverride)
    {
        var named = explicitOverride
            ? JsonSerializer.Serialize(new Dictionary<string, bool> { [permission] = true })
            : """{"maxLoadedSkills":7}""";
        var defaults = JsonSerializer.Serialize(new Dictionary<string, bool> { ["protectionsEnabled"] = true, [permission] = false });
        var config = SkillsConfigResolver.Resolve(Descriptor(namedJson: named, defaultJson: defaults));
        config.ShouldNotBeNull();
        var fs = new MockFileSystem();
        var root = Path.Combine(Path.GetTempPath(), "restricted-agent", "skills");
        var skillPath = Path.Combine(root, "local-skill", "SKILL.md");
        var content = "---\nname: local-skill\ndescription: A reusable procedure\n---\nBody.";
        var deleting = permission == "allowSkillDeletion";
        if (deleting)
            fs.AddFile(skillPath, new MockFileData(content));
        var tool = new SkillManagerTool(root, null, null, config, fs);

        var result = await tool.ExecuteAsync("write-permission", new Dictionary<string, object?>
        {
            ["action"] = deleting ? "delete" : "create",
            ["name"] = "local-skill",
            ["scope"] = "agent",
            ["content"] = content
        });

        var text = string.Join("", result.Content.Select(value => value.Value));
        if (explicitOverride)
            text.ShouldNotContain("Error:");
        else
            text.ShouldContain("Error:");
        fs.File.Exists(skillPath).ShouldBe(deleting ? !explicitOverride : explicitOverride);
    }

    [Theory]
    [InlineData(null, "{}", false)]
    [InlineData(null, """{"allowSymlinkedSkills":true}""", true)]
    [InlineData("""{"maxLoadedSkills":7}""", """{"allowSymlinkedSkills":true}""", true)]
    [InlineData("""{"allowSymlinkedSkills":false}""", """{"allowSymlinkedSkills":true}""", false)]
    [InlineData("""{"AllowSymlinkedSkills":true}""", """{"allowSymlinkedSkills":false}""", true)]
    [InlineData("""{"allowSymlinkedSkills":true,"AllowSymlinkedSkills":false}""", """{"allowSymlinkedSkills":true}""", false)]
    public void Resolve_SymlinkPermission_UsesExplicitScopePrecedence(string? named, string defaults, bool expected)
    {
        var resolved = SkillsConfigResolver.Resolve(Descriptor(namedJson: named, defaultJson: defaults));

        resolved.ShouldNotBeNull();
        resolved.AllowSymlinkedSkills.ShouldBe(expected);
    }

    [Fact]
    public void AgentDefaultFalse_DisablesSharedManagementForInheritingAgent()
    {
        var resolved = SkillsConfigResolver.Resolve(Descriptor(defaultJson: """{"allowSharedSkillManagement":false}"""));

        resolved.ShouldNotBeNull();
        resolved.AllowSharedSkillManagement.ShouldBeFalse();
    }

    [Fact]
    public void NamedFalse_OverridesAgentDefaultTrue()
    {
        var resolved = SkillsConfigResolver.Resolve(Descriptor(
            namedJson: """{"allowSharedSkillManagement":false}""",
            defaultJson: """{"allowSharedSkillManagement":true}"""));

        resolved.ShouldNotBeNull();
        resolved.AllowSharedSkillManagement.ShouldBeFalse();
    }

    [Fact]
    public void NamedPartialConfig_InheritsAgentDefaultFalse()
    {
        var resolved = SkillsConfigResolver.Resolve(Descriptor(
            namedJson: """{"maxLoadedSkills":7}""",
            defaultJson: """{"allowSharedSkillManagement":false}"""));

        resolved.ShouldNotBeNull();
        resolved.MaxLoadedSkills.ShouldBe(7);
        resolved.AllowSharedSkillManagement.ShouldBeFalse();
    }

    [Fact]
    public void NamedTrue_OverridesAgentDefaultFalse()
    {
        var resolved = SkillsConfigResolver.Resolve(Descriptor(
            namedJson: """{"allowSharedSkillManagement":true}""",
            defaultJson: """{"allowSharedSkillManagement":false}"""));

        resolved.ShouldNotBeNull();
        resolved.AllowSharedSkillManagement.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void Resolve_DuplicatePermission_MatchesTypedBinding(bool namedScope, bool caseVariant, bool finalValue)
    {
        var json = DuplicatePermission(caseVariant, finalValue);
        var descriptor = namedScope
            ? Descriptor(namedJson: json)
            : Descriptor(defaultJson: json);
        var bound = namedScope
            ? SkillsJson.Bind<SkillsConfig>(descriptor)
            : descriptor.DefaultSkills is { } defaults ? SkillsJson.Bind<SkillsConfig>(defaults) : null;

        bound.ShouldNotBeNull();
        bound.AllowSharedSkillManagement.ShouldBe(finalValue);
        var resolved = SkillsConfigResolver.Resolve(descriptor);
        resolved.ShouldNotBeNull();
        resolved.AllowSharedSkillManagement.ShouldBe(bound.AllowSharedSkillManagement);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void Resolve_DuplicatePermission_PreservesScopePrecedence(bool namedScope, bool caseVariant, bool finalValue)
    {
        var duplicateJson = DuplicatePermission(caseVariant, finalValue);
        var oppositeJson = JsonSerializer.Serialize(new { allowSharedSkillManagement = !finalValue });
        var descriptor = namedScope
            ? Descriptor(namedJson: duplicateJson, defaultJson: oppositeJson)
            : Descriptor(namedJson: """{"maxLoadedSkills":7}""", defaultJson: duplicateJson);

        var resolved = SkillsConfigResolver.Resolve(descriptor);
        resolved.ShouldNotBeNull();
        resolved.AllowSharedSkillManagement.ShouldBe(finalValue);
        if (!namedScope)
            resolved.MaxLoadedSkills.ShouldBe(7);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Resolve_DuplicatePermissionEndingFalse_BlocksSharedWrite(bool namedScope, bool caseVariant)
    {
        var json = DuplicatePermission(caseVariant, finalValue: false);
        var descriptor = namedScope
            ? Descriptor(namedJson: json, defaultJson: """{"allowSharedSkillManagement":true}""")
            : Descriptor(namedJson: """{"maxLoadedSkills":7}""", defaultJson: json);
        var resolved = SkillsConfigResolver.Resolve(descriptor);
        resolved.ShouldNotBeNull();
        resolved.ProtectionsEnabled = true;
        var fs = new MockFileSystem();
        var tool = new SkillManagerTool("/agent/skills", "/workspace/skills", "/shared/skills", resolved, fs);

        var result = await tool.ExecuteAsync("duplicate-permission", new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["name"] = "team-skill",
            ["scope"] = "shared",
            ["content"] = "---\nname: team-skill\ndescription: A test skill\n---\n# Team skill\nBody."
        });

        string.Join("", result.Content.Select(c => c.Value)).ShouldContain("AllowSharedSkillManagement");
        fs.Directory.Exists("/shared/skills/team-skill").ShouldBeFalse();
    }

    private static string DuplicatePermission(bool caseVariant, bool finalValue)
    {
        var finalName = caseVariant ? "AllowSharedSkillManagement" : "allowSharedSkillManagement";
        return $$"""{"allowSharedSkillManagement":{{JsonSerializer.Serialize(!finalValue)}},"{{finalName}}":{{JsonSerializer.Serialize(finalValue)}}} """;
    }

    private static AgentDescriptor Descriptor(string? namedJson = null, string? defaultJson = null)
        => new()
        {
            AgentId = AgentId.From("test-agent"),
            DisplayName = "Test Agent",
            ModelId = "model",
            ApiProvider = "provider",
            Skills = Settings(namedJson),
            DefaultSkills = Settings(defaultJson)
        };

    private static JsonElement? Settings(string? json)
    {
        if (json is null)
            return null;

        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
