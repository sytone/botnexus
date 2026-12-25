using Spectre.Console;

namespace BotNexus.Cli.Tests.Commands;

/// <summary>
/// Shared fixture for doctor-config tests. Linked into BotNexus.Cli.Integration.Tests so the
/// SQLite-store doctor tests reuse the same non-interactive console and legacy-extensions corpus.
/// </summary>
public abstract class DoctorConfigCommandTestBase : IDisposable
{
    private readonly IAnsiConsole _originalConsole;

    /// <summary>
    /// Initializes the non-interactive console. DoctorConfig prompts via the ambient AnsiConsole.
    /// Under <c>dotnet test</c> a terminal may be reported as interactive while stdin has no data,
    /// so AnsiConsole.Confirm would block the test host forever (regression #2196). The production
    /// guard (Console.IsInputRedirected) covers the piped/automation path.
    /// </summary>
    protected DoctorConfigCommandTestBase()
    {
        _originalConsole = AnsiConsole.Console;
        ConsoleOutput = new StringWriter();
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(ConsoleOutput),
            Interactive = InteractionSupport.No
        });
    }

    /// <summary>Everything the command wrote through the ambient console.</summary>
    protected StringWriter ConsoleOutput { get; }

    /// <summary>
    /// Legacy <c>gateway.extensions</c> document whose migration must preserve canonical and
    /// unknown values.
    /// </summary>
    protected const string LegacyExtensionsJson = """
        {
          "gateway": {
            "extensions": {
              "path": "legacy/extensions",
              "enabled": false,
              "defaults": {
                "canonical": { "enabled": false, "legacy": "loses" },
                "legacy-only": { "token": null }
              }
            }
          },
          "agents": {
            "defaults": {
              "extensions": {
                "canonical": { "enabled": true, "canonicalUnknown": 9 }
              }
            }
          }
        }
        """;

    /// <summary>Restores the original console.</summary>
    public void Dispose()
    {
        AnsiConsole.Console = _originalConsole;
        ConsoleOutput.Dispose();
        GC.SuppressFinalize(this);
    }
}
