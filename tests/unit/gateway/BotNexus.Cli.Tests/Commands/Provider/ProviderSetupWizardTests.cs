using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Cli.Testing;
using BotNexus.Cli.Commands;
using BotNexus.Cli.Commands.Provider;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Cli.Tests.Commands.Provider;

/// <summary>
/// The shared <c>botnexus provider setup</c> flow: Spectre prompts ignore cancellation, so the
/// wizard itself must refuse to prompt once the operator has cancelled.
/// </summary>
public sealed class ProviderSetupWizardTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("ollama")]
    public async Task RunAsync_AlreadyCancelled_ThrowsWithoutPrompting(string? preselectedProvider)
    {
        var display = new ScriptedProviderCliDisplay();
        using var services = new ServiceCollection()
            .AddSingleton<IProviderCliDisplay>(display)
            .AddProviderCli()
            .BuildServiceProvider();
        var wizard = services.GetRequiredService<ProviderSetupWizard>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));

        await Should.ThrowAsync<OperationCanceledException>(
            () => wizard.RunAsync(home, verbose: false, preselectedProvider, cancelled.Token));

        display.Output.ShouldBeEmpty();
        Directory.Exists(home).ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_WritesTheResultThenCommitsTheSession()
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var setup = new RecordingSetup(new ProviderSetupResult("sk-acme")
        {
            BaseUrl = "https://acme.example/v1",
            Api = "openai-completions",
            DefaultModel = "acme-model",
            OfferCatalogueModels = false,
        });
        try
        {
            var exit = await RunAsync(setup, home);

            exit.ShouldBe(0);
            var document = await CliConfigMutation.ReadFromHomeAsync(home, CancellationToken.None);
            document.TryGetString("providers.acme.apiKey", out var apiKey).ShouldBeTrue();
            apiKey.ShouldBe("sk-acme");
            document.TryGetString("providers.acme.defaultModel", out var model).ShouldBeTrue();
            model.ShouldBe("acme-model");
            setup.Committed.ShouldBeTrue();
        }
        finally
        {
            Cleanup(home);
        }
    }

    [Fact]
    public async Task RunAsync_RejectedWrite_DoesNotCommitTheSession()
    {
        // A provider session may stage state (a sign-in, for example) that is valid only alongside
        // the entry; a write the configuration authority rejects must leave that state uncommitted.
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var setup = new RecordingSetup(new ProviderSetupResult("sk-acme")
        {
            OfferCatalogueModels = false,
            AdditionalSettings = new ProviderSettings().Set("host", "acme.ghe.com"),
        });
        try
        {
            var exit = await RunAsync(setup, home);

            exit.ShouldNotBe(0);
            setup.Committed.ShouldBeFalse();
        }
        finally
        {
            Cleanup(home);
        }
    }

    [Theory]
    [InlineData(true, "acme-pro")]
    [InlineData(false, "acme-fallback")]
    public async Task RunAsync_OffersTheCatalogueOnlyWhenTheSetupAsksForIt(bool offerCatalogueModels, string expectedDefaultModel)
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var display = new ScriptedProviderCliDisplay();
        var setup = new RecordingSetup(new ProviderSetupResult("sk-acme")
        {
            DefaultModel = "acme-fallback",
            OfferCatalogueModels = offerCatalogueModels,
        });
        try
        {
            // The scripted Enter picks the first catalogue choice when the model step runs.
            (await RunAsync(setup, home, providerType: "acme", display: display)).ShouldBe(0);

            display.Output.Contains("Select a default model:").ShouldBe(offerCatalogueModels);
            (await SavedSettingAsync(home, "acme", "defaultModel")).ShouldBe(expectedDefaultModel);
        }
        finally
        {
            Cleanup(home);
        }
    }

    [Fact]
    public async Task RunAsync_MarkupInTheInstanceName_IsDisplayedLiterally()
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var display = new ScriptedProviderCliDisplay();
        var setup = new RecordingSetup(new ProviderSetupResult("sk-acme") { OfferCatalogueModels = false });
        try
        {
            (await RunAsync(setup, home, instance: "work[team]", display: display)).ShouldBe(0);

            display.Output.ShouldContain("Configuring work[team]...");
            display.Output.ShouldContain("Provider work[team] configured successfully.");
            (await SavedSettingAsync(home, "work[team]", "apiKey")).ShouldBe("sk-acme");
        }
        finally
        {
            Cleanup(home);
        }
    }

    [Fact]
    public async Task RunAsync_StagedSignIn_IsCommittedThroughTheHostStoresAfterItsBindingIsSaved()
    {
        // A provider that stages a sign-in bound to a tenant must find that binding saved by the
        // time it commits, and its credential must land in the host's real credential store.
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var setup = new StagedSignInSetup(new AuthFileCredentialStore(), new CliProviderConfigurationReader(), "acme.ghe.com");
        try
        {
            (await RunAsync(setup, home, instance: "copilot-acme", providerType: "github-copilot")).ShouldBe(0);

            setup.HostAtCommit.ShouldBe("acme.ghe.com");
            (await SavedSettingAsync(home, "copilot-acme", "host")).ShouldBe("acme.ghe.com");
            var credential = (await new AuthFileCredentialStore().ReadAsync(home, "copilot-acme", CancellationToken.None)).ShouldNotBeNull();
            credential.Host.ShouldBe("acme.ghe.com");
            credential.Access.ShouldBe("staged-access");
        }
        finally
        {
            Cleanup(home);
        }
    }

    [Fact]
    public async Task RunAsync_NullSetting_ClearsTheSavedValue()
    {
        // A provider clears a saved setting by returning it as null: a GHE.com instance signing in
        // to github.com again must stop reading back its old tenant host.
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tenant = new StagedSignInSetup(new AuthFileCredentialStore(), new CliProviderConfigurationReader(), "acme.ghe.com");
            (await RunAsync(tenant, home, instance: "copilot-acme", providerType: "github-copilot")).ShouldBe(0);
            (await SavedSettingAsync(home, "copilot-acme", "host")).ShouldBe("acme.ghe.com");

            var github = new StagedSignInSetup(new AuthFileCredentialStore(), new CliProviderConfigurationReader(), host: null);
            (await RunAsync(github, home, instance: "copilot-acme", providerType: "github-copilot")).ShouldBe(0);

            github.HostAtCommit.ShouldBeNull();
            (await SavedSettingAsync(home, "copilot-acme", "host")).ShouldBeNull();
            (await new AuthFileCredentialStore().ReadAsync(home, "copilot-acme", CancellationToken.None))
                .ShouldNotBeNull().Host.ShouldBeNull();
        }
        finally
        {
            Cleanup(home);
        }
    }

    [Fact]
    public async Task RunAsync_Verbose_ShowsTheSavedEntryWithItsApiKeyRedacted()
    {
        // `provider setup --verbose` prints the saved entry; the key typed at the secret prompt
        // must not be echoed back to the terminal.
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var display = new ScriptedProviderCliDisplay();
        var setup = new RecordingSetup(new ProviderSetupResult("sk-live-secret-123")
        {
            BaseUrl = "https://acme.example/v1",
            OfferCatalogueModels = false,
        });
        try
        {
            (await RunAsync(setup, home, display: display, verbose: true)).ShouldBe(0);

            display.Output.ShouldNotContain("sk-live-secret-123");
            display.Output.ShouldContain("\"apiKey\": \"***\"");
            display.Output.ShouldContain("https://acme.example/v1");
        }
        finally
        {
            Cleanup(home);
        }
    }

    private static async Task<int> RunAsync(
        IProviderSetup setup,
        string home,
        string instance = "acme",
        string providerType = "openai",
        ScriptedProviderCliDisplay? display = null,
        bool verbose = false)
    {
        using var services = new ServiceCollection()
            .AddSingleton<IProviderCliDisplay>(display ?? new ScriptedProviderCliDisplay())
            .AddSingleton<IModelCatalogContributor, AcmeCatalogue>()
            .AddProviderCli()
            .BuildServiceProvider();
        var wizard = services.GetRequiredService<ProviderSetupWizard>();
        return await wizard.RunAsync(new ProviderSetupLaunch(setup, instance, providerType, home, verbose), CancellationToken.None);
    }

    private static async Task<string?> SavedSettingAsync(string home, string instance, string setting)
    {
        var snapshot = await new CliProviderConfigurationReader().ReadAsync(home, CancellationToken.None);
        return snapshot.FindProviderKey(instance) is { } key ? snapshot.GetSetting(key, setting) : null;
    }

    private static void Cleanup(string home)
    {
        var store = Path.Combine(home, ConfigStoreBootstrap.StoreFileName);
        if (File.Exists(store))
            ConfigStoreBootstrap.ReleaseConnections(store);
        if (Directory.Exists(home))
            Directory.Delete(home, recursive: true);
    }

    private sealed class RecordingSetup(ProviderSetupResult result) : IProviderSetup, IProviderSetupSession
    {
        public bool Committed { get; private set; }

        public Task<IProviderSetupSession?> BeginAsync(ProviderSetupRequest request, CancellationToken cancellationToken)
            => Task.FromResult<IProviderSetupSession?>(this);

        public Task<ProviderSetupResult?> ConfigureAsync(CancellationToken cancellationToken)
            => Task.FromResult<ProviderSetupResult?>(result);

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            Committed = true;
            return Task.CompletedTask;
        }
    }

    private sealed class StagedSignInSetup(IOAuthCredentialStore store, IProviderConfigurationReader configuration, string? host)
        : IProviderSetup, IProviderSetupSession
    {
        private ProviderSetupRequest? _request;

        public string? HostAtCommit { get; private set; }

        public Task<IProviderSetupSession?> BeginAsync(ProviderSetupRequest request, CancellationToken cancellationToken)
        {
            _request = request;
            return Task.FromResult<IProviderSetupSession?>(this);
        }

        public Task<ProviderSetupResult?> ConfigureAsync(CancellationToken cancellationToken)
            => Task.FromResult<ProviderSetupResult?>(new ProviderSetupResult("auth:copilot-acme")
            {
                OfferCatalogueModels = false,
                AdditionalSettings = new ProviderSettings().Set("host", host),
            });

        public async Task CommitAsync(CancellationToken cancellationToken)
        {
            var request = _request.ShouldNotBeNull();
            var snapshot = await configuration.ReadAsync(request.Home, cancellationToken);
            HostAtCommit = snapshot.FindProviderKey(request.Instance) is { } key ? snapshot.GetSetting(key, "host") : null;
            await store.SaveAsync(
                request.Home,
                request.Instance,
                new OAuthCredentialRecord("oauth", "staged-refresh", "staged-access", 1800000000000, Endpoint: null, Host: HostAtCommit),
                cancellationToken);
        }
    }

    // A fictitious provider's catalogue, so the model step is exercised without depending on a
    // shipped provider's built-in models.
    private sealed class AcmeCatalogue : IModelCatalogContributor
    {
        public int Precedence => int.MinValue;

        public void RegisterCatalog(ModelCatalogContext context)
        {
            foreach (var id in new[] { "acme-pro", "acme-lite" })
                context.Registry.Register("acme", new LlmModel(
                    id, id, "openai-completions", "acme", "https://acme.example/v1", Reasoning: false, ["text"],
                    new ModelCost(0, 0, 0, 0), ContextWindow: 8192, MaxTokens: 1024));
        }

        public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context) => [];
    }
}
