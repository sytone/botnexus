namespace BotNexus.Cli.Tests.Commands.Provider;

/// <summary>
/// #5288: characterises what the Microsoft Foundry CLI package adds to <c>botnexus provider add</c>.
/// </summary>
public sealed class MicrosoftFoundryProviderCliTests
{
    [Fact]
    public void Add_command_carries_the_foundry_type_help_and_authentication_options()
    {
        var add = CommandSurfaceRenderer.ProviderCommand().Subcommands.Single(c => c.Name == "add");

        var rendered = CommandSurfaceRenderer.Render(add);

        rendered.ShouldContain("--type [default: null]: Built-in provider type. Use 'microsoft-foundry' for Microsoft Foundry Responses instances.\n");
        rendered.ShouldContain(
            "  --api-key [default: null]: API key value, or 'auth:<name>' to reference an auth.json OAuth entry.\n" +
            "  --authentication [default: null]: Authentication mode for Microsoft Foundry: entra-default, managed-identity, user-assigned-managed-identity, or api-key.\n" +
            "  --client-id [default: null]: Client ID for user-assigned managed identity authentication.\n" +
            "  --base-url [default: null]: Base URL for OpenAI-compatible endpoints, or catalog path for 'integration-mock'.\n");
    }
}
