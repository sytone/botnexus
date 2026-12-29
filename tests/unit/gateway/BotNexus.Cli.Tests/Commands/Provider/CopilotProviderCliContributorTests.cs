using System.CommandLine;
using System.Text.Json;
using BotNexus.Agent.Providers.Copilot.Cli;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Cli.Commands.Provider;
using Shouldly;

namespace BotNexus.Cli.Tests.Commands.Provider;

/// <summary>
/// Wiring tests for the <c>botnexus provider copilot</c> subcommand tree.
/// These tests don't exercise the network — they confirm the subcommand and
/// option topology stays stable so renaming a verb or dropping an option is
/// caught here rather than by users in the field.
/// </summary>
public class CopilotProviderCliContributorTests
{
    [Fact]
    public void Build_registers_copilot_command_under_provider()
    {
        var verbose = new Option<bool>("--verbose");
        var providerCmd = ProviderCliTestServices.Command().Build(verbose, new Option<string?>("--target"));

        var copilot = providerCmd.Subcommands.SingleOrDefault(c => c.Name == "copilot");
        copilot.ShouldNotBeNull();
        copilot!.Description.ShouldNotBeNullOrWhiteSpace();
    }

    /// <summary>#5288: characterises the Copilot subtree operators see in <c>--help</c>.</summary>
    [Fact]
    public void Copilot_command_surface_is_unchanged()
    {
        var copilot = CommandSurfaceRenderer.ProviderCommand().Subcommands.Single(c => c.Name == "copilot");

        CommandSurfaceRenderer.Render(copilot).ShouldBe("""
            copilot: GitHub Copilot diagnostics and auth helpers.
              login: Authenticate a GitHub Copilot provider instance via device code flow.
                --instance [default: github-copilot]: Configured GitHub Copilot provider-instance name.
                --host: GitHub host to sign in to: github.com (default) or SUBDOMAIN.ghe.com for GitHub Enterprise Cloud with data residency. Omit on relogin to reuse the instance's saved host.
              whoami: Show the authenticated Copilot user, plan, endpoint, and token expiry.
                --instance [default: github-copilot]: Configured GitHub Copilot provider-instance name.
              models: List the GitHub Copilot models the authenticated user is entitled to invoke.
                --instance [default: github-copilot]: Configured GitHub Copilot provider-instance name.
              quota: Show the current Copilot quota snapshots (chat, completions, premium interactions).
                --instance [default: github-copilot]: Configured GitHub Copilot provider-instance name.
              test: Round-trip a single request through the carved-out Copilot provider to confirm end-to-end connectivity.
                --instance [default: github-copilot]: Configured GitHub Copilot provider-instance name.
                --model: Copilot model id to round-trip. Defaults to the first invokable model returned by discovery.
                --prompt [default: Respond with the single word: ok.]: Prompt to send.

            """.ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("login")]
    [InlineData("whoami")]
    [InlineData("models")]
    [InlineData("quota")]
    [InlineData("test")]
    public void Build_registers_subcommand(string name)
    {
        var verbose = new Option<bool>("--verbose");
        var providerCmd = ProviderCliTestServices.Command().Build(verbose, new Option<string?>("--target"));
        var copilot = providerCmd.Subcommands.Single(c => c.Name == "copilot");

        copilot.Subcommands.ShouldContain(c => c.Name == name);
    }

    [Fact]
    public void Test_subcommand_exposes_model_and_prompt_options()
    {
        var verbose = new Option<bool>("--verbose");
        var providerCmd = ProviderCliTestServices.Command().Build(verbose, new Option<string?>("--target"));
        var copilot = providerCmd.Subcommands.Single(c => c.Name == "copilot");
        var test = copilot.Subcommands.Single(c => c.Name == "test");

        test.Options.ShouldContain(o => o.Name == "model");
        test.Options.ShouldContain(o => o.Name == "prompt");
    }

    [Fact]
    public void Copilot_command_exposes_target_global_option()
    {
        var verbose = new Option<bool>("--verbose");
        var targetOption = new Option<string?>("--target");
        var providerCmd = ProviderCliTestServices.Command().Build(verbose, targetOption);

        // --target is now a root-level global option that all subcommands
        // (including copilot/login/whoami/models/quota/test) inherit.
        // Verify the provider command tree can parse --target without error.
        var root = new RootCommand();
        root.AddGlobalOption(targetOption);
        root.AddCommand(providerCmd);
        var result = root.Parse("provider copilot whoami --target /tmp/test");
        result.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null, "[dim]unknown[/]")]
    [InlineData(false, "no")]
    [InlineData(true, "[green]yes[/]")]
    public void FormatPremium_preserves_provider_presence(bool? value, string expected)
    {
        CopilotDiagnostics.FormatPremium(value).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null, "[dim]unknown[/]")]
    [InlineData(0d, "0×")]
    [InlineData(1.5d, "1.5×")]
    public void FormatMultiplier_preserves_provider_presence(double? value, string expected)
    {
        CopilotDiagnostics.FormatMultiplier(value).ShouldBe(expected);
    }

    [Fact]
    public void FormatInvocation_ReportsUnsupportedAdvertisedContracts()
    {
        var model = new CopilotModelInfo
        {
            Id = "future-model",
            SupportedEndpoints = ["/v1/future-contract"]
        };

        new CopilotDiagnostics(new SpectreProviderCliDisplay(), new AuthFileCredentialStore(), new CliProviderConfigurationReader(), CopilotCliTransport.Default)
            .FormatInvocation(model)
            .ShouldBe("[red]unsupported: /v1/future-contract[/]");
    }

    [Fact]
    public void ResolveEffectiveModel_UsesDiscoveredModelAbsentFromBuiltIns()
    {
        var response = new CopilotModelsResponse
        {
            Data =
            [
                new CopilotModelInfo
                {
                    Id = "future-model-from-discovery",
                    Name = "Future Model",
                    Vendor = "OpenAI",
                    SupportedEndpoints = ["/responses"],
                    Capabilities = new CopilotModelCapabilities
                    {
                        Family = "gpt",
                        Supports = new CopilotModelSupports { Vision = true },
                        Limits = new Dictionary<string, JsonElement>
                        {
                            ["max_prompt_tokens"] = JsonDocument.Parse("922000").RootElement.Clone(),
                            ["max_output_tokens"] = JsonDocument.Parse("128000").RootElement.Clone()
                        }
                    }
                }
            ]
        };

        var model = CopilotDiagnostics.ResolveEffectiveModel(
            response,
            "https://api.enterprise.githubcopilot.com",
            "future-model-from-discovery");

        model.ShouldNotBeNull();
        model.Id.ShouldBe("future-model-from-discovery");
        model.Api.ShouldBe("github-copilot-responses");
        model.BaseUrl.ShouldBe("https://api.enterprise.githubcopilot.com");
        model.ContextWindow.ShouldBe(922000);
        model.MaxTokens.ShouldBe(128000);
        model.Input.ShouldBe(["text", "image"]);
    }

    [Fact]
    public void ResolveEffectiveModel_RejectsUnsupportedAdvertisedContract()
    {
        var response = new CopilotModelsResponse
        {
            Data =
            [
                new CopilotModelInfo
                {
                    Id = "gpt-6-future",
                    Vendor = "OpenAI",
                    SupportedEndpoints = ["/v1/future-contract"],
                    Capabilities = new CopilotModelCapabilities { Family = "gpt" }
                }
            ]
        };

        CopilotDiagnostics.ResolveEffectiveModel(
            response,
            "https://api.enterprise.githubcopilot.com",
            "gpt-6-future").ShouldBeNull();
    }

    [Fact]
    public async Task Login_subcommand_defaults_to_canonical_github_copilot_instance()
    {
        var launcher = new CapturingSetupLauncher();
        var root = CopilotRoot(launcher);

        var exit = await root.InvokeAsync(new[] { "copilot", "login" });

        exit.ShouldBe(0);
        launcher.Launches.Count.ShouldBe(1);
        launcher.Launches[0].Home.ShouldNotBeNullOrWhiteSpace();
        launcher.Launches[0].Instance.ShouldBe("github-copilot");
        launcher.Launches[0].ProviderType.ShouldBe("github-copilot");
        launcher.Launches[0].Verbose.ShouldBeFalse();
    }

    [Fact]
    public async Task Login_subcommand_passes_selected_named_instance_to_setup()
    {
        var launcher = new CapturingSetupLauncher();
        var root = CopilotRoot(launcher);

        var exit = await root.InvokeAsync(new[] { "copilot", "login", "--instance", "copilot-work" });

        exit.ShouldBe(0);
        launcher.Launches.ShouldHaveSingleItem().Instance.ShouldBe("copilot-work");
    }

    [Theory]
    [InlineData("login")]
    [InlineData("whoami")]
    [InlineData("models")]
    [InlineData("quota")]
    [InlineData("test")]
    public void Copilot_subcommands_accept_named_instance(string subcommand)
    {
        var root = CopilotRoot(new CapturingSetupLauncher());

        var result = root.Parse($"copilot {subcommand} --instance copilot-work");

        result.Errors.ShouldBeEmpty();
    }

    private static RootCommand CopilotRoot(IProviderSetupLauncher launcher)
    {
        var verbose = new Option<bool>("--verbose");
        var target = new Option<string?>("--target");
        var contributor = new CopilotProviderCliContributor(
            new AuthFileCredentialStore(),
            new CliProviderConfigurationReader(),
            new SpectreProviderCliDisplay(),
            new CliProviderHome());
        var root = new RootCommand();
        root.AddGlobalOption(verbose);
        root.AddGlobalOption(target);
        root.AddCommand(contributor.BuildCommand(new ProviderCliContext(verbose, target, launcher)));
        return root;
    }

    private sealed class CapturingSetupLauncher : IProviderSetupLauncher
    {
        public List<ProviderSetupLaunch> Launches { get; } = [];

        public Task<int> RunAsync(ProviderSetupLaunch launch, CancellationToken cancellationToken)
        {
            Launches.Add(launch);
            return Task.FromResult(0);
        }
    }
}
