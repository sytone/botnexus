using System.CommandLine;
using System.Text.Json;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Agent.Providers.Core.Cli.Testing;
using Shouldly;

namespace BotNexus.Agent.Providers.Copilot.Cli.Tests;

/// <summary>
/// Wiring tests for the <c>botnexus provider copilot</c> subcommand tree.
/// These tests don't exercise the network — they confirm the subcommand and
/// option topology stays stable so renaming a verb or dropping an option is
/// caught here rather than by users in the field.
/// </summary>
public class CopilotProviderCliContributorTests
{
    private const string Home = "copilot-cli-home";

    /// <summary>#5288: characterises the Copilot subtree operators see in <c>--help</c>.</summary>
    [Fact]
    public void Copilot_command_surface_is_unchanged()
    {
        var copilot = ProviderCliRoot.CommandOf(Contributor());

        copilot.Name.ShouldBe("copilot");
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

    [Fact]
    public void Copilot_command_has_a_description()
        => ProviderCliRoot.CommandOf(Contributor()).Description.ShouldNotBeNullOrWhiteSpace();

    [Theory]
    [InlineData("login")]
    [InlineData("whoami")]
    [InlineData("models")]
    [InlineData("quota")]
    [InlineData("test")]
    public void Build_registers_subcommand(string name)
        => ProviderCliRoot.CommandOf(Contributor()).Subcommands.ShouldContain(c => c.Name == name);

    [Fact]
    public void Test_subcommand_exposes_model_and_prompt_options()
    {
        var test = ProviderCliRoot.CommandOf(Contributor()).Subcommands.Single(c => c.Name == "test");

        test.Options.ShouldContain(o => o.Name == "model");
        test.Options.ShouldContain(o => o.Name == "prompt");
    }

    [Fact]
    public void Copilot_command_accepts_the_target_global_option()
    {
        // --target is a root-level global option every subcommand inherits.
        var result = ProviderCliRoot.For(Contributor(), new CapturingSetupLauncher())
            .Parse("copilot whoami --target /tmp/test");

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

        new CopilotDiagnostics(
                new ScriptedProviderCliDisplay(),
                new InMemoryOAuthCredentialStore(),
                new InMemoryProviderConfiguration(),
                CopilotCliTransport.Default)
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
        var root = ProviderCliRoot.For(Contributor(), launcher);

        var exit = await root.InvokeAsync(new[] { "copilot", "login" });

        exit.ShouldBe(0);
        var launch = launcher.Launches.ShouldHaveSingleItem();
        launch.Home.ShouldBe(Home);
        launch.Instance.ShouldBe("github-copilot");
        launch.ProviderType.ShouldBe("github-copilot");
        launch.Verbose.ShouldBeFalse();
    }

    [Fact]
    public async Task Login_subcommand_passes_selected_named_instance_to_setup()
    {
        var launcher = new CapturingSetupLauncher();
        var root = ProviderCliRoot.For(Contributor(), launcher);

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
        var root = ProviderCliRoot.For(Contributor(), new CapturingSetupLauncher());

        var result = root.Parse($"copilot {subcommand} --instance copilot-work");

        result.Errors.ShouldBeEmpty();
    }

    private static CopilotProviderCliContributor Contributor() => new(
        new InMemoryOAuthCredentialStore(),
        new InMemoryProviderConfiguration(),
        new ScriptedProviderCliDisplay(),
        new FixedProviderCliHome(Home));
}
