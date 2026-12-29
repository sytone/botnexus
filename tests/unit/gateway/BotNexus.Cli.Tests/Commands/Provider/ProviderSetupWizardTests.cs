using BotNexus.Agent.Providers.Core.Cli;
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

    private static async Task<int> RunAsync(IProviderSetup setup, string home)
    {
        using var services = new ServiceCollection()
            .AddSingleton<IProviderCliDisplay>(new ScriptedProviderCliDisplay())
            .AddProviderCli()
            .BuildServiceProvider();
        var wizard = services.GetRequiredService<ProviderSetupWizard>();
        return await wizard.RunAsync(new ProviderSetupLaunch(setup, "acme", "openai", home, Verbose: false), CancellationToken.None);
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
}
