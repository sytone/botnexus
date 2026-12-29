using BotNexus.Cli.Commands;
using BotNexus.Cli.Commands.Doctor;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Configuration.Store;
using Shouldly;
using Spectre.Console;
using System.Text.Json.Nodes;

namespace BotNexus.Cli.Tests.Commands;

[Collection("AnsiConsole")]
public sealed class DoctorConfigCommandTests : DoctorConfigCommandTestBase
{
    private static async Task<string> WriteTempConfigAsync(string json)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"botnexus-doctor-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "config.json");
        await File.WriteAllTextAsync(path, json);
        return path;
    }

    [Fact]
    public async Task DoctorConfig_ReturnsMissingFileError_WhenConfigAbsent()
    {
        var cmd = new DoctorConfigCommand(CliTestConfiguration.Mutation);
        var result = await cmd.ExecuteAsync(
            "/nonexistent/path/config.json",
            autoApply: true, dryRun: false, verbose: false,
            CancellationToken.None);
        result.ShouldBe(1);
    }

    [Fact]
    public async Task DoctorConfig_ReturnsZero_WhenConfigAlreadyComplete()
    {
        var fullConfig = """
            {
              "gateway": {
                "extensionLoader": { "enabled": true },
                "compaction": { "summarizationModel": "claude-haiku-4.5" }
              },
              "cron": { "enabled": true, "tickIntervalSeconds": 60 },
              "agents": {
                "defaults": {
                  "memory": { "enabled": true, "indexing": "auto" },
                  "skills": { "enabled": true }
                }
              }
            }
            """;
        var configPath = await WriteTempConfigAsync(fullConfig);
        try
        {
            var cmd = new DoctorConfigCommand(CliTestConfiguration.Mutation);
            var result = await cmd.ExecuteAsync(
                configPath,
                autoApply: false, dryRun: false, verbose: false,
                CancellationToken.None);
            result.ShouldBe(0);
        }
        finally
        {
            File.Delete(configPath);
            Directory.Delete(Path.GetDirectoryName(configPath)!, recursive: true);
        }
    }

    [Fact]
    public async Task DoctorConfig_AppliesSkillsDefaultToMinimalConfig()
    {
        // Minimal config — missing extensions, skills default, and cron
        var minimal = """
            {
              "gateway": {
                "listenUrl": "http://0.0.0.0:5005"
              },
              "agents": {
                "defaults": {}
              }
            }
            """;
        var configPath = await WriteTempConfigAsync(minimal);
        try
        {
            var cmd = new DoctorConfigCommand(CliTestConfiguration.Mutation);
            var result = await cmd.ExecuteAsync(
                configPath,
                autoApply: true, dryRun: false, verbose: false,
                CancellationToken.None);
            result.ShouldBe(0);

            var written = await File.ReadAllTextAsync(configPath);
            var root = JsonNode.Parse(written)!.AsObject();

            // skills default applied
            var skillsEnabled = root["agents"]!["defaults"]!["skills"]!["enabled"]!.GetValue<bool>();
            skillsEnabled.ShouldBeTrue();

            // cron applied
            root["cron"]!["enabled"]!.GetValue<bool>().ShouldBeTrue();

            // memory applied
            root["agents"]!["defaults"]!["memory"]!["enabled"]!.GetValue<bool>().ShouldBeTrue();

            // existing gateway setting preserved
            written.ShouldContain("0.0.0.0");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(configPath)!, recursive: true);
        }
    }

    [Theory]
    [InlineData("copilot-x", "github-copilot", "acme.ghe.com.evil")]
    [InlineData("openai", "openai", "acme.ghe.com")]
    public async Task DoctorConfig_DryRun_RefusesAHostTheProviderRefuses(string instance, string type, string host)
    {
        var configPath = await WriteTempConfigAsync(
            $$$"""{"gateway":{"listenUrl":"http://0.0.0.0:5005"},"providers":{"{{{instance}}}":{"type":"{{{type}}}","host":"{{{host}}}" } } }""");
        try
        {
            var original = await File.ReadAllTextAsync(configPath);

            var result = await new DoctorConfigCommand(CliTestConfiguration.Mutation).ExecuteAsync(
                configPath,
                autoApply: true, dryRun: true, verbose: false,
                CancellationToken.None);

            result.ShouldBe(1);
            (await File.ReadAllTextAsync(configPath)).ShouldBe(original);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(configPath) ?? configPath, recursive: true);
        }
    }

    [Fact]
    public async Task DoctorConfig_NonInteractive_WithApplicableCheck_DoesNotHang_AndSkips()
    {
        // Regression for #2196: a config that HAS applicable checks, run with
        // autoApply:false under a non-interactive stdin (as in `dotnet test`),
        // must NOT block on AnsiConsole.Confirm. It should skip the fixes,
        // leave the file unchanged, and return 0 promptly.
        var minimal = "{\"gateway\":{\"listenUrl\":\"http://0.0.0.0:5005\"}}";
        var configPath = await WriteTempConfigAsync(minimal);
        try
        {
            var originalContent = await File.ReadAllTextAsync(configPath);

            var cmd = new DoctorConfigCommand(CliTestConfiguration.Mutation);
            // 20s guard: if the interactivity guard regresses this will block
            // forever, so fail fast instead of hanging the whole test host.
            var exec = cmd.ExecuteAsync(
                configPath,
                autoApply: false, dryRun: false, verbose: false,
                CancellationToken.None);
            var completed = await Task.WhenAny(exec, Task.Delay(TimeSpan.FromSeconds(20)));
            completed.ShouldBe((Task)exec, "doctor config blocked on an interactive prompt with no stdin (regression of #2196)");

            var result = await exec;
            result.ShouldBe(0);

            // Non-interactive + no --yes: nothing applied, file untouched.
            var afterContent = await File.ReadAllTextAsync(configPath);
            afterContent.ShouldBe(originalContent);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(configPath)!, recursive: true);
        }
    }

    [Fact]
    public async Task DoctorConfig_DryRun_DoesNotWriteChanges()
    {
        var minimal = "{\"gateway\":{\"listenUrl\":\"http://0.0.0.0:5005\"}}";
        var configPath = await WriteTempConfigAsync(minimal);
        try
        {
            var originalContent = await File.ReadAllTextAsync(configPath);

            var cmd = new DoctorConfigCommand(CliTestConfiguration.Mutation);
            await cmd.ExecuteAsync(
                configPath,
                autoApply: true, dryRun: true, verbose: false,
                CancellationToken.None);

            var afterContent = await File.ReadAllTextAsync(configPath);
            afterContent.ShouldBe(originalContent);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(configPath)!, recursive: true);
        }
    }
    [Fact]
    public async Task DoctorConfig_LegacyExtensions_DryRunPreviewsWithoutWritingJson()
    {
        var configPath = await WriteTempConfigAsync(LegacyExtensionsJson);
        try
        {
            var before = await File.ReadAllTextAsync(configPath);

            var result = await new DoctorConfigCommand(CliTestConfiguration.Mutation).ExecuteAsync(
                configPath, autoApply: true, dryRun: true, verbose: false, CancellationToken.None);

            result.ShouldBe(0);
            (await File.ReadAllTextAsync(configPath)).ShouldBe(before);
            ConsoleOutput.ToString().ShouldContain("legacy-gateway-extensions");
            ConsoleOutput.ToString().ShouldContain("would apply");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(configPath)!, recursive: true);
        }
    }

    [Fact]
    public async Task DoctorConfig_LegacyExtensions_YesWritesCanonicalJsonShape()
    {
        var configPath = await WriteTempConfigAsync(LegacyExtensionsJson);
        try
        {
            await new DoctorConfigCommand(CliTestConfiguration.Mutation).ExecuteAsync(
                configPath, autoApply: true, dryRun: false, verbose: false, CancellationToken.None);

            var written = await File.ReadAllTextAsync(configPath);
            written.ShouldContain("legacy-only");
            written.ShouldContain("canonicalUnknown");
            written.ShouldContain("\"token\": null");
            written.ShouldNotContain("\"defaults\": {\n        \"legacy-only\"");
            var document = ConfigDocument.Parse(written);
            LegacyGatewayExtensionsMigration.IsApplicable(document).ShouldBeFalse();
            document.TryGetString("gateway.extensionLoader.path", out var loaderPath).ShouldBeTrue();
            loaderPath.ShouldBe("legacy/extensions");
            document.GetBool("gateway.extensionLoader.enabled").ShouldBeTrue(
                "the legacy migration preserves false, then the separately accepted extensions-block doctor check enables the loader");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(configPath)!, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DoctorConfig_UnsafeLegacyMigration_ReturnsNonzeroAndDoesNotWrite(bool dryRun)
    {
        const string unsafeJson = """
            {
              "gateway": {
                "extensionLoader": null,
                "extensions": { "path": "legacy/extensions" }
              }
            }
            """;
        var configPath = await WriteTempConfigAsync(unsafeJson);
        try
        {
            var before = await File.ReadAllTextAsync(configPath);

            var result = await new DoctorConfigCommand(CliTestConfiguration.Mutation).ExecuteAsync(
                configPath, autoApply: true, dryRun, verbose: false, CancellationToken.None);

            result.ShouldBe(1);
            (await File.ReadAllTextAsync(configPath)).ShouldBe(before);
            ConsoleOutput.ToString().ShouldContain("gateway.extensionLoader");
            ConsoleOutput.ToString().ShouldContain("not modified");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(configPath)!, recursive: true);
        }
    }

    [Fact]
    public void ApplyAcceptedChecks_ReplaysOnlyAcceptedChecksAndRechecksApplicability()
    {
        var document = ConfigDocument.Parse("{}");
        var accepted = new PathSettingCheck("accepted", "gateway.extensionLoader.enabled");
        var rejected = new PathSettingCheck("rejected", "cron.enabled");

        DoctorConfigCommand.ApplyAcceptedChecks(document, [accepted]);

        document.GetBool("gateway.extensionLoader.enabled").ShouldBeTrue();
        document.GetBool("cron.enabled").ShouldBeNull();
        accepted.ApplyCount.ShouldBe(1);
        rejected.ApplyCount.ShouldBe(0);

        DoctorConfigCommand.ApplyAcceptedChecks(document, [accepted]);
        accepted.ApplyCount.ShouldBe(1);
    }

    private sealed class PathSettingCheck(string id, string path) : IConfigCheck
    {
        public string Id => id;
        public string Description => id;
        public string FixDescription => id;
        public int ApplyCount { get; private set; }
        public bool IsApplicable(ConfigDocument config) => config.GetBool(path) is not true;
        public void Apply(ConfigDocument config)
        {
            ApplyCount++;
            config.Set(path, true);
        }
    }
}
