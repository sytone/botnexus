using System.CommandLine;
using System.CommandLine.Binding;
using System.Text;

namespace BotNexus.Cli.Tests.Commands;

/// <summary>
/// #5288: characterises the user-visible <c>botnexus provider</c> command surface - every command
/// and option name, description, default and visibility - so composing the tree from provider-owned
/// contributions cannot silently change what operators type or read in <c>--help</c>.
/// </summary>
public sealed class ProviderCommandSurfaceTests
{
    [Fact]
    public void Provider_command_tree_is_unchanged()
    {
        var root = CliApp.CreateRootCommandForTesting();
        var provider = root.Subcommands.Single(command => command.Name == "provider");

        Render(provider).ShouldBe(ExpectedProviderTree);
    }

    private static string Render(Command command)
    {
        var builder = new StringBuilder();
        Render(command, string.Empty, builder);
        return builder.ToString().ReplaceLineEndings("\n");
    }

    private static void Render(Command command, string indent, StringBuilder builder)
    {
        builder.Append(indent).Append(command.Name).Append(command.IsHidden ? " (hidden)" : string.Empty)
            .Append(": ").Append(command.Description).Append('\n');
        foreach (var option in command.Options)
        {
            builder.Append(indent).Append("  ").Append(string.Join("|", option.Aliases.Order(StringComparer.Ordinal)))
                .Append(option.IsRequired ? " (required)" : string.Empty)
                .Append(option.IsHidden ? " (hidden)" : string.Empty)
                .Append(option.AllowMultipleArgumentsPerToken ? " (multiple)" : string.Empty)
                .Append(option is IValueDescriptor { HasDefaultValue: true } described
                    ? $" [default: {FormatDefault(described.GetDefaultValue())}]"
                    : string.Empty)
                .Append(": ").Append(option.Description).Append('\n');
        }

        foreach (var subcommand in command.Subcommands)
            Render(subcommand, indent + "  ", builder);
    }

    private static string FormatDefault(object? value) => value switch
    {
        null => "null",
        string[] values => "[" + string.Join(",", values) + "]",
        _ => value.ToString() ?? "null"
    };

    private const string ExpectedProviderTree = """
        provider: Configure and authenticate LLM providers.
          --provider (hidden) [default: null]: Pre-select the provider to configure (github-copilot | openai | anthropic | ollama). Skips the interactive provider-selection prompt.
          setup: Interactively add and authenticate a new provider.
            --provider [default: null]: Pre-select the provider to configure (github-copilot | openai | anthropic | ollama). Skips the interactive provider-selection prompt and runs the rest of the setup flow (API-key prompt or OAuth device-code flow). Useful for scripting and integration tests.
          list: List configured providers.
          add: Add or update a provider non-interactively. Useful for scripts and CI.
            --name (required): Provider name (e.g. 'openai', 'integration-mock').
            --type [default: null]: Built-in provider type. Use 'microsoft-foundry' for Microsoft Foundry Responses instances.
            --api [default: null]: API contract handled by this provider (e.g. 'openai-completions', 'openai-responses', 'anthropic-messages', 'integration-mock'). Defaults to 'openai-completions'.
            --api-key [default: null]: API key value, or 'auth:<name>' to reference an auth.json OAuth entry.
            --authentication [default: null]: Authentication mode for Microsoft Foundry: entra-default, managed-identity, user-assigned-managed-identity, or api-key.
            --client-id [default: null]: Client ID for user-assigned managed identity authentication.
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
          ollama: Ollama local model diagnostics and helpers.
            status: Check Ollama server connectivity and version.
              --url [default: null]: Ollama server URL (default: http://localhost:11434).
            models: List models available on the local Ollama instance.
              --url [default: null]: Ollama server URL (default: http://localhost:11434).
            test: Round-trip a single request through Ollama to confirm end-to-end connectivity.
              --url [default: null]: Ollama server URL (default: http://localhost:11434).
              --model [default: null]: Model to test (default: first available model).
              --prompt [default: Respond with the single word: ok.]: Prompt to send.

        """;
}
