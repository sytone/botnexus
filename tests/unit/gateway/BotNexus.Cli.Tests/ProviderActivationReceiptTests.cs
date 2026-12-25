using System.Text.RegularExpressions;
using BotNexus.Cli.Commands;
using Spectre.Console;
using Shouldly;

namespace BotNexus.Cli.Tests;

/// <summary>
/// Formatting-only provider activation receipt cases. They need no configuration home, so they run in
/// process; the persistence receipts live in <c>BotNexus.Cli.Integration.Tests.ConfigMutationReceiptTests</c>.
/// </summary>
[Collection("AnsiConsole")]
public sealed partial class ProviderActivationReceiptTests : IDisposable
{
    private readonly IAnsiConsole _originalConsole;
    private readonly StringWriter _output = new();

    public ProviderActivationReceiptTests()
    {
        _originalConsole = AnsiConsole.Console;
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(_output),
            Ansi = AnsiSupport.No,
            Interactive = InteractionSupport.No
        });
        AnsiConsole.Console.Profile.Width = 300;
    }

    public void Dispose() => AnsiConsole.Console = _originalConsole;

    [Fact]
    public void ProviderActivationReceipt_StatesPersistenceActivationAndRestartBoundaries()
    {
        ProviderCommand.PrintProviderActivationReceipt();

        var output = Normalize(_output.ToString());
        output.ShouldBe(
            $"  Persistence: succeeded.{Environment.NewLine}" +
            $"  Runtime activation: not validated by this offline command.{Environment.NewLine}" +
            $"  Restart required: no when the running gateway receives the configuration reload; verify the provider appears in its live model catalogue before assigning an agent.{Environment.NewLine}");
    }

    [Theory]
    [InlineData("github-copilot")]
    [InlineData("GITHUB-COPILOT")]
    public void ProviderActivationReceipt_CopilotType_RequiresRestart(string providerType)
    {
        ProviderCommand.PrintProviderActivationReceipt(providerType);

        var output = Normalize(_output.ToString());
        output.ShouldBe(
            $"  Persistence: succeeded.{Environment.NewLine}" +
            $"  Runtime activation: not validated by this offline command.{Environment.NewLine}" +
            $"  Restart required: yes for GitHub Copilot catalogue and discovery setup; restart the gateway, then verify the provider appears in its live model catalogue before assigning an agent.{Environment.NewLine}");
        output.ShouldNotContain("Restart required: no");
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("microsoft-foundry")]
    [InlineData("ollama")]
    public void ProviderActivationReceipt_ConfigDefinedType_DoesNotRequireRestart(string providerType)
    {
        ProviderCommand.PrintProviderActivationReceipt(providerType);

        var output = Normalize(_output.ToString());
        output.ShouldContain("Runtime activation: not validated by this offline command.");
        output.ShouldContain("Restart required: no when the running gateway receives the configuration reload");
        output.ShouldNotContain("Restart required: yes");
    }

    private static string Normalize(string value)
        => AnsiEscapeSequence().Replace(value, string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\n", Environment.NewLine, StringComparison.Ordinal);

    [GeneratedRegex("\\x1B\\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex AnsiEscapeSequence();
}
