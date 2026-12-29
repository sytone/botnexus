using System.CommandLine;
using System.CommandLine.Binding;
using System.Text;

namespace BotNexus.Agent.Providers.Core.Cli.Testing;

/// <summary>
/// Renders a command tree - every command and option name, description, default and visibility -
/// as text, so characterisation tests pin what operators type or read in <c>--help</c>.
/// </summary>
public static class CommandSurfaceRenderer
{
    /// <summary>Renders <paramref name="command"/>, skipping subcommands <paramref name="skip"/> selects.</summary>
    public static string Render(Command command, Func<Command, bool>? skip = null)
    {
        var builder = new StringBuilder();
        Render(command, string.Empty, skip ?? (static _ => false), builder);
        return builder.ToString().ReplaceLineEndings("\n");
    }

    private static void Render(Command command, string indent, Func<Command, bool> skip, StringBuilder builder)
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

        foreach (var subcommand in command.Subcommands.Where(subcommand => !skip(subcommand)))
            Render(subcommand, indent + "  ", skip, builder);
    }

    private static string FormatDefault(object? value) => value switch
    {
        null => "null",
        string[] values => "[" + string.Join(",", values) + "]",
        _ => value.ToString() ?? "null"
    };
}
