using System.IO.Abstractions.TestingHelpers;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Configuration.Store;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;

namespace BotNexus.Skills.Tests;

public sealed class SkillsEndpointContributorTests
{
    private const string SkillsRoot = "/home/user/.botnexus/skills";

    [Theory]
    [InlineData(null)]
    [InlineData("{broken projection")]
    [InlineData("""{"agents":{"defaults":{"skills":{"protectionsEnabled":false}}}}""")]
    public async Task ProtectionsPolicy_UsesSqliteBackedPlatformOptions_RegardlessOfProjection(string? projection)
    {
        var directory = Directory.CreateTempSubdirectory("botnexus-skill-policy-");
        var fs = new System.IO.Abstractions.FileSystem();
        var path = Path.Combine(directory.FullName, "config.json");
        var storePath = ConfigStoreBootstrap.ResolveStorePath(path, fs);
        var store = new SqliteConfigStore($"Data Source={storePath}");
        try
        {
            var document = System.Text.Json.Nodes.JsonNode.Parse(
                """{"agents":{"defaults":{"skills":{"protectionsEnabled":true}}}}""")
                .ShouldBeOfType<System.Text.Json.Nodes.JsonObject>();
            await store.WriteDocumentAsync(document);
            if (projection is not null)
                await File.WriteAllTextAsync(path, projection);
            var monitor = Substitute.For<IOptionsMonitor<PlatformConfig>>();
            monitor.CurrentValue.Returns(PlatformConfigurationSources.BuildSnapshotForHome(directory.FullName));
            var contributor = new SkillsEndpointContributor(new BotNexusHome(fs, directory.FullName), monitor);

            contributor.ProtectionsEnabled.ShouldBeTrue();

            await store.WriteDocumentAsync(System.Text.Json.Nodes.JsonNode.Parse(
                """{"agents":{"defaults":{"skills":{"allowSkillCreation":false}}}}""")
                .ShouldBeOfType<System.Text.Json.Nodes.JsonObject>());
            monitor.CurrentValue.Returns(PlatformConfigurationSources.BuildSnapshotForHome(directory.FullName));
            contributor.ProtectionsEnabled.ShouldBeFalse();
            File.Exists(path).ShouldBe(projection is not null);
        }
        finally
        {
            ConfigStoreBootstrap.ReleaseConnections(storePath);
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedSupportFiles_ReadWriteAndDelete_UseOptInBoundaries(bool protectionsEnabled)
    {
        var outside = Path.Combine(Path.GetTempPath(), "skill-support-repository");
        var outsideFile = Path.Combine(outside, "guide.md");
        var root = Path.Combine(Path.GetTempPath(), "shared-skills");
        var references = Path.Combine(root, "hello-world", "references");
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [outsideFile] = new("Original guide")
        });
        fs.Directory.CreateDirectory(Path.GetDirectoryName(references).ShouldNotBeNull());
        fs.Directory.CreateSymbolicLink(references, outside);
        var relativeFile = "hello-world/references/guide.md";
        var request = new DefaultHttpContext().Request;
        using var body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""{"content":"Updated guide"}"""));
        request.Body = body;

        var read = SkillsEndpointContributor.GetSkillsPath(relativeFile, fs, root, protectionsEnabled);
        var directory = SkillsEndpointContributor.GetSkillsPath("hello-world/references", fs, root, protectionsEnabled);
        var write = await SkillsEndpointContributor.WriteSkillsPath(relativeFile, fs, request, root, protectionsEnabled);
        fs.File.ReadAllText(outsideFile).ShouldBe(protectionsEnabled ? "Original guide" : "Updated guide");
        var delete = SkillsEndpointContributor.DeleteSkillsPath(relativeFile, fs, root, protectionsEnabled: protectionsEnabled);

        if (protectionsEnabled)
        {
            read.GetType().Name.ShouldContain("Forbid");
            directory.GetType().Name.ShouldContain("Forbid");
            write.GetType().Name.ShouldContain("Forbid");
            delete.GetType().Name.ShouldContain("Forbid");
            fs.File.ReadAllText(outsideFile).ShouldBe("Original guide");
        }
        else
        {
            var fileResponse = read.ShouldBeOfType<Microsoft.AspNetCore.Http.HttpResults.Ok<SkillsFileResponse>>()
                .Value.ShouldNotBeNull();
            fileResponse.Content.ShouldBe("Original guide");
            fileResponse.Path.ShouldBe(relativeFile);
            var directoryResponse = directory.ShouldBeOfType<Microsoft.AspNetCore.Http.HttpResults.Ok<SkillsDirectoryResponse>>()
                .Value.ShouldNotBeNull();
            directoryResponse.Path.ShouldBe("hello-world/references");
            directoryResponse.Entries.ShouldHaveSingleItem().Path.ShouldBe(relativeFile);
            write.GetType().Name.ShouldContain("NoContent");
            delete.GetType().Name.ShouldContain("NoContent");
            fs.File.Exists(outsideFile).ShouldBeFalse();
        }
    }

    [Fact]
    public void GetSkillsRoot_WhenDirectoryDoesNotExist_ReturnsEmptyResponse()
    {
        var fs = new MockFileSystem();

        var result = SkillsEndpointContributor.GetSkillsRoot(fs, SkillsRoot);

        var okResult = result.ShouldBeOfType<Microsoft.AspNetCore.Http.HttpResults.Ok<SkillsDirectoryResponse>>();
        okResult.Value!.Entries.ShouldBeEmpty();
        okResult.Value.Path.ShouldBe(string.Empty);
    }

    [Fact]
    public void GetSkillsRoot_WhenDirectoryExists_ReturnsEntries()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{SkillsRoot}/my-skill/SKILL.md"] = new MockFileData("# My Skill"),
            [$"{SkillsRoot}/my-skill/scripts/run.ps1"] = new MockFileData("Write-Host 'hello'")
        });

        var result = SkillsEndpointContributor.GetSkillsRoot(fs, SkillsRoot, depth: 2);

        var okResult = result.ShouldBeOfType<Microsoft.AspNetCore.Http.HttpResults.Ok<SkillsDirectoryResponse>>();
        okResult.Value!.Entries.Count.ShouldBe(1);
        okResult.Value.Entries[0].Name.ShouldBe("my-skill");
        okResult.Value.Entries[0].Type.ShouldBe("directory");
    }

    [Fact]
    public void GetSkillsRoot_InvalidDepth_ReturnsBadRequest()
    {
        var fs = new MockFileSystem();

        var result = SkillsEndpointContributor.GetSkillsRoot(fs, SkillsRoot, depth: -1);

        result.ShouldBeAssignableTo<Microsoft.AspNetCore.Http.IResult>();
        // Bad request for invalid depth
        result.GetType().Name.ShouldContain("BadRequest");
    }

    [Fact]
    public void GetSkillsPath_WhenFileExists_ReturnsTextContent()
    {
        var content = "# My Skill\nDescription here.";
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{SkillsRoot}/my-skill/SKILL.md"] = new MockFileData(content)
        });

        var result = SkillsEndpointContributor.GetSkillsPath("my-skill/SKILL.md", fs, SkillsRoot);

        var okResult = result.ShouldBeOfType<Microsoft.AspNetCore.Http.HttpResults.Ok<SkillsFileResponse>>();
        okResult.Value!.Content.ShouldBe(content);
        okResult.Value.Type.ShouldBe("text");
        okResult.Value.Path.ShouldBe("my-skill/SKILL.md");
    }

    [Fact]
    public void GetSkillsPath_WhenDirectoryExists_ReturnsDirectoryListing()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{SkillsRoot}/my-skill/SKILL.md"] = new MockFileData("content"),
            [$"{SkillsRoot}/my-skill/scripts/run.ps1"] = new MockFileData("script")
        });

        var result = SkillsEndpointContributor.GetSkillsPath("my-skill", fs, SkillsRoot);

        var okResult = result.ShouldBeOfType<Microsoft.AspNetCore.Http.HttpResults.Ok<SkillsDirectoryResponse>>();
        okResult.Value!.Type.ShouldBe("directory");
        okResult.Value.Entries.Count.ShouldBeGreaterThan(0);
    }

    [Fact]
    public void GetSkillsPath_AbsolutePath_ReturnsBadRequest()
    {
        var fs = new MockFileSystem();

        var result = SkillsEndpointContributor.GetSkillsPath("/etc/passwd", fs, SkillsRoot, protectionsEnabled: true);

        result.GetType().Name.ShouldContain("BadRequest");
    }

    [Fact]
    public void GetSkillsPath_PathTraversal_ReturnsForbid()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{SkillsRoot}/my-skill/SKILL.md"] = new MockFileData("content"),
            ["/home/user/secret.txt"] = new MockFileData("secret")
        });

        var result = SkillsEndpointContributor.GetSkillsPath("../secret.txt", fs, SkillsRoot, protectionsEnabled: true);

        result.GetType().Name.ShouldContain("Forbid");
    }

    [Fact]
    public void GetSkillsPath_NonExistentFile_ReturnsNotFound()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{SkillsRoot}/my-skill/SKILL.md"] = new MockFileData("content")
        });

        var result = SkillsEndpointContributor.GetSkillsPath("my-skill/missing.md", fs, SkillsRoot);

        result.GetType().Name.ShouldContain("NotFound");
    }

    [Fact]
    public void GetSkillsPath_NullCharInPath_ReturnsBadRequest()
    {
        var fs = new MockFileSystem();

        var result = SkillsEndpointContributor.GetSkillsPath("my-skill\0/SKILL.md", fs, SkillsRoot);

        result.GetType().Name.ShouldContain("BadRequest");
    }

    [Fact]
    public void DeleteSkillsPath_WhenFileExists_DeletesAndReturnsNoContent()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{SkillsRoot}/my-skill/temp.md"] = new MockFileData("temporary")
        });

        var result = SkillsEndpointContributor.DeleteSkillsPath("my-skill/temp.md", fs, SkillsRoot);

        result.GetType().Name.ShouldContain("NoContent");
        fs.File.Exists($"{SkillsRoot}/my-skill/temp.md").ShouldBeFalse();
    }

    [Fact]
    public void DeleteSkillsPath_NonEmptyDirectoryWithoutForce_ReturnsConflict()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{SkillsRoot}/my-skill/SKILL.md"] = new MockFileData("content")
        });

        var result = SkillsEndpointContributor.DeleteSkillsPath("my-skill", fs, SkillsRoot, force: false);

        result.GetType().Name.ShouldContain("Conflict");
    }

    [Fact]
    public void DeleteSkillsPath_NonEmptyDirectoryWithForce_Deletes()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{SkillsRoot}/my-skill/SKILL.md"] = new MockFileData("content")
        });

        var result = SkillsEndpointContributor.DeleteSkillsPath("my-skill", fs, SkillsRoot, force: true);

        result.GetType().Name.ShouldContain("NoContent");
        fs.Directory.Exists($"{SkillsRoot}/my-skill").ShouldBeFalse();
    }

    [Fact]
    public void DeleteSkillsPath_NonExistentFile_ReturnsNotFound()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{SkillsRoot}/my-skill/SKILL.md"] = new MockFileData("content")
        });

        var result = SkillsEndpointContributor.DeleteSkillsPath("my-skill/missing.md", fs, SkillsRoot);

        result.GetType().Name.ShouldContain("NotFound");
    }

    [Fact]
    public void DeleteSkillsPath_PathTraversal_ReturnsForbid()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{SkillsRoot}/my-skill/SKILL.md"] = new MockFileData("content"),
            ["/home/user/important.txt"] = new MockFileData("important")
        });

        var result = SkillsEndpointContributor.DeleteSkillsPath("../../important.txt", fs, SkillsRoot, protectionsEnabled: true);

        result.GetType().Name.ShouldContain("Forbid");
    }

    // Every other test here runs with MockFileSystem's default working directory, which sits at the
    // filesystem root and hides the bug below: seeding the symlink walk with a trimmed path root
    // ("/" trimmed to "") made each Path.Combine produce a relative path, so GetFullPath re-rooted
    // the result at the working directory and containment rejected every entry. In production the
    // gateway's working directory is its install folder, so the skills browser returned an empty
    // list and every file read answered 403 — with the directory sitting there fully populated.
    [Fact]
    public void GetSkillsRoot_WhenWorkingDirectoryIsNotTheFilesystemRoot_StillReturnsEntries()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{SkillsRoot}/my-skill/SKILL.md"] = new MockFileData("# My Skill"),
            ["/opt/app/BotNexus.dll"] = new MockFileData("binary")
        });
        fs.Directory.SetCurrentDirectory("/opt/app");

        var result = SkillsEndpointContributor.GetSkillsRoot(fs, SkillsRoot, depth: 2);

        var okResult = result.ShouldBeOfType<Microsoft.AspNetCore.Http.HttpResults.Ok<SkillsDirectoryResponse>>();
        okResult.Value!.Entries.Count.ShouldBe(1);
        okResult.Value.Entries[0].Name.ShouldBe("my-skill");
    }

    [Fact]
    public void GetSkillsPath_WhenWorkingDirectoryIsNotTheFilesystemRoot_ReadsTheFile()
    {
        var fs = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            [$"{SkillsRoot}/my-skill/SKILL.md"] = new MockFileData("# My Skill"),
            ["/opt/app/BotNexus.dll"] = new MockFileData("binary")
        });
        fs.Directory.SetCurrentDirectory("/opt/app");

        var result = SkillsEndpointContributor.GetSkillsPath("my-skill/SKILL.md", fs, SkillsRoot);

        var okResult = result.ShouldBeOfType<Microsoft.AspNetCore.Http.HttpResults.Ok<SkillsFileResponse>>();
        okResult.Value!.Content.ShouldBe("# My Skill");
    }
}
