using System.Text.Json;
using System.Text.Json.Nodes;
using BotNexus.Cli.Commands;
using BotNexus.Cli.Tests.Commands.Provider;
using BotNexus.Gateway.Configuration;
using Shouldly;
using Spectre.Console;

namespace BotNexus.Cli.Tests;

/// <summary>
/// Acceptance tests for issue #2057: targeted CLI config mutations must rewrite the exact raw
/// JSON path they mean to change and nothing else.
/// </summary>
/// <remarks>
/// <para>
/// Every test seeds a REAL temporary <c>config.json</c> containing the four categories of data the
/// old typed whole-root rewrite silently destroyed: the reserved <c>agents.defaults</c> entry the
/// loader lifts out of <c>Agents</c>, unknown root keys, unknown child keys nested inside known
/// sections, and extension-owned JSON. Secrets and the full set of known provider fields are seeded
/// too so field-erasure regressions surface.
/// </para>
/// <para>
/// Each test then executes exactly ONE targeted mutation and asserts (a) only the intended semantic
/// delta occurred, (b) the file reloads cleanly, and - for the rejection cases - (c) the original
/// file is byte-for-byte unchanged when validation rejects the candidate.
/// </para>
/// </remarks>
[Collection("AnsiConsole")]
public sealed class RawConfigPathMutationTests : RawConfigPathMutationTestBase
{
    [Fact]
    public async Task Config_set_rewrites_only_the_addressed_path()
    {
        var before = File.ReadAllText(ConfigPath);

        var exitCode = await new ConfigCommands(new ConfigPathResolver(), CliTestConfiguration.Mutation)
            .ExecuteSetAsync("gateway.listenUrl", "http://localhost:6001", ConfigPath, verbose: false, CancellationToken.None);

        exitCode.ShouldBe(0);
        File.ReadAllText(ConfigPath).ShouldNotBe(before);

        var root = ReadRoot();
        root["gateway"]!["listenUrl"]!.GetValue<string>().ShouldBe("http://localhost:6001");
        root["gateway"]!["defaultAgentId"]!.GetValue<string>().ShouldBe("assistant");
        AssertCanariesSurvive();
    }

    [Fact]
    public async Task Config_set_preserves_provider_secret_and_all_known_fields()
    {
        var exitCode = await new ConfigCommands(new ConfigPathResolver(), CliTestConfiguration.Mutation)
            .ExecuteSetAsync("gateway.listenUrl", "http://localhost:6002", ConfigPath, verbose: false, CancellationToken.None);

        exitCode.ShouldBe(0);

        var provider = ReadRoot()["providers"]!["copilot"]!.AsObject();
        provider["apiKey"]!.GetValue<string>().ShouldBe("sk-super-secret");
        provider["reasoning"]!.GetValue<bool>().ShouldBeTrue();
        provider["unknownProviderField"]!.GetValue<string>().ShouldBe("provider-canary");
        provider["models"]!.AsArray().Count.ShouldBe(2);
    }

    [Fact]
    public async Task Config_set_leaves_file_untouched_when_the_candidate_is_rejected()
    {
        var before = File.ReadAllText(ConfigPath);

        // gateway.listenUrl must use http/https; an ftp URL is a well-formed string that the typed
        // coercion accepts but the validator rejects, so it exercises exactly the "candidate built,
        // then rejected" path that must never reach disk.
        var exitCode = await new ConfigCommands(new ConfigPathResolver(), CliTestConfiguration.Mutation)
            .ExecuteSetAsync("gateway.listenUrl", "ftp://localhost:6001", ConfigPath, verbose: false, CancellationToken.None);

        exitCode.ShouldBe(1);
        File.ReadAllText(ConfigPath).ShouldBe(before);
    }

