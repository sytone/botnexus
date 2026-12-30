using System.Text.RegularExpressions;
using BotNexus.Agent.Providers.Core.Cli;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace BotNexus.Agent.Providers.Core.Cli.Testing;

/// <summary>
/// A provider console whose keyboard replays typed lines, each followed by Enter, so setup prompts run
/// as they do for an operator without a terminal attached or a swap of the static console.
/// </summary>
public sealed partial class ScriptedProviderCliDisplay : IProviderCliDisplay
{
    private readonly ScriptedConsole _console;

    /// <summary>Creates a console whose keyboard types <paramref name="typedLine"/> and then Enter.</summary>
    public ScriptedProviderCliDisplay(string typedLine = "")
        : this([typedLine])
    {
    }

    /// <summary>
    /// Creates a console whose keyboard answers one prompt per entry of <paramref name="typedLines"/>,
    /// typing it and then Enter.
    /// </summary>
    public ScriptedProviderCliDisplay(IEnumerable<string> typedLines)
    {
        _console = new ScriptedConsole(typedLines);
    }

    /// <inheritdoc />
    public IAnsiConsole Console => _console;

    /// <summary>Everything written so far, uncoloured.</summary>
    public string Output => _console.Output;

    /// <inheritdoc />
    public string Safe(string value) => Markup.Escape(ControlCharacter().Replace(TerminalSequence().Replace(value, string.Empty), string.Empty));

    // Honours the Safe contract: CSI and OSC sequences first, then any control character left over.
    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)?")]
    private static partial Regex TerminalSequence();

    [GeneratedRegex(@"\p{Cc}")]
    private static partial Regex ControlCharacter();

    /// <inheritdoc />
    public string ProjectUrl(string url) => url;

    /// <inheritdoc />
    public string ProjectMessage(string message) => message;

    private sealed class ScriptedConsole : IAnsiConsole
    {
        private readonly StringWriter _writer = new();
        private readonly IAnsiConsole _inner;

        public ScriptedConsole(IEnumerable<string> typedLines)
        {
            _inner = AnsiConsole.Create(new AnsiConsoleSettings
            {
                // List prompts redraw in place, so they need ANSI cursor control even without colour.
                Ansi = AnsiSupport.Yes,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.Yes,
                Out = new AnsiConsoleOutput(_writer),
                // CI enrichers (GitHub Actions, ...) would otherwise mark the console non-interactive.
                Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
            });
            // Keep long hint lines on one line so tests can match them whole.
            _inner.Profile.Width = 300;
            Input = new ScriptedInput(typedLines);
        }

        public string Output => _writer.ToString();

        public Profile Profile => _inner.Profile;

        public IAnsiConsoleCursor Cursor => _inner.Cursor;

        public IAnsiConsoleInput Input { get; }

        public IExclusivityMode ExclusivityMode => _inner.ExclusivityMode;

        public RenderPipeline Pipeline => _inner.Pipeline;

        public void Clear(bool home) => _inner.Clear(home);

        public void Write(IRenderable renderable) => _inner.Write(renderable);
    }

    private sealed class ScriptedInput(IEnumerable<string> typedLines) : IAnsiConsoleInput
    {
        private readonly Queue<ConsoleKeyInfo> _keys = new(
            typedLines.SelectMany(line => line
                .Select(c => new ConsoleKeyInfo(c, ConsoleKey.NoName, false, false, false))
                .Append(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false))));

        public bool IsKeyAvailable() => _keys.Count > 0;

        // Spectre polls again on a null key, so an unexpected extra prompt would hang the test
        // instead of failing it.
        public ConsoleKeyInfo? ReadKey(bool intercept)
            => _keys.Count > 0
                ? _keys.Dequeue()
                : throw new InvalidOperationException(
                    "Scripted console input is exhausted: the code under test prompted more often than the test scripted.");

        public Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken)
            => Task.FromResult(ReadKey(intercept));
    }
}
