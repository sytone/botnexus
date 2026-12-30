using System.Text.RegularExpressions;
using BotNexus.Agent.Providers.Core.Cli.Testing;
using BotNexus.Cli.Commands;
using BotNexus.Cli.Tests.Commands.Provider;
using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Cli.Tests.Commands;

/// <summary>
/// #5288: characterises the host-owned <c>botnexus provider</c> command surface - every command
/// and option name, description, default and visibility - so composing the tree from
/// provider-owned contributions cannot silently change what operators type or read in
/// <c>--help</c>. The host is composed from a fixed fictitious provider, so adding a real provider
/// does not change this expectation; each shipped provider characterises its own contributions.
/// </summary>
public sealed partial class ProviderCommandSurfaceTests
{
    private static readonly string[] ShippedSetupProviders = ["github-copilot", "openai", "anthropic", "ollama"];

    [Fact]
    public void Provider_command_host_tree_is_unchanged()
    {
        using var services = ProviderCliTestServices.CreateWithAcmeOnly();
        var provider = services.GetRequiredService<ProviderCommand>().Build(
            new System.CommandLine.Option<bool>("--verbose"), new System.CommandLine.Option<string?>("--target"));

        CommandSurfaceRenderer.Render(provider).ShouldBe(ExpectedHostTree.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Provider_options_list_exactly_the_shipped_setup_providers_in_order()
    {
        var rendered = CommandSurfaceRenderer.Render(ProviderCliTestServices.ComposedByCliApp());

        var lists = SetupProviderList().Matches(rendered).Select(match => match.Groups["keys"].Value).ToList();

        lists.Count.ShouldBe(2);
        foreach (var list in lists)
            list.Split(" | ").ShouldBe(ShippedSetupProviders);
    }

    [Theory]
    [InlineData("  --provider (hidden) [default: null]: Pre-select the provider to configure (github-copilot | openai | anthropic | ollama). Skips the interactive provider-selection prompt.")]
    [InlineData("    --provider [default: null]: Pre-select the provider to configure (github-copilot | openai | anthropic | ollama). Skips the interactive provider-selection prompt and runs the rest of the setup flow (API-key prompt or OAuth device-code flow). Useful for scripting and integration tests.")]
    [InlineData("    --type [default: null]: Built-in provider type. Use 'microsoft-foundry' for Microsoft Foundry Responses instances.")]
    public void Composed_tree_with_every_shipped_provider_keeps_the_pre_decomposition_help(string expectedLine)
    {
        var rendered = CommandSurfaceRenderer.Render(ProviderCliTestServices.ComposedByCliApp());

        rendered.Split('\n').ShouldContain(expectedLine);
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("ollama")]
    public void Composed_tree_mounts_every_shipped_provider_command(string name)
        => ProviderCliTestServices.ComposedByCliApp().Subcommands.ShouldContain(command => command.Name == name);

    [Fact]
    public void Composed_add_command_places_provider_form_options_after_the_api_key()
    {
        var add = ProviderCliTestServices.ComposedByCliApp().Subcommands.Single(c => c.Name == "add");

        CommandSurfaceRenderer.Render(add).ShouldContain(
            "  --api-key [default: null]: API key value, or 'auth:<name>' to reference an auth.json OAuth entry.\n" +
            "  --authentication [default: null]: Authentication mode for Microsoft Foundry: entra-default, managed-identity, user-assigned-managed-identity, or api-key.\n" +
            "  --client-id [default: null]: Client ID for user-assigned managed identity authentication.\n" +
            "  --base-url [default: null]: Base URL for OpenAI-compatible endpoints, or catalog path for 'integration-mock'.\n");
    }

    [GeneratedRegex(@"Pre-select the provider to configure \((?<keys>[^)]*)\)")]
    private static partial Regex SetupProviderList();

    private const string ExpectedHostTree = """
        provider: Configure and authenticate LLM providers.
          --provider (hidden) [default: null]: Pre-select the provider to configure (acme). Skips the interactive provider-selection prompt.
          setup: Interactively add and authenticate a new provider.
            --provider [default: null]: Pre-select the provider to configure (acme). Skips the interactive provider-selection prompt and runs the rest of the setup flow (API-key prompt or OAuth device-code flow). Useful for scripting and integration tests.
          list: List configured providers.
          add: Add or update a provider non-interactively. Useful for scripts and CI.
            --name (required): Provider name (e.g. 'openai', 'integration-mock').
            --type [default: null]: Built-in provider type. Use 'acme' for Acme instances.
            --api [default: null]: API contract handled by this provider (e.g. 'openai-completions', 'openai-responses', 'anthropic-messages', 'integration-mock'). Defaults to 'openai-completions'.
            --api-key [default: null]: API key value, or 'auth:<name>' to reference an auth.json OAuth entry.
            --acme-region [default: null]: Acme region.
            --base-url [default: null]: Base URL for OpenAI-compatible endpoints, or catalog path for 'integration-mock'.
            --default-model [default: null]: Default model id for this provider.
            --model (multiple) [default: []]: Allowed model id (repeatable). Omit to allow all models registered for this provider.
            --disabled [default: False]: Mark the provider as disabled. Disabled providers are hidden from the API.
          remove: Remove a provider non-interactively.
            --name (required): Provider name to remove.
          test: Validate a provider through the running gateway's live registry and credential path.
            --name (required): Provider instance name to validate.
            --url [default: http://localhost:5005]: Gateway base URL.
            --token: Gateway API credential. Required when --url is not the local gateway.
          acme: Acme diagnostics.
            ping: Ping Acme.

        """;
}