    [Fact]
    public async Task Agent_add_inserts_only_the_new_entry()
    {
        var exitCode = await new AgentCommands(CliTestConfiguration.Mutation)
            .ExecuteAddAsync("librarian", "copilot", "gpt-4.1", enabled: true, ConfigPath, verbose: false, CancellationToken.None);

        exitCode.ShouldBe(0);

        var agents = ReadRoot()["agents"]!.AsObject();
        agents["librarian"]!["model"]!.GetValue<string>().ShouldBe("gpt-4.1");
        agents["assistant"]!["unknownAgentField"]!.GetValue<string>().ShouldBe("agent-canary");
        AssertCanariesSurvive();
    }

    [Fact]
    public async Task Agent_remove_deletes_only_the_named_entry_and_keeps_defaults()
    {
        var exitCode = await new AgentCommands(CliTestConfiguration.Mutation)
            .ExecuteRemoveAsync("assistant", ConfigPath, verbose: false, CancellationToken.None);

        exitCode.ShouldBe(0);

        var agents = ReadRoot()["agents"]!.AsObject();
        agents.ContainsKey("assistant").ShouldBeFalse();
        agents.ContainsKey("defaults").ShouldBeTrue();

        var root = ReadRoot();
        root["unknownRootField"]!.GetValue<string>().ShouldBe("keep-me");
        root["providers"]!["copilot"]!["apiKey"]!.GetValue<string>().ShouldBe("sk-super-secret");
    }

    [Fact]
    public async Task Provider_add_patches_only_supplied_fields_and_preserves_capabilities()
    {
        var exitCode = await ProviderCliTestServices.Command().ExecuteAddAsync(
            RootPath,
            "copilot",
            api: null,
            apiKey: null,
            baseUrl: "https://api.updated.test",
            defaultModel: null,
            models: [],
            enabled: true,
            verbose: false,
            CancellationToken.None);

        exitCode.ShouldBe(0);

        var provider = ReadRoot()["providers"]!["copilot"]!.AsObject();
        provider["baseUrl"]!.GetValue<string>().ShouldBe("https://api.updated.test");

        // Everything not supplied must survive - including the secret, the capability flag, the
        // model allowlist, and the unknown field the typed graph does not model.
        provider["apiKey"]!.GetValue<string>().ShouldBe("sk-super-secret");
        provider["defaultModel"]!.GetValue<string>().ShouldBe("gpt-4.1");
        provider["api"]!.GetValue<string>().ShouldBe("openai-completions");
        provider["reasoning"]!.GetValue<bool>().ShouldBeTrue();
        provider["models"]!.AsArray().Count.ShouldBe(2);
        provider["unknownProviderField"]!.GetValue<string>().ShouldBe("provider-canary");
        AssertCanariesSurvive();
    }

    [Fact]
    public async Task Provider_remove_deletes_only_the_named_unassigned_provider()
    {
        var seededRoot = ReadRoot();
        var providers = seededRoot["providers"]!.AsObject();
        providers["unused"] = providers["copilot"]!.DeepClone();
        await File.WriteAllTextAsync(ConfigPath, seededRoot.ToJsonString());

        var exitCode = await ProviderCliTestServices.Command()
            .ExecuteRemoveAsync(RootPath, "unused", verbose: false, CancellationToken.None);

        exitCode.ShouldBe(0);

        var root = ReadRoot();
        root["providers"]!.AsObject().ContainsKey("unused").ShouldBeFalse();
        root["providers"]!.AsObject().ContainsKey("copilot").ShouldBeTrue();
        root["unknownRootField"]!.GetValue<string>().ShouldBe("keep-me");
        root["agents"]!["defaults"]!["model"]!.GetValue<string>().ShouldBe("gpt-4.1");
    }

    [Fact]
    public async Task Locations_add_inserts_only_the_new_location()
    {
        var target = Path.Combine(RootPath, "notes");
        Directory.CreateDirectory(target);

        var exitCode = await new LocationsCommand(CliTestConfiguration.Mutation).ExecuteAddAsync(
            "notes",
            "filesystem",
            target,
            endpoint: null,
            connectionString: null,
            description: "notes location",
            ConfigPath,
            verbose: false,
            CancellationToken.None);

        exitCode.ShouldBe(0);

        var locations = ReadRoot()["gateway"]!["locations"]!.AsObject();
        locations["notes"]!["type"]!.GetValue<string>().ShouldBe("filesystem");
        locations["vault"]!["unknownLocationField"]!.GetValue<string>().ShouldBe("location-canary");
        AssertCanariesSurvive();
    }

