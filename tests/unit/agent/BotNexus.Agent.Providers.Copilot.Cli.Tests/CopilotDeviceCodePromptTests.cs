using System.Text.RegularExpressions;
using BotNexus.Agent.Providers.Core.Cli.Testing;
using Shouldly;

namespace BotNexus.Agent.Providers.Copilot.Cli.Tests;

/// <summary>
/// The device-flow prompt shows values the GitHub server returned, so they are rendered as text and
/// never parsed as console markup.
/// </summary>
public sealed partial class CopilotDeviceCodePromptTests
{
    [Fact]
    public void Show_renders_the_standard_prompt_unchanged()
    {
        var display = new ScriptedProviderCliDisplay();

        CopilotProviderSetup.ShowDeviceCode(display, "https://github.com/login/device", "ABCD-1234");

        var text = PlainText(display.Output);
        text.ShouldContain("GitHub Authorization Required");
        text.ShouldContain("  1. Open: https://github.com/login/device");
        text.ShouldContain("  2. Enter code: ABCD-1234");
        Links(display.Output).ShouldBe(["https://github.com/login/device"]);
    }

    [Theory]
    [InlineData("https://github.com/login/device?next=[red]x[/]", "AB[/]CD")]
    [InlineData("https://github.com/login/device]evil[/", "[bold]1234")]
    [InlineData("javascript:alert(1)[link=x]", "[")]
    public void Show_displays_server_values_literally(string verificationUri, string userCode)
    {
        var display = new ScriptedProviderCliDisplay();

        Should.NotThrow(() => CopilotProviderSetup.ShowDeviceCode(display, verificationUri, userCode));

        var text = PlainText(display.Output);
        text.ShouldContain("  1. Open: " + verificationUri);
        text.ShouldContain("  2. Enter code: " + userCode);
    }

    [Fact]
    public void Show_links_only_an_absolute_https_url()
    {
        var display = new ScriptedProviderCliDisplay();

        CopilotProviderSetup.ShowDeviceCode(display, "javascript:alert(1)", "ABCD-1234");

        PlainText(display.Output).ShouldContain("  1. Open: javascript:alert(1)");
        Links(display.Output).ShouldBeEmpty();
    }

    [Fact]
    public void Show_removes_terminal_control_sequences_from_server_values()
    {
        // Values that pass the github.com checks can still carry escape sequences that would clear
        // the screen or retitle the terminal if written raw.
        var display = new ScriptedProviderCliDisplay();

        CopilotProviderSetup.ShowDeviceCode(
            display,
            "https://github.com/login/device\u001b[2J\u001b]0;pwned\u0007",
            "ABCD\u001b[2J-1234");

        display.Output.ShouldNotContain("\u001b[2J");
        display.Output.ShouldNotContain("\u001b]0;");
        display.Output.ShouldNotContain("\u0007");
        var text = PlainText(display.Output);
        text.ShouldContain("  1. Open: https://github.com/login/device");
        text.ShouldContain("  2. Enter code: ABCD-1234");
    }

    // The scripted console emits ANSI styles and OSC 8 hyperlinks; the operator sees only the text.
    private static string PlainText(string output) => AnsiSequence().Replace(output, string.Empty);

    private static string[] Links(string output)
        => [.. HyperlinkTarget().Matches(output).Select(m => m.Groups[1].Value).Where(target => target.Length > 0)];

    [GeneratedRegex(@"\x1b\][^\x1b]*\x1b\\|\x1b\[[0-9;]*m")]
    private static partial Regex AnsiSequence();

    [GeneratedRegex(@"\x1b\]8;[^;]*;([^\x1b]*)\x1b\\")]
    private static partial Regex HyperlinkTarget();
}
