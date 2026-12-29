using System.CommandLine;
using System.Text.Json;
using System.Text.RegularExpressions;
using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Cli.Commands;
using BotNexus.Cli.Commands.Provider;
using BotNexus.Cli.Tests.Commands.Provider;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using AuthFileCredentialStore = BotNexus.Cli.Commands.Provider.AuthFileCredentialStore;

namespace BotNexus.Cli.Tests.Commands;

[Collection("AnsiConsole")]
public partial class ProviderCommandTests : IDisposable
{
    private readonly IAnsiConsole _originalConsole;
    private readonly StringWriter _output = new();

    public ProviderCommandTests()
    {
        // Redirect the static AnsiConsole to a per-test StringWriter so that
        // production code calling AnsiConsole.MarkupLine does not race with
        // other test classes that may dispose the shared writer.
        _originalConsole = AnsiConsole.Console;
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(_output),
            Ansi = AnsiSupport.No,
            Interactive = InteractionSupport.No,
            // CI enrichers (GitHub Actions, ...) would otherwise force colour back on.
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
        });
        AnsiConsole.Console.Profile.Width = 300;
    }

    public void Dispose()
    {
        AnsiConsole.Console = _originalConsole;
    }

    [Theory]
    [InlineData("entra-default")]
    [InlineData("managed-identity")]
    [InlineData("user-assigned-managed-identity")]
    public async Task ExecuteListAsync_FoundryEntra_DisplaysConfiguredModeNotMissingKey(string mode)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var command = ProviderCliTestServices.Command();
            (await InvokeAddAsync(command, tempDir, FoundryAddArgs(
                "foundry", "https://example.services.ai.azure.com/openai/v1", mode,
                mode == "user-assigned-managed-identity" ? "00000000-0000-0000-0000-000000000001" : null,
                null, "deployment"))).ShouldBe(0);
            _output.GetStringBuilder().Clear();

            (await command.ExecuteListAsync(tempDir, false, CancellationToken.None)).ShouldBe(0);

            _output.ToString().ShouldContain(mode);
            _output.ToString().ShouldContain("configured; not validated");
            _output.ToString().ShouldNotContain("none");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AddForm_MarkupInTheInstanceName_IsConfirmedLiterally()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var services = ProviderCliTestServices.CreateWithAcmeOnly();
            var command = services.GetRequiredService<ProviderCommand>();

            (await InvokeAddAsync(command, tempDir, ["--name", "work[/]team", "--type", "acme"])).ShouldBe(0);

            AnsiEscapeSequence().Replace(_output.ToString(), string.Empty).ShouldContain("✓ acme work[/]team added.");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void AuthFileEntry_serializes_in_GatewayAuthManager_compatible_format()
    {
        var entry = new AuthFileCredentialStore.AuthFileEntry
        {
            Type = "oauth",
            Refresh = "ghu_refresh_token",
            Access = "tid=copilot_session_token",
            Expires = 1700000000000,
            Endpoint = "https://api.individual.githubcopilot.com"
        };

        var json = JsonSerializer.Serialize(entry, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        // Verify the JSON uses the exact property names GatewayAuthManager expects
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("type").GetString().ShouldBe("oauth");
        root.GetProperty("refresh").GetString().ShouldBe("ghu_refresh_token");
        root.GetProperty("access").GetString().ShouldBe("tid=copilot_session_token");
        root.GetProperty("expires").GetInt64().ShouldBe(1700000000000);
        root.GetProperty("endpoint").GetString().ShouldBe("https://api.individual.githubcopilot.com");
    }

    [Fact]
    public void AuthFileEntry_roundtrips_through_dictionary_serialization()
    {
        var entries = new Dictionary<string, AuthFileCredentialStore.AuthFileEntry>(StringComparer.OrdinalIgnoreCase)
        {
            ["github-copilot"] = new()
            {
                Type = "oauth",
                Refresh = "refresh123",
                Access = "access456",
                Expires = 1700000000000,
                Endpoint = "https://api.githubcopilot.com"
            }
        };

        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        var json = JsonSerializer.Serialize(entries, options);
        var deserialized = JsonSerializer.Deserialize<Dictionary<string, AuthFileCredentialStore.AuthFileEntry>>(
            json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        deserialized.ShouldNotBeNull();
        deserialized.ShouldContainKey("github-copilot");
        deserialized["github-copilot"].Type.ShouldBe("oauth");
        deserialized["github-copilot"].Refresh.ShouldBe("refresh123");
        deserialized["github-copilot"].Access.ShouldBe("access456");
        deserialized["github-copilot"].Expires.ShouldBe(1700000000000);
        deserialized["github-copilot"].Endpoint.ShouldBe("https://api.githubcopilot.com");
    }

    [Fact]
    public void AuthFileEntry_omits_null_endpoint()
    {
        var entry = new AuthFileCredentialStore.AuthFileEntry
        {
            Type = "oauth",
            Refresh = "r",
            Access = "a",
            Expires = 100
        };

        var json = JsonSerializer.Serialize(entry, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        json.ShouldNotContain("endpoint");
    }

    [Fact]
    public void AuthFileEntry_expires_stores_milliseconds()
    {
        // CopilotOAuth returns ExpiresAt in seconds; auth.json stores milliseconds
        long expiresAtSeconds = 1700000000;
        var entry = new AuthFileCredentialStore.AuthFileEntry
        {
            Expires = expiresAtSeconds * 1000
        };

        entry.Expires.ShouldBe(1700000000000);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ this is not json")]
    [InlineData("""{"providers":{"stored":{"enabled":false,"apiKey":"sk-json-projection-9999"}}}""")]
    public async Task ExecuteListAsync_SqliteStore_ListsTheStoredProvidersWhateverTheProjectionHolds(string? projection)
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        var storePath = Path.Combine(home, ConfigStoreBootstrap.StoreFileName);
        try
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(
                """{"providers":{"stored":{"enabled":true,"apiKey":"sk-sqlite-store-1234"}}}""").ShouldNotBeNull().AsObject();
            await ConfigStoreBootstrap.PopulateAsync(storePath, root);
            if (projection is not null)
                await File.WriteAllTextAsync(Path.Combine(home, "config.json"), projection);

            (await ProviderCliTestServices.Command().ExecuteListAsync(home, false, CancellationToken.None)).ShouldBe(0);

            var row = _output.ToString().ReplaceLineEndings("\n").Split('\n').Single(line => line.Contains("stored"));
            row.ShouldContain("Yes");
            row.ShouldContain("sk-s...1234");
            _output.ToString().ShouldNotContain("sk-j...9999");
            _output.ToString().ShouldNotContain("No providers configured.");
        }
        finally
        {
            ConfigStoreBootstrap.ReleaseConnections(storePath);
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteListAsync_ReadableProjectionThatFailsValidation_StillListsItsProviders()
    {
        // A semantically invalid but readable projection is what an operator lists while repairing
        // it; only a source that cannot be read at all is an unreadable authority.
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(home, "config.json"),
                """{"providers":{"repairing":{"type":"openai","host":"acme.ghe.com","apiKey":"sk-repair-0000"}}}""");

            (await ProviderCliTestServices.Command().ExecuteListAsync(home, false, CancellationToken.None)).ShouldBe(0);

            _output.ToString().ShouldContain("repairing");
            _output.ToString().ShouldNotContain("Could not read the provider configuration");
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Theory]
    [InlineData("config.sqlite")]
    [InlineData("config.json")]
    public async Task ExecuteListAsync_UnreadableAuthority_FailsInsteadOfReportingNoProviders(string authority)
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        var storePath = Path.Combine(home, ConfigStoreBootstrap.StoreFileName);
        try
        {
            // With a store the store is the authority; without one the projection is.
            await File.WriteAllTextAsync(Path.Combine(home, authority), "{ this is neither sqlite nor json");

            var exit = await ProviderCliTestServices.Command().ExecuteListAsync(home, false, CancellationToken.None);

            exit.ShouldNotBe(0);
            _output.ToString().ShouldContain("Could not read the provider configuration");
            _output.ToString().ShouldNotContain("No providers configured.");
        }
        finally
        {
            ConfigStoreBootstrap.ReleaseConnections(storePath);
            Directory.Delete(home, recursive: true);
        }
    }

    [Theory]
    [InlineData("config.sqlite")]
    [InlineData("config.json")]
    public async Task ExecuteDefaultAsync_UnreadableAuthority_FailsWithoutLaunchingTheSetupWizard(string authority)
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        var storePath = Path.Combine(home, ConfigStoreBootstrap.StoreFileName);
        try
        {
            // With a store the store is the authority; without one the projection is.
            await File.WriteAllTextAsync(Path.Combine(home, authority), "{ this is neither sqlite nor json");

            var exit = await ProviderCliTestServices.Command().ExecuteDefaultAsync(home, false, CancellationToken.None);

            exit.ShouldNotBe(0);
            _output.ToString().ShouldContain("Could not read the provider configuration");
            _output.ToString().ShouldNotContain("Starting provider setup wizard");
        }
        finally
        {
            ConfigStoreBootstrap.ReleaseConnections(storePath);
            Directory.Delete(home, recursive: true);
        }
    }
    [Fact]
    public async Task ExecuteSetupAsync_UnknownPreselectedProvider_ListsKnownProvidersAndFails()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var services = ProviderCliTestServices.CreateWithAcmeOnly();
            var exit = await services.GetRequiredService<ProviderCommand>().ExecuteSetupAsync(
                tempDir, false, "nope", CancellationToken.None);

            exit.ShouldBe(1);
            _output.ToString().ReplaceLineEndings("\n").ShouldBe(
                "Unknown provider 'nope'. Known providers: acme.\n" +
                "For any other provider, use botnexus provider add.\n");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteSetupAsync_PreselectedOAuthProviderWithInvalidSavedHost_FailsBeforeAnyPrompt()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            await File.WriteAllTextAsync(configPath, """
                { "providers": { "github-copilot": { "enabled": true, "apiKey": "auth:github-copilot", "host": "acme.ghe.com.evil" } } }
                """);

            var exit = await ProviderCliTestServices.Command().ExecuteSetupAsync(
                tempDir, false, "github-copilot", CancellationToken.None);

            exit.ShouldBe(1);
            _output.ToString().ReplaceLineEndings("\n").ShouldBe(
                "Provider 'github-copilot' has an invalid saved host. Pass --host github.com or --host SUBDOMAIN.ghe.com.\n");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteListAsync_DescribesEachCredentialShape()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            await File.WriteAllTextAsync(configPath, """
                {
                  "providers": {
                    "signed-in": { "enabled": true, "apiKey": "auth:signed-in" },
                    "long-key": { "enabled": true, "apiKey": "sk-abcdefghijkl" },
                    "short-key": { "enabled": false, "apiKey": "short" },
                    "keyless": { "enabled": true }
                  }
                }
                """);

            (await ProviderCliTestServices.Command().ExecuteListAsync(tempDir, false, CancellationToken.None)).ShouldBe(0);

            var rows = _output.ToString().ReplaceLineEndings("\n").Split('\n');
            rows.Single(row => row.Contains("signed-in")).ShouldContain("OAuth");
            rows.Single(row => row.Contains("long-key")).ShouldContain("sk-a...ijkl");
            rows.Single(row => row.Contains("short-key")).ShouldContain("configured");
            rows.Single(row => row.Contains("keyless")).ShouldContain("none");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AuthFileCredentialStore_NamedInstance_PreservesOtherCredentialEntries()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var authPath = Path.Combine(tempDir, "auth.json");
            await File.WriteAllTextAsync(authPath, """
                {
                  "github-copilot": {
                    "type": "oauth",
                    "refresh": "default-refresh",
                    "access": "default-access",
                    "expires": 1700000000000,
                    "endpoint": "https://api.individual.githubcopilot.com"
                  }
                }
                """);

            await new AuthFileCredentialStore().SaveAsync(
                tempDir,
                "copilot-work",
                new OAuthCredentialRecord("oauth", "work-refresh", "work-access", 1800000000000, "https://api.enterprise.githubcopilot.com", Host: null),
                CancellationToken.None);

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(authPath));
            var entries = document.RootElement;
            entries.GetProperty("github-copilot").GetProperty("access").GetString().ShouldBe("default-access");
            entries.GetProperty("copilot-work").GetProperty("access").GetString().ShouldBe("work-access");
            entries.GetProperty("copilot-work").GetProperty("refresh").GetString().ShouldBe("work-refresh");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task AuthFileCredentialStore_WritesHostOnlyForEntriesThatHaveOne()
    {
        // A github.com sign-in keeps the legacy entry shape, while a GHE.com sign-in round-trips
        // its host so the gateway binds it to the right tenant (#4789).
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var store = new AuthFileCredentialStore();
        try
        {
            await store.SaveAsync(
                tempDir,
                "github-copilot",
                new OAuthCredentialRecord("oauth", "public-refresh", "public-access", 1800000000000, Endpoint: null, Host: null),
                CancellationToken.None);
            await store.SaveAsync(
                tempDir,
                "copilot-acme",
                new OAuthCredentialRecord("oauth", "acme-refresh", "acme-access", 1800000000000, Endpoint: null, Host: "acme.ghe.com"),
                CancellationToken.None);

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(tempDir, "auth.json")));
            document.RootElement.GetProperty("github-copilot").TryGetProperty("host", out _).ShouldBeFalse();
            document.RootElement.GetProperty("copilot-acme").GetProperty("host").GetString().ShouldBe("acme.ghe.com");
            (await store.ReadAsync(tempDir, "COPILOT-ACME", CancellationToken.None)).ShouldNotBeNull().Host.ShouldBe("acme.ghe.com");
            (await store.ReadAsync(tempDir, "github-copilot", CancellationToken.None)).ShouldNotBeNull().Host.ShouldBeNull();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task AuthFileCredentialStore_ResignInWithDifferentCasing_ReplacesTheEntry()
    {
        // Provider lookup and the gateway's auth store are case-insensitive, so a casing-only
        // difference names the same sign-in rather than adding a second entry.
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var store = new AuthFileCredentialStore();
        try
        {
            await store.SaveAsync(
                tempDir,
                "copilot-work",
                new OAuthCredentialRecord("oauth", "old-refresh", "old-access", 1800000000000, Endpoint: null, Host: null),
                CancellationToken.None);
            await store.SaveAsync(
                tempDir,
                "Copilot-Work",
                new OAuthCredentialRecord("oauth", "new-refresh", "new-access", 1800000000000, Endpoint: null, Host: null),
                CancellationToken.None);

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(tempDir, "auth.json")));
            document.RootElement.EnumerateObject().Count().ShouldBe(1);
            (await store.ReadAsync(tempDir, "copilot-work", CancellationToken.None)).ShouldNotBeNull().Access.ShouldBe("new-access");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task ExecuteTestAsync_HealthyLiveProvider_UsesGatewayRegistryAndCredentialHealthPath()
    {
        using var server = new MockHttpServer();
        server.SetResponse("/api/providers/new-instance/health", System.Net.HttpStatusCode.OK,
            """{"providerId":"new-instance","status":"healthy","latencyMs":3,"checkedAt":"2026-10-01T00:00:00Z","models":1,"hasCredentials":true,"error":null}""");

        var exit = await ProviderCommand.ExecuteTestAsync(
            server.BaseUrl, "new-instance", CancellationToken.None);

        exit.ShouldBe(0);
        var output = NormalizeOutput(_output.ToString());
        output.ShouldContain("Provider new-instance is active and validated by the running gateway");
        output.ShouldContain("Models: 1");
        output.ShouldContain("Credentials: resolved");
    }

    [Fact]
    public async Task ExecuteTestAsync_UnknownLiveProvider_ReturnsPreciseRegistryRemediation()
    {
        using var server = new MockHttpServer();
        server.SetResponse("/api/providers/new-instance/health", System.Net.HttpStatusCode.NotFound,
            "\"Provider 'new-instance' not found.\"");

        var exit = await ProviderCommand.ExecuteTestAsync(
            server.BaseUrl, "new-instance", CancellationToken.None);

        exit.ShouldBe(1);
        var output = NormalizeOutput(_output.ToString());
        output.ShouldContain("Provider new-instance is not ready in the running gateway");
        output.ShouldContain("absent from the live model registry");
    }

    [Fact]
    public async Task ExecuteTestAsync_ActivationFailure_ReturnsPreciseReconcilerFailure()
    {
        using var server = new MockHttpServer();
        server.SetResponse("/api/providers/new-instance/health", System.Net.HttpStatusCode.ServiceUnavailable,
            """{"providerId":"new-instance","status":"activation_failed","latencyMs":0,"checkedAt":"2026-10-01T00:00:00Z","models":0,"hasCredentials":false,"error":"Provider 'new-instance' requires a base URL for openai-completions."}""");

        var exit = await ProviderCommand.ExecuteTestAsync(
            server.BaseUrl, "new-instance", CancellationToken.None);

        exit.ShouldBe(1);
        var output = NormalizeOutput(_output.ToString());
        output.ShouldContain("Provider new-instance is not ready in the running gateway");
        output.ShouldContain("requires a base URL for openai-completions");
        output.ShouldNotContain("absent from the live model registry");
    }

    [Fact]
    public async Task ExecuteTestAsync_UnhealthyLiveProvider_ReturnsFailureWithGatewayRemediation()
    {
        using var server = new MockHttpServer();
        server.SetResponse("/api/providers/new-instance/health", System.Net.HttpStatusCode.ServiceUnavailable,
            """{"providerId":"new-instance","status":"unhealthy","latencyMs":2,"checkedAt":"2026-10-01T00:00:00Z","models":0,"hasCredentials":false,"error":"No models registered for this provider."}""");

        var exit = await ProviderCommand.ExecuteTestAsync(
            server.BaseUrl, "new-instance", CancellationToken.None);

        exit.ShouldBe(1);
        var output = NormalizeOutput(_output.ToString());
        output.ShouldContain("Provider new-instance is not ready in the running gateway");
        output.ShouldContain("No models registered for this provider");
    }

    [Fact]
    public async Task ExecuteAddAsync_creates_new_provider_with_all_fields()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            var cmd = ProviderCliTestServices.Command();

            var exit = await cmd.ExecuteAddAsync(
                tempDir,
                name: "integration-mock",
                api: "integration-mock",
                apiKey: "n/a",
                baseUrl: null,
                defaultModel: "integration-mock-echo",
                models: new[] { "integration-mock-echo" },
                enabled: true,
                verbose: false,
                CancellationToken.None);

            exit.ShouldBe(0);
            File.Exists(configPath).ShouldBeTrue();

            var json = await File.ReadAllTextAsync(configPath);
            using var doc = JsonDocument.Parse(json);
            var providers = doc.RootElement.GetProperty("providers");
            var prov = providers.GetProperty("integration-mock");
            prov.GetProperty("enabled").GetBoolean().ShouldBeTrue();
            prov.GetProperty("api").GetString().ShouldBe("integration-mock");
            prov.GetProperty("apiKey").GetString().ShouldBe("n/a");
            prov.GetProperty("defaultModel").GetString().ShouldBe("integration-mock-echo");
            prov.GetProperty("models").EnumerateArray().Select(e => e.GetString()).ShouldContain("integration-mock-echo");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Theory]
    [InlineData("entra-default", null)]
    [InlineData("managed-identity", null)]
    [InlineData("user-assigned-managed-identity", "00000000-0000-0000-0000-000000000001")]
    [InlineData("api-key", null)]
    public async Task AddMicrosoftFoundry_persists_explicit_provider_and_authentication(
        string authenticationType,
        string? clientId)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");

            var exit = await InvokeAddAsync(ProviderCliTestServices.Command(), tempDir, FoundryAddArgs(
                "azure-foundry-test",
                "https://example.services.ai.azure.com/openai/v1",
                authenticationType,
                clientId,
                authenticationType == "api-key" ? "example-secret" : null,
                "example-deployment"));

            exit.ShouldBe(0);
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(configPath));
            var provider = doc.RootElement.GetProperty("providers").GetProperty("azure-foundry-test");
            provider.GetProperty("type").GetString().ShouldBe("microsoft-foundry");
            provider.GetProperty("api").GetString().ShouldBe("microsoft-foundry-responses");
            provider.GetProperty("baseUrl").GetString().ShouldBe("https://example.services.ai.azure.com/openai/v1");
            provider.GetProperty("authentication").GetProperty("type").GetString().ShouldBe(authenticationType);
            if (clientId is not null)
                provider.GetProperty("authentication").GetProperty("clientId").GetString().ShouldBe(clientId);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task AddMicrosoftFoundry_switching_from_api_key_to_entra_clears_stale_secret()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            var command = ProviderCliTestServices.Command();
            await InvokeAddAsync(command, tempDir, FoundryAddArgs(
                "azure-foundry-test", "https://example.services.ai.azure.com/openai/v1",
                "api-key", null, "example-secret", "example-deployment"));

            var exit = await InvokeAddAsync(command, tempDir, FoundryAddArgs(
                "azure-foundry-test", "https://example.services.ai.azure.com/openai/v1",
                "entra-default", null, null, "example-deployment"));

            exit.ShouldBe(0);
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(configPath));
            var provider = doc.RootElement.GetProperty("providers").GetProperty("azure-foundry-test");
            provider.GetProperty("authentication").GetProperty("type").GetString().ShouldBe("entra-default");
            provider.TryGetProperty("apiKey", out var apiKey).ShouldBeTrue();
            apiKey.ValueKind.ShouldBe(JsonValueKind.Null);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Theory]
    [InlineData("entra-default", null, null)]
    [InlineData("user-assigned-managed-identity", null, null)]
    [InlineData("api-key", null, null)]
    [InlineData("unsupported", null, null)]
    public async Task AddMicrosoftFoundry_rejects_incomplete_or_unsupported_authentication_without_writing(
        string authenticationType,
        string? clientId,
        string? apiKey)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            var invalidBaseUrl = authenticationType == "entra-default"
                ? "http://example.services.ai.azure.com/openai/v1"
                : "https://example.services.ai.azure.com/openai/v1";

            var exit = await InvokeAddAsync(ProviderCliTestServices.Command(), tempDir, FoundryAddArgs(
                "azure-foundry-test",
                invalidBaseUrl,
                authenticationType,
                clientId,
                apiKey,
                "example-deployment"));

            exit.ShouldBe(1);
            File.Exists(configPath).ShouldBeFalse();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task ExecuteAddAsync_verbose_shows_the_saved_entry_with_its_api_key_redacted()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var exit = await ProviderCliTestServices.Command().ExecuteAddAsync(
                tempDir, "acme", api: "openai-completions", apiKey: "sk-live-secret-123",
                baseUrl: "https://acme.example/v1", defaultModel: null, models: Array.Empty<string>(),
                enabled: true, verbose: true, CancellationToken.None);

            exit.ShouldBe(0);
            _output.ToString().ShouldNotContain("sk-live-secret-123");
            _output.ToString().ShouldContain("\"apiKey\": \"***\"");
            _output.ToString().ShouldContain("https://acme.example/v1");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAddAsync_updates_existing_provider_preserving_unspecified_fields()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            var cmd = ProviderCliTestServices.Command();

            await cmd.ExecuteAddAsync(
                tempDir, "openai", api: "openai-completions", apiKey: "sk-original",
                baseUrl: "https://example.test", defaultModel: "gpt-x", models: Array.Empty<string>(),
                enabled: true, verbose: false, CancellationToken.None);

            // Update only the default model — other fields should remain.
            var exit = await cmd.ExecuteAddAsync(
                tempDir, "openai", api: null, apiKey: null,
                baseUrl: null, defaultModel: "gpt-y", models: Array.Empty<string>(),
                enabled: true, verbose: false, CancellationToken.None);

            exit.ShouldBe(0);
            var json = await File.ReadAllTextAsync(configPath);
            using var doc = JsonDocument.Parse(json);
            var prov = doc.RootElement.GetProperty("providers").GetProperty("openai");
            prov.GetProperty("apiKey").GetString().ShouldBe("sk-original");
            prov.GetProperty("baseUrl").GetString().ShouldBe("https://example.test");
            prov.GetProperty("defaultModel").GetString().ShouldBe("gpt-y");
            prov.GetProperty("api").GetString().ShouldBe("openai-completions");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task ExecuteAddAsync_disabled_flag_persists()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            var cmd = ProviderCliTestServices.Command();

            await cmd.ExecuteAddAsync(
                tempDir, "foo", api: null, apiKey: "k",
                baseUrl: null, defaultModel: null, models: Array.Empty<string>(),
                enabled: false, verbose: false, CancellationToken.None);

            var json = await File.ReadAllTextAsync(configPath);
            using var doc = JsonDocument.Parse(json);
            doc.RootElement.GetProperty("providers").GetProperty("foo").GetProperty("enabled").GetBoolean().ShouldBeFalse();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task ExecuteAddAsync_refuses_disabling_assigned_provider_without_mutation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            var original = """
                {
                  "providers": {
                    "copilot-work": { "type": "github-copilot", "enabled": true, "defaultModel": "original" },
                    "github-copilot": { "type": "github-copilot", "enabled": true }
                  },
                  "agents": {
                    "quill": { "provider": "COPILOT-WORK", "model": "original" },
                    "aurum": { "provider": "copilot-work", "model": "original" },
                    "nova": { "provider": "github-copilot", "model": "original" }
                  },
                  "extensionState": { "keep": "untouched" }
                }
                """;
            await File.WriteAllTextAsync(configPath, original);

            var exit = await ProviderCliTestServices.Command().ExecuteAddAsync(
                tempDir, "copilot-work", api: null, apiKey: null, baseUrl: null,
                defaultModel: "changed", models: Array.Empty<string>(), enabled: false,
                verbose: false, CancellationToken.None);

            exit.ShouldBe(1);
            var output = _output.ToString();
            output.ShouldContain("2 agent(s)");
            output.ShouldContain("aurum");
            output.ShouldContain("quill");
            output.ShouldContain("Reassign");
            (await File.ReadAllTextAsync(configPath)).ShouldBe(original);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task ExecuteAddAsync_disables_unassigned_provider_preserving_other_sections()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            await File.WriteAllTextAsync(configPath, """
                {
                  "providers": {
                    "copilot-work": { "type": "github-copilot", "enabled": true, "defaultModel": "original" },
                    "github-copilot": { "type": "github-copilot", "enabled": true }
                  },
                  "agents": { "nova": { "provider": "github-copilot", "model": "original" } },
                  "extensionState": { "keep": "untouched" }
                }
                """);

            var exit = await ProviderCliTestServices.Command().ExecuteAddAsync(
                tempDir, "copilot-work", api: null, apiKey: null, baseUrl: null,
                defaultModel: "updated", models: Array.Empty<string>(), enabled: false,
                verbose: false, CancellationToken.None);

            exit.ShouldBe(0);
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(configPath));
            doc.RootElement.GetProperty("providers").GetProperty("copilot-work")
                .GetProperty("enabled").GetBoolean().ShouldBeFalse();
            doc.RootElement.GetProperty("providers").GetProperty("copilot-work")
                .GetProperty("defaultModel").GetString().ShouldBe("updated");
            doc.RootElement.GetProperty("agents").GetProperty("nova")
                .GetProperty("provider").GetString().ShouldBe("github-copilot");
            doc.RootElement.GetProperty("extensionState").GetProperty("keep")
                .GetString().ShouldBe("untouched");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task ExecuteRemoveAsync_removes_provider_when_present()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            var cmd = ProviderCliTestServices.Command();
            await cmd.ExecuteAddAsync(tempDir, "to-remove", null, "k", null, null, Array.Empty<string>(), true, false, CancellationToken.None);

            var exit = await cmd.ExecuteRemoveAsync(tempDir, "to-remove", verbose: false, CancellationToken.None);

            exit.ShouldBe(0);
            var json = await File.ReadAllTextAsync(configPath);
            using var doc = JsonDocument.Parse(json);
            doc.RootElement.GetProperty("providers").TryGetProperty("to-remove", out _).ShouldBeFalse();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task ExecuteRemoveAsync_refuses_provider_assigned_to_agents_without_mutation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            await File.WriteAllTextAsync(configPath, """
                {
                  "providers": {
                    "copilot-work": {
                      "type": "github-copilot",
                      "enabled": true
                    }
                  },
                  "agents": {
                    "aurum": {
                      "provider": "COPILOT-WORK",
                      "model": "gpt-5.6"
                    },
                    "quill": {
                      "provider": "copilot-work",
                      "model": "claude-sonnet-4.6"
                    },
                    "nova": {
                      "provider": "github-copilot",
                      "model": "gpt-5.6"
                    }
                  }
                }
                """);

            var exit = await ProviderCliTestServices.Command().ExecuteRemoveAsync(
                tempDir, "copilot-work", verbose: false, CancellationToken.None);

            exit.ShouldBe(1);
            var json = await File.ReadAllTextAsync(configPath);
            using var doc = JsonDocument.Parse(json);
            doc.RootElement.GetProperty("providers").TryGetProperty("copilot-work", out _).ShouldBeTrue();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task ExecuteRemoveAsync_returns_zero_when_provider_missing()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            var cmd = ProviderCliTestServices.Command();
            var exit = await cmd.ExecuteRemoveAsync(tempDir, "never-existed", verbose: false, CancellationToken.None);
            exit.ShouldBe(0);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task ExecuteAddAsync_ollama_provider_with_baseUrl_and_api()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            var cmd = ProviderCliTestServices.Command();

            var exit = await cmd.ExecuteAddAsync(
                tempDir,
                name: "ollama",
                api: "openai-completions",
                apiKey: "ollama",
                baseUrl: "http://localhost:11434/v1",
                defaultModel: "llama3.2",
                models: Array.Empty<string>(),
                enabled: true,
                verbose: false,
                CancellationToken.None);

            exit.ShouldBe(0);
            var json = await File.ReadAllTextAsync(configPath);
            using var doc = JsonDocument.Parse(json);
            var prov = doc.RootElement.GetProperty("providers").GetProperty("ollama");
            prov.GetProperty("enabled").GetBoolean().ShouldBeTrue();
            prov.GetProperty("apiKey").GetString().ShouldBe("ollama");
            prov.GetProperty("baseUrl").GetString().ShouldBe("http://localhost:11434/v1");
            prov.GetProperty("api").GetString().ShouldBe("openai-completions");
            prov.GetProperty("defaultModel").GetString().ShouldBe("llama3.2");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort */ }
        }
    }

    private static string NormalizeOutput(string value)
        => AnsiEscapeSequence().Replace(value, string.Empty);

    [GeneratedRegex("\\x1B\\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex AnsiEscapeSequence();

    private static string[] FoundryAddArgs(
        string name, string baseUrl, string authentication, string? clientId, string? apiKey, string model)
    {
        var args = new List<string>
        {
            "--name", name, "--type", "microsoft-foundry", "--base-url", baseUrl,
            "--authentication", authentication, "--default-model", model, "--model", model,
        };
        if (clientId is not null)
            args.AddRange(["--client-id", clientId]);
        if (apiKey is not null)
            args.AddRange(["--api-key", apiKey]);
        return [.. args];
    }

    // Runs `botnexus provider add ... --target <home>` through the composed command tree, the way
    // an operator invokes it, so provider-contributed add forms are exercised end to end.
    private static Task<int> InvokeAddAsync(ProviderCommand command, string home, string[] addArgs)
    {
        var verbose = new Option<bool>("--verbose");
        var target = new Option<string?>("--target");
        var root = new RootCommand();
        root.AddGlobalOption(verbose);
        root.AddGlobalOption(target);
        root.AddCommand(command.Build(verbose, target));
        return root.InvokeAsync(["provider", "add", .. addArgs, "--target", home]);
    }
}
