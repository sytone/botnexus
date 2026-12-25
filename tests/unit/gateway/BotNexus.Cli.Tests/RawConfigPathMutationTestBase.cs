using System.Text.Json.Nodes;
using BotNexus.Gateway.Configuration;
using Spectre.Console;

namespace BotNexus.Cli.Tests;

/// <summary>
/// Seeded real-config fixture for the #2057 raw config-path mutation tests. Linked into
/// BotNexus.Cli.Integration.Tests so the SQLite-store variants reuse the same canary document.
/// </summary>
public abstract class RawConfigPathMutationTestBase : IDisposable
{
    private readonly IAnsiConsole _originalConsole;

    /// <summary>Temporary home that owns the seeded <c>config.json</c>.</summary>
    protected string RootPath { get; }

    /// <summary>The seeded <c>config.json</c> every mutation targets.</summary>
    protected string ConfigPath { get; }

    /// <summary>Everything the command wrote through the ambient console.</summary>
    protected StringWriter Output { get; } = new();

    /// <summary>
    /// The canary document. Everything outside the single mutated node must survive verbatim.
    /// </summary>
    protected const string SeedConfig = """
        {
          "version": 1,
          "unknownRootField": "keep-me",
          "unknownRootObject": { "nested": { "deep": [1, 2, 3] } },
          "gateway": {
            "listenUrl": "http://localhost:5099",
            "defaultAgentId": "assistant",
            "unknownGatewayField": "gateway-canary",
            "locations": {
              "vault": {
                "type": "filesystem",
                "path": "/data/vault",
                "description": "seeded",
                "unknownLocationField": "location-canary"
              }
            },
            "extensions": {
              "acme-extension": {
                "enabled": true,
                "opaqueExtensionState": { "cursor": "abc123", "tuning": [0.1, 0.2] }
              }
            }
          },
          "providers": {
            "copilot": {
              "enabled": true,
              "apiKey": "sk-super-secret",
              "baseUrl": "https://api.example.test",
              "defaultModel": "gpt-4.1",
              "api": "openai-completions",
              "models": ["gpt-4.1", "gpt-5"],
              "reasoning": true,
              "unknownProviderField": "provider-canary"
            }
          },
          "agents": {
            "defaults": {
              "provider": "copilot",
              "model": "gpt-4.1"
            },
            "assistant": {
              "provider": "copilot",
              "model": "gpt-4.1",
              "displayName": "Assistant",
              "unknownAgentField": "agent-canary"
            }
          }
        }
        """;

    protected RawConfigPathMutationTestBase()
    {
        _originalConsole = AnsiConsole.Console;
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(Output),
            Interactive = InteractionSupport.No
        });

        RootPath = Path.Combine(Path.GetTempPath(), "botnexus-2057-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(RootPath);
        ConfigPath = Path.Combine(RootPath, "config.json");
        File.WriteAllText(ConfigPath, SeedConfig);
    }

    /// <summary>Restores the original console and removes the temporary home.</summary>
    public void Dispose()
    {
        AnsiConsole.Console = _originalConsole;
        Output.Dispose();
        if (Directory.Exists(RootPath))
            Directory.Delete(RootPath, recursive: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Reads the current on-disk projection.</summary>
    protected JsonObject ReadRoot() => JsonNode.Parse(File.ReadAllText(ConfigPath))!.AsObject();

    /// <summary>
    /// Asserts every canary that the mutation under test was not supposed to touch is still present
    /// and unchanged, and that the document still reloads through the real loader.
    /// </summary>
    protected void AssertCanariesSurvive()
    {
        var root = ReadRoot();

        root["unknownRootField"]!.GetValue<string>().ShouldBe("keep-me");
        root["unknownRootObject"]!["nested"]!["deep"]!.AsArray().Count.ShouldBe(3);

        var gateway = root["gateway"]!.AsObject();
        gateway["unknownGatewayField"]!.GetValue<string>().ShouldBe("gateway-canary");
        gateway["extensions"]!["acme-extension"]!["opaqueExtensionState"]!["cursor"]!
            .GetValue<string>().ShouldBe("abc123");

        // agents.defaults is the reserved entry the loader extracts into [JsonIgnore] AgentDefaults;
        // a typed round-trip deleted it outright.
        root["agents"]!["defaults"]!["model"]!.GetValue<string>().ShouldBe("gpt-4.1");

        // Fresh reload must succeed and be error-free.
        var reloaded = PlatformConfigLoader.Load(ConfigPath, validateOnLoad: false);
        PlatformConfigLoader.Validate(reloaded).ShouldBeEmpty();
    }
}
