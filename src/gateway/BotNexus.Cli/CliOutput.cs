using System.CommandLine;
using System.CommandLine.Invocation;
using System.Text.Json;
using Spectre.Console;

namespace BotNexus.Cli;

internal static class CliOutput
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    internal static bool IsJson(InvocationContext context, Option<string>? option)
        => option is not null && context.ParseResult.GetValueForOption(option) == "json";

    internal static void WriteJson<T>(T value)
        => Console.Out.WriteLine(JsonSerializer.Serialize(value, JsonOptions));

    internal static IAnsiConsole Diagnostics(bool asJson)
        => asJson
            ? AnsiConsole.Create(new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(Console.Error),
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors,
                Interactive = InteractionSupport.No
            })
            : AnsiConsole.Console;
}
