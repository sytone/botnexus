using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Cli.Testing;
using BotNexus.Cli.Commands;
using BotNexus.Cli.Commands.Provider;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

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
            var document = await CliTestConfiguration.Mutation.ReadFromHomeAsync(home, CancellationToken.None);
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

    [Fact]
    public async Task RunAsync_CommitThatFails_RestoresThePreviousEntry()
    {
        // The entry is written before the session commits, so a commit that fails (auth.json
        // unwritable, for example) must not leave the entry pointing at a credential that was never
        // saved.
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var working = new RecordingSetup(new ProviderSetupResult("sk-old")
            {
                BaseUrl = "https://old.example/v1",
                OfferCatalogueModels = false,
            });
            (await RunAsync(working, home)).ShouldBe(0);

            var failing = new FailingCommitSetup(new ProviderSetupResult("auth:acme")
            {
                BaseUrl = "https://new.example/v1",
                DefaultModel = "acme-new",
                OfferCatalogueModels = false,
            });
            await Should.ThrowAsync<IOException>(() => RunAsync(failing, home));

            failing.CommitAttempted.ShouldBeTrue();
            (await SavedSettingAsync(home, "acme", "apiKey")).ShouldBe("sk-old");
            (await SavedSettingAsync(home, "acme", "baseUrl")).ShouldBe("https://old.example/v1");
            (await SavedSettingAsync(home, "acme", "defaultModel")).ShouldBeNull();
        }
        finally
        {
            Cleanup(home);
        }
    }

    [Fact]
    public async Task RunAsync_WhileAnotherSetupIsSavingToTheHome_WritesAndCommitsNothing()
    {
        // Two setups for one home must not interleave write, commit and rollback: one's rollback
        // could otherwise remove the other's successful entry.
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var display = new ScriptedProviderCliDisplay();
        try
        {
            var setup = new RecordingSetup(new ProviderSetupResult("auth:acme") { OfferCatalogueModels = false });
            int exit;
            using (var other = await new ProviderSetupLock().TryAcquireAsync(home, CancellationToken.None))
            {
                other.ShouldNotBeNull();
                exit = await RunAsync(setup, home, display: display, saveLock: new ProviderSetupLock(TimeSpan.Zero));
            }

            exit.ShouldBe(1);
            setup.Committed.ShouldBeFalse();
            display.Output.ShouldContain("another provider setup is saving");
            (await SavedSettingAsync(home, "acme", "apiKey")).ShouldBeNull();

            (await RunAsync(setup, home, saveLock: new ProviderSetupLock(TimeSpan.Zero))).ShouldBe(0);
            setup.Committed.ShouldBeTrue();
        }
        finally
        {
            Cleanup(home);
        }
    }

    [Fact]
    public async Task RunAsync_FirstSetupWhoseCommitFails_LeavesNoEntry()
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var failing = new FailingCommitSetup(new ProviderSetupResult("auth:acme") { OfferCatalogueModels = false });

            await Should.ThrowAsync<IOException>(() => RunAsync(failing, home));

            failing.CommitAttempted.ShouldBeTrue();
            var snapshot = await new CliProviderConfigurationReader(CliTestConfiguration.Mutation).ReadAsync(home, CancellationToken.None);
            snapshot.FindProviderKey("acme").ShouldBeNull();
        }
        finally
        {
            Cleanup(home);
        }
    }

    [Fact]
    public async Task RunAsync_CommitThatFailsAfterTheEntryWasEditedAgain_KeepsTheNewerEdit()
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var failing = new FailingCommitSetup(
                new ProviderSetupResult("auth:acme") { OfferCatalogueModels = false },
                beforeFailing: () => CliTestConfiguration.Mutation.ApplyToHomeAsync(
                    home,
                    document => document.TryPatchEntry("providers", "acme", new ConfigValueMap().Set("apiKey", "sk-concurrent"), out var error) ? null : error,
                    "concurrent-edit",
                    CancellationToken.None,
                    namedSections: ["providers"]));

            await Should.ThrowAsync<IOException>(() => RunAsync(failing, home));

            (await SavedSettingAsync(home, "acme", "apiKey")).ShouldBe("sk-concurrent");
        }
        finally
        {
            Cleanup(home);
        }
    }

    [Fact]
    public async Task RunAsync_CommitThatFailsWhenTheRollbackFailsToo_SurfacesTheCommitFailureAndWarns()
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var display = new ScriptedProviderCliDisplay();
        try
        {
            // The backups directory the writer snapshots into before every mutation is replaced by a
            // file after the entry is written, so the undo cannot write. The home and its held setup
            // lock (under locks/) stay in place.
            var failing = new FailingCommitSetup(
                new ProviderSetupResult("auth:acme") { OfferCatalogueModels = false },
                beforeFailing: () =>
                {
                    var backups = Path.Combine(home, "backups");
                    if (Directory.Exists(backups))
                        Directory.Delete(backups, recursive: true);
                    File.WriteAllText(backups, "not a directory");
                    return Task.CompletedTask;
                });

            var failure = await Should.ThrowAsync<IOException>(() => RunAsync(failing, home, display: display));

            failure.Message.ShouldBe("auth.json is not writable");
            display.Output.ShouldContain("entry could not be restored");
            display.Output.ShouldNotContain("configured successfully");
        }
        finally
        {
            Cleanup(home);
        }
    }

    [Fact]
    public async Task RunAsync_CommitThatFailsWhenTheRollbackAndItsWarningFail_SurfacesTheCommitFailure()
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var display = new BreakableDisplay(new ScriptedProviderCliDisplay());
        try
        {
            var failing = new FailingCommitSetup(
                new ProviderSetupResult("auth:acme") { OfferCatalogueModels = false },
                beforeFailing: () =>
                {
                    var backups = Path.Combine(home, "backups");
                    if (Directory.Exists(backups))
                        Directory.Delete(backups, recursive: true);
                    File.WriteAllText(backups, "not a directory");
                    display.Broken = true;
                    return Task.CompletedTask;
                });

            var failure = await Should.ThrowAsync<IOException>(() => RunAsync(failing, home, display: display));

            failure.Message.ShouldBe("auth.json is not writable");
        }
        finally
        {
            Cleanup(home);
        }
    }

    [Fact]
    public async Task RunAsync_PrintsTheCommitReceiptOnlyAfterTheCommitSucceeds()
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var committed = new ScriptedProviderCliDisplay();
        var failed = new ScriptedProviderCliDisplay();
        var result = new ProviderSetupResult("auth:acme") { OfferCatalogueModels = false, CommitReceipt = "Sign-in [saved]" };
        try
        {
            (await RunAsync(new RecordingSetup(result), home, display: committed)).ShouldBe(0);
            await Should.ThrowAsync<IOException>(() => RunAsync(new FailingCommitSetup(result), home, display: failed));

            committed.Output.ShouldContain("Sign-in [saved]");
            failed.Output.ShouldNotContain("Sign-in [saved]");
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
        var setup = new StagedSignInSetup(new AuthFileCredentialStore(), new CliProviderConfigurationReader(CliTestConfiguration.Mutation), "acme.ghe.com");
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
            var tenant = new StagedSignInSetup(new AuthFileCredentialStore(), new CliProviderConfigurationReader(CliTestConfiguration.Mutation), "acme.ghe.com");
            (await RunAsync(tenant, home, instance: "copilot-acme", providerType: "github-copilot")).ShouldBe(0);
            (await SavedSettingAsync(home, "copilot-acme", "host")).ShouldBe("acme.ghe.com");

            var github = new StagedSignInSetup(new AuthFileCredentialStore(), new CliProviderConfigurationReader(CliTestConfiguration.Mutation), host: null);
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
    public async Task RunAsync_EntryRetypedByAnotherWriterDuringSignIn_WritesAndCommitsNothing()
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var setup = new RecordingSetup(
            new ProviderSetupResult("auth:acme") { OfferCatalogueModels = false },
            duringSignIn: () => CliTestConfiguration.Mutation.ApplyToHomeAsync(
                home,
                document => document.TryPatchEntry(
                    "providers", "acme", new ConfigValueMap().Set("type", "anthropic").Set("apiKey", "sk-anthropic"), out var error) ? null : error,
                "concurrent-edit",
                CancellationToken.None,
                namedSections: ["providers"]));
        try
        {
            (await RunAsync(setup, home)).ShouldBe(1);

            setup.Committed.ShouldBeFalse();
            (await SavedSettingAsync(home, "acme", "type")).ShouldBe("anthropic");
            (await SavedSettingAsync(home, "acme", "apiKey")).ShouldBe("sk-anthropic");
        }
        finally
        {
            Cleanup(home);
        }
    }

    [Theory]
    [InlineData("baseUrl", "https://other.example/v1")]
    [InlineData("Type", "anthropic")]
    public async Task RunAsync_ExistingEntryEditedByAnotherWriterDuringSignIn_WritesAndCommitsNothing(string setting, string value)
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));
        var setup = new RecordingSetup(
            new ProviderSetupResult("auth:acme") { OfferCatalogueModels = false },
            duringSignIn: () => PatchAsync(home, new ConfigValueMap().Set(setting, value)));
        try
        {
            (await PatchAsync(home, new ConfigValueMap().Set("type", "openai").Set("apiKey", "sk-before"))).ShouldBe(0);

            (await RunAsync(setup, home)).ShouldBe(1);

            setup.Committed.ShouldBeFalse();
            (await SavedSettingAsync(home, "acme", "apiKey")).ShouldBe("sk-before");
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
        IProviderCliDisplay? display = null,
        bool verbose = false,
        ProviderSetupLock? saveLock = null)
    {
        using var services = new ServiceCollection()
            .AddSingleton(saveLock ?? new ProviderSetupLock())
            .AddSingleton<IProviderCliDisplay>(display ?? new ScriptedProviderCliDisplay())
            .AddSingleton<IModelCatalogContributor, AcmeCatalogue>()
            .AddProviderCli()
            .BuildServiceProvider();
        var wizard = services.GetRequiredService<ProviderSetupWizard>();
        return await wizard.RunAsync(new ProviderSetupLaunch(setup, instance, providerType, home, verbose), CancellationToken.None);
    }

    private static async Task<int> PatchAsync(string home, ConfigValueMap patch)
        => await CliTestConfiguration.Mutation.ApplyToHomeAsync(
            home,
            document => document.TryPatchEntry("providers", "acme", patch, out var error) ? null : error,
            "concurrent-edit",
            CancellationToken.None,
            namedSections: ["providers"]);

    private static async Task<string?> SavedSettingAsync(string home, string instance, string setting)
    {
        var snapshot = await new CliProviderConfigurationReader(CliTestConfiguration.Mutation).ReadAsync(home, CancellationToken.None);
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

    // Output that stops working once broken, as a redirected stream does when its reader exits.
    private sealed class BreakableDisplay(ScriptedProviderCliDisplay inner) : IProviderCliDisplay
    {
        public bool Broken { get; set; }

        public IAnsiConsole Console => Broken ? throw new InvalidOperationException("output closed") : inner.Console;

        public string Safe(string value) => Broken ? throw new InvalidOperationException("output closed") : inner.Safe(value);

        public string ProjectUrl(string url) => inner.ProjectUrl(url);

        public string ProjectMessage(string message) => inner.ProjectMessage(message);
    }

    private sealed class RecordingSetup(ProviderSetupResult result, Func<Task>? duringSignIn = null)
        : IProviderSetup, IProviderSetupSession
    {
        public bool Committed { get; private set; }

        public Task<IProviderSetupSession?> BeginAsync(ProviderSetupRequest request, CancellationToken cancellationToken)
            => Task.FromResult<IProviderSetupSession?>(this);

        public async Task<ProviderSetupResult?> ConfigureAsync(CancellationToken cancellationToken)
        {
            if (duringSignIn is not null)
                await duringSignIn();
            return result;
        }

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            Committed = true;
            return Task.CompletedTask;
        }
    }

    private sealed class FailingCommitSetup(ProviderSetupResult result, Func<Task>? beforeFailing = null)
        : IProviderSetup, IProviderSetupSession
    {
        public bool CommitAttempted { get; private set; }

        public Task<IProviderSetupSession?> BeginAsync(ProviderSetupRequest request, CancellationToken cancellationToken)
            => Task.FromResult<IProviderSetupSession?>(this);

        public Task<ProviderSetupResult?> ConfigureAsync(CancellationToken cancellationToken)
            => Task.FromResult<ProviderSetupResult?>(result);

        public async Task CommitAsync(CancellationToken cancellationToken)
        {
            CommitAttempted = true;
            if (beforeFailing is not null)
                await beforeFailing();
            throw new IOException("auth.json is not writable");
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