    [Fact]
    public async Task Locations_update_patches_only_supplied_fields()
    {
        var target = Path.Combine(RootPath, "moved");
        Directory.CreateDirectory(target);

        var exitCode = await new LocationsCommand(CliTestConfiguration.Mutation).ExecuteUpdateAsync(
            "vault",
            target,
            endpoint: null,
            description: null,
            ConfigPath,
            verbose: false,
            CancellationToken.None);

        exitCode.ShouldBe(0);

        var vault = ReadRoot()["gateway"]!["locations"]!["vault"]!.AsObject();
        vault["path"]!.GetValue<string>().ShouldBe(target);
        vault["description"]!.GetValue<string>().ShouldBe("seeded");
        vault["unknownLocationField"]!.GetValue<string>().ShouldBe("location-canary");
        AssertCanariesSurvive();
    }

    [Fact]
    public async Task Locations_delete_removes_only_the_named_location()
    {
        var exitCode = await new LocationsCommand(CliTestConfiguration.Mutation)
            .ExecuteDeleteAsync("vault", ConfigPath, verbose: false, CancellationToken.None);

        exitCode.ShouldBe(0);

        ReadRoot()["gateway"]!["locations"]!.AsObject().ContainsKey("vault").ShouldBeFalse();
        AssertCanariesSurvive();
    }

    [Fact]
    public async Task Agent_import_replaces_the_entry_without_disturbing_the_rest_of_the_document()
    {
        var template = new AgentTemplate
        {
            Agent = new AgentTemplateDescriptor
            {
                DisplayName = "Imported",
                ApiProvider = "copilot",
                ModelId = "gpt-4.1"
            }
        };
        var templatePath = Path.Combine(RootPath, "librarian.agent.json");
        await File.WriteAllTextAsync(templatePath, template.ToJson(), CancellationToken.None);

        var exitCode = await new AgentCommands(CliTestConfiguration.Mutation).ExecuteImportAsync(
            templatePath,
            ConfigPath,
            idOverride: "librarian",
            sets: [],
            overwrite: false,
            verbose: false,
            CancellationToken.None);

        exitCode.ShouldBe(0);

        var agents = ReadRoot()["agents"]!.AsObject();
        agents["librarian"]!["displayName"]!.GetValue<string>().ShouldBe("Imported");
        agents["assistant"]!["unknownAgentField"]!.GetValue<string>().ShouldBe("agent-canary");
        agents.ContainsKey("defaults").ShouldBeTrue();
        AssertCanariesSurvive();
    }


    [Fact]
    public void ValidateRawJson_rejects_a_candidate_that_would_not_reload()
    {
        var errors = PlatformConfigLoader.ValidateRawJson("""
            { "gateway": { "listenUrl": "ftp://localhost:1" }, "agents": {} }
            """,
                CliTestConfiguration.Mutation.ProviderAuth);

        errors.ShouldNotBeEmpty();
    }

    [Fact]
    public void ValidateRawJson_accepts_the_seeded_document()
    {
        PlatformConfigLoader.ValidateRawJson(SeedConfig, CliTestConfiguration.Mutation.ProviderAuth).ShouldBeEmpty();
    }

    [Fact]
    public void ValidateRawJson_reports_invalid_json_rather_than_throwing()
    {
        var errors = PlatformConfigLoader.ValidateRawJson("{ not json", CliTestConfiguration.Mutation.ProviderAuth);

        errors.ShouldNotBeEmpty();
        errors[0].ShouldContain("Invalid JSON");
    }

