using System.IO.Abstractions;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotNexus.Cli;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Configuration.Store;
using Shouldly;
using Spectre.Console;

namespace BotNexus.Cli.Integration.Tests;

public sealed class CliJsonOutputTests : IDisposable
{
    private const string Seed = """
        {"version":1,"gateway":{"listenUrl":"http://localhost:5099","defaultAgentId":"assistant"},
         "providers":{"copilot":{"enabled":true,"defaultModel":"gpt-4.1"}},
         "agents":{"assistant":{"provider":"copilot","model":"gpt-4.1"}}}
        """;
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"botnexus-json-{Guid.NewGuid():N}");
    private readonly TextWriter _originalOut = Console.Out;
    private readonly TextWriter _originalError = Console.Error;
    private readonly IAnsiConsole _originalAnsi = AnsiConsole.Console;
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();
    private readonly StringWriter _banner = new();

    public CliJsonOutputTests()
    {
        Directory.CreateDirectory(_home);
        File.WriteAllText(Path.Combine(_home, "config.json"), Seed);
        Console.SetOut(_out);
        Console.SetError(_error);
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(_out),
            Ansi = AnsiSupport.No,
            Interactive = InteractionSupport.No
        });
    }

    [Theory]
    [InlineData("gateway.listenUrl", JsonValueKind.String)]
    [InlineData("gateway", JsonValueKind.Object)]
    public async Task Get_Json_ProducesOneNativeValueWithNoBannerOrVerboseText(string key, JsonValueKind kind)
    {
        var exit = await InvokeAsync("--output-format", "json", "config", "get", key, "--verbose");

        exit.ShouldBe(0);
        using var result = JsonDocument.Parse(_out.ToString());
        result.RootElement.ValueKind.ShouldBe(kind);
        _banner.ToString().ShouldBeEmpty();
        _error.ToString().ShouldBeEmpty();
    }

    [Fact]
    public async Task Set_Json_ReturnsReceiptWithoutEchoingValueAndPersists()
    {
        var exit = await InvokeAsync("config", "set", "gateway.listenUrl", "http://localhost:6099",
            "--output-format", "json", "--verbose");

        exit.ShouldBe(0);
        using var result = JsonDocument.Parse(_out.ToString());
        result.RootElement.GetProperty("key").GetString().ShouldBe("gateway.listenUrl");
        result.RootElement.GetProperty("backends").GetArrayLength().ShouldBeGreaterThan(0);
        _out.ToString().ShouldNotContain("http://localhost:6099");
        JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_home, "config.json")))
            .ShouldNotBeNull()["gateway"].ShouldNotBeNull()["listenUrl"].ShouldNotBeNull()
            .GetValue<string>().ShouldBe("http://localhost:6099");
        _banner.ToString().ShouldBeEmpty();
    }

    [Fact]
    public async Task Set_Json_ValidationFailureLeavesStdoutEmpty()
    {
        var before = await File.ReadAllTextAsync(Path.Combine(_home, "config.json"));
        var exit = await InvokeAsync("config", "set", "gateway.notASetting", "bad", "--output-format", "json");

        exit.ShouldNotBe(0);
        _out.ToString().ShouldBeEmpty();
        _error.ToString().ShouldNotBeNullOrWhiteSpace();
        (await File.ReadAllTextAsync(Path.Combine(_home, "config.json"))).ShouldBe(before);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("conflicting")]
    public async Task Get_Json_UsesSqliteWithMissingOrUnreliableProjection(string projection)
    {
        var configPath = Path.Combine(_home, "config.json");
        var storePath = ConfigStoreBootstrap.ResolveStorePath(configPath, new FileSystem());
        await ConfigStoreBootstrap.PopulateAsync(storePath, JsonNode.Parse(Seed).ShouldBeOfType<JsonObject>());
        if (projection == "missing")
            File.Delete(configPath);
        else
            await File.WriteAllTextAsync(configPath, projection == "corrupt"
                ? "{ invalid"
                : """{"gateway":{"listenUrl":"http://localhost:9999"}}""");

        (await InvokeAsync("config", "get", "gateway.listenUrl", "--output-format", "json")).ShouldBe(0);
        using var result = JsonDocument.Parse(_out.ToString());
        result.RootElement.GetString().ShouldBe("http://localhost:5099");
    }

    [Fact]
    public async Task Set_Json_SqliteOnlyDoesNotCreateProjection()
    {
        var configPath = Path.Combine(_home, "config.json");
        var storePath = ConfigStoreBootstrap.ResolveStorePath(configPath, new FileSystem());
        await ConfigStoreBootstrap.PopulateAsync(storePath, JsonNode.Parse(Seed).ShouldBeOfType<JsonObject>());
        File.Delete(configPath);

        (await InvokeAsync("config", "set", "gateway.listenUrl", "http://localhost:6099",
            "--output-format", "json")).ShouldBe(0);
        using var result = JsonDocument.Parse(_out.ToString());
        result.RootElement.GetProperty("backends").EnumerateArray()
            .Any(backend => backend.GetProperty("name").GetString() == "sqlite").ShouldBeTrue();
        File.Exists(configPath).ShouldBeFalse();
        var entries = await new SqliteConfigStore($"Data Source={storePath}").ReadEntriesAsync();
        entries["gateway.listenUrl"].Value.ShouldBe("\"http://localhost:6099\"");
    }

    [Fact]
    public async Task UnsupportedCommand_Json_IsRejectedBeforeMutation()
    {
        var before = await File.ReadAllTextAsync(Path.Combine(_home, "config.json"));
        var exit = await InvokeAsync("agent", "add", "new-agent", "--output-format", "json");

        exit.ShouldNotBe(0);
        _out.ToString().ShouldBeEmpty();
        _error.ToString().ShouldContain("not supported", Case.Insensitive);
        (await File.ReadAllTextAsync(Path.Combine(_home, "config.json"))).ShouldBe(before);
    }

    [Fact]
    public async Task Backups_Json_EmptyListIsArray()
    {
        (await InvokeAsync("config", "backups", "list", "--output-format", "json")).ShouldBe(0);
        using var result = JsonDocument.Parse(_out.ToString());
        result.RootElement.ValueKind.ShouldBe(JsonValueKind.Array);
        result.RootElement.GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Schema_Json_ReturnsPathAndStillCreatesSchema()
    {
        var path = Path.Combine(_home, "schema.json");
        (await InvokeAsync("config", "schema", "--output", path, "--output-format", "json")).ShouldBe(0);
        using var result = JsonDocument.Parse(_out.ToString());
        result.RootElement.GetProperty("path").GetString().ShouldBe(path);
        File.Exists(path).ShouldBeTrue();
    }

    [Fact]
    public async Task StoreStatus_Json_ReturnsStructuredDisabledState()
    {
        (await InvokeAsync("config", "store", "status", "--output-format", "json")).ShouldBe(0);
        using var result = JsonDocument.Parse(_out.ToString());
        result.RootElement.GetProperty("enabled").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task StoreLifecycle_Json_ReturnsReceiptsAndKeepsExistingSideEffects()
    {
        (await InvokeAsync("config", "store", "enable", "--output-format", "json")).ShouldBe(0);
        using (var enabled = JsonDocument.Parse(_out.ToString()))
            enabled.RootElement.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        _out.GetStringBuilder().Clear();

        (await InvokeAsync("config", "store", "status", "--output-format", "json")).ShouldBe(0);
        using (var status = JsonDocument.Parse(_out.ToString()))
            status.RootElement.GetProperty("entries").GetInt32().ShouldBeGreaterThan(0);
        _out.GetStringBuilder().Clear();

        (await InvokeAsync("config", "store", "disable", "--output-format", "json")).ShouldBe(0);
        using var disabled = JsonDocument.Parse(_out.ToString());
        disabled.RootElement.GetProperty("changed").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task BackupAndRestore_Json_UsesMetadataAndPreservesDryRun()
    {
        var backups = Path.Combine(_home, "backups");
        Directory.CreateDirectory(backups);
        const string id = "config-20260101-101500-before-change";
        await File.WriteAllTextAsync(Path.Combine(backups, id + ".json"), Seed);
        var before = await File.ReadAllTextAsync(Path.Combine(_home, "config.json"));

        (await InvokeAsync("config", "backups", "list", "--output-format", "json")).ShouldBe(0);
        using (var list = JsonDocument.Parse(_out.ToString()))
            list.RootElement.EnumerateArray().Single().GetProperty("id").GetString().ShouldBe(id);
        _out.GetStringBuilder().Clear();

        (await InvokeAsync("config", "restore", id, "--output-format", "json")).ShouldBe(0);
        using var restore = JsonDocument.Parse(_out.ToString());
        restore.RootElement.GetProperty("dryRun").GetBoolean().ShouldBeTrue();
        restore.RootElement.GetProperty("restored").GetBoolean().ShouldBeFalse();
        (await File.ReadAllTextAsync(Path.Combine(_home, "config.json"))).ShouldBe(before);
    }

    [Fact]
    public async Task Parity_Json_ReportsUnavailableComparisonWithoutInventingCounts()
    {
        (await InvokeAsync("config", "store", "parity", "--output-format", "json")).ShouldBe(3);
        using var result = JsonDocument.Parse(_out.ToString());
        result.RootElement.GetProperty("status").GetString().ShouldBe("disabled");
        result.RootElement.GetProperty("compared").GetBoolean().ShouldBeFalse();
        result.RootElement.GetProperty("changedCount").ValueKind.ShouldBe(JsonValueKind.Null);
        _out.ToString().ShouldNotContain(_home);
    }

    [Fact]
    public async Task Reconcile_Json_RefusalWritesOnlyDiagnostics()
    {
        (await InvokeAsync("config", "store", "reconcile", "--output-format", "json")).ShouldNotBe(0);
        _out.ToString().ShouldBeEmpty();
        _error.ToString().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Reconcile_Json_PreviewDoesNotApplyChanges()
    {
        var configPath = Path.Combine(_home, "config.json");
        var storePath = ConfigStoreBootstrap.ResolveStorePath(configPath, new FileSystem());
        await ConfigStoreBootstrap.PopulateAsync(storePath, JsonNode.Parse(Seed).ShouldBeOfType<JsonObject>());
        var before = await File.ReadAllTextAsync(configPath);

        (await InvokeAsync("config", "store", "reconcile", "--output-format", "json")).ShouldBe(0);
        using var result = JsonDocument.Parse(_out.ToString());
        result.RootElement.GetProperty("status").GetString().ShouldBe("preview");
        result.RootElement.GetProperty("applied").GetBoolean().ShouldBeFalse();
        (await File.ReadAllTextAsync(configPath)).ShouldBe(before);
    }

    [Fact]
    public async Task Help_Json_DoesNotPrintHumanTextOnStdout()
    {
        (await InvokeAsync("config", "get", "--help", "--output-format", "json")).ShouldNotBe(0);
        _out.ToString().ShouldBeEmpty();
        _error.ToString().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Restore_Json_UnknownBackupWritesOnlyDiagnostics()
    {
        (await InvokeAsync("config", "restore", "missing", "--output-format", "json")).ShouldNotBe(0);
        _out.ToString().ShouldBeEmpty();
        _error.ToString().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Get_Default_KeepsHumanOutput()
    {
        (await InvokeAsync("config", "get", "gateway.listenUrl", "--verbose")).ShouldBe(0);
        _out.ToString().ShouldContain("http://localhost:5099");
        _out.ToString().ShouldContain("Read key:");
        _banner.ToString().ShouldNotBeEmpty();
    }

    private Task<int> InvokeAsync(params string[] args)
        => CliApp.RunAsync([.. args, "--target", _home], _banner);

    public void Dispose()
    {
        AnsiConsole.Console = _originalAnsi;
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);
        ConfigStoreBootstrap.ReleaseConnections(ConfigStoreBootstrap.ResolveStorePath(
            Path.Combine(_home, "config.json"), new FileSystem()));
        Directory.Delete(_home, recursive: true);
        _out.Dispose();
        _error.Dispose();
        _banner.Dispose();
    }
}