    [Fact]
    public async Task Writer_does_not_touch_the_file_when_the_candidate_is_rejected()
    {
        var writer = new PlatformConfigWriter(ConfigPath, new System.IO.Abstractions.FileSystem(), backup: null, writer: null, pristineStore: null, providerAuth: CliTestConfiguration.Mutation.ProviderAuth);
        var before = await File.ReadAllTextAsync(ConfigPath, CancellationToken.None);

        var errors = await writer.MutateValidatedAsync(
            root =>
            {
                root["gateway"]!["listenUrl"] = "ftp://localhost:1";
                return null;
            },
            "test-rejection",
            CancellationToken.None);

        errors.ShouldNotBeEmpty();
        (await File.ReadAllTextAsync(ConfigPath, CancellationToken.None)).ShouldBe(before);
    }

    [Fact]
    public async Task Writer_surfaces_a_mutation_abort_without_writing()
    {
        var writer = new PlatformConfigWriter(ConfigPath, new System.IO.Abstractions.FileSystem(), backup: null, writer: null, pristineStore: null, providerAuth: CliTestConfiguration.Mutation.ProviderAuth);
        var before = await File.ReadAllTextAsync(ConfigPath, CancellationToken.None);

        var errors = await writer.MutateValidatedAsync(
            _ => "cannot resolve key path",
            "test-abort",
            CancellationToken.None);

        errors.ShouldHaveSingleItem().ShouldBe("cannot resolve key path");
        (await File.ReadAllTextAsync(ConfigPath, CancellationToken.None)).ShouldBe(before);
    }

    [Fact]
    public async Task Agent_defaults_survives_a_full_mutation_sequence()
    {
        var agents = new AgentCommands(CliTestConfiguration.Mutation);
        var providers = ProviderCliTestServices.Command();

        (await agents.ExecuteAddAsync("librarian", "copilot", "gpt-4.1", true, ConfigPath, false, CancellationToken.None))
            .ShouldBe(0);
        (await providers.ExecuteAddAsync(RootPath, "local", "openai-completions", "k", "http://localhost:11434", "llama3", [], true, false, CancellationToken.None))
            .ShouldBe(0);
        (await new ConfigCommands(new ConfigPathResolver(), CliTestConfiguration.Mutation)
            .ExecuteSetAsync("gateway.listenUrl", "http://localhost:6003", ConfigPath, false, CancellationToken.None))
            .ShouldBe(0);
        (await agents.ExecuteRemoveAsync("librarian", ConfigPath, false, CancellationToken.None)).ShouldBe(0);

        var root = ReadRoot();
        root["agents"]!["defaults"]!["provider"]!.GetValue<string>().ShouldBe("copilot");
        root["unknownRootField"]!.GetValue<string>().ShouldBe("keep-me");
        root["providers"]!["copilot"]!["apiKey"]!.GetValue<string>().ShouldBe("sk-super-secret");
        root["providers"]!["local"]!["defaultModel"]!.GetValue<string>().ShouldBe("llama3");
        root["gateway"]!["extensions"]!["acme-extension"]!["opaqueExtensionState"]!["tuning"]!
            .AsArray().Count.ShouldBe(2);

        var reloaded = PlatformConfigLoader.Load(ConfigPath, validateOnLoad: false);
        reloaded.AgentDefaults.ShouldNotBeNull();
        PlatformConfigLoader.Validate(reloaded).ShouldBeEmpty();
    }

    [Fact]
    public void Seeded_document_is_a_faithful_baseline()
    {
        // Guards the fixture itself: if the seed ever stops containing the categories under test the
        // preservation assertions above would pass vacuously.
        var root = ReadRoot();
        root.ContainsKey("unknownRootField").ShouldBeTrue();
        root["agents"]!.AsObject().ContainsKey("defaults").ShouldBeTrue();
        root["providers"]!["copilot"]!.AsObject().ContainsKey("reasoning").ShouldBeTrue();
        JsonSerializer.Deserialize<JsonObject>(SeedConfig).ShouldNotBeNull();
    }
}