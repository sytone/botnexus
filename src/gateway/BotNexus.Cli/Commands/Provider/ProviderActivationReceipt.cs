using BotNexus.Agent.Providers.Core.Cli;
using Spectre.Console;

namespace BotNexus.Cli.Commands.Provider;

/// <summary>
/// Prints what an offline provider write did and did not prove: the configuration persisted, but
/// runtime activation is unverified. Provider packages whose runtime wiring happens only at gateway
/// start contribute an <see cref="IProviderActivationNotice"/>, which turns the reload guidance
/// into a restart instruction for that provider type.
/// </summary>
internal sealed class ProviderActivationReceipt
{
    private readonly IReadOnlyList<IProviderActivationNotice> _notices;
    private readonly IProviderCliDisplay _display;

    public ProviderActivationReceipt(IEnumerable<IProviderActivationNotice> notices, IProviderCliDisplay display)
    {
        _notices = notices.ToArray();
        _display = display;
    }

    /// <summary>Prints the receipt for a provider whose configured type is <paramref name="providerType"/>.</summary>
    public void Print(string? providerType)
    {
        var console = _display.Console;
        console.MarkupLine("  Persistence: [green]succeeded[/].");
        console.MarkupLine("  Runtime activation: [yellow]not validated[/] by this offline command.");
        var notice = _notices.FirstOrDefault(n => string.Equals(n.ProviderType, providerType, StringComparison.OrdinalIgnoreCase));
        if (notice is not null)
        {
            console.MarkupLine(
                $"  Restart required: [yellow]yes[/] for {_display.Safe(notice.RestartReason)}; " +
                "restart the gateway, then verify the provider appears in its live model catalogue before assigning an agent.");
        }
        else
        {
            console.MarkupLine(
                "  Restart required: [green]no[/] when the running gateway receives the configuration reload; " +
                "verify the provider appears in its live model catalogue before assigning an agent.");
        }
    }
}
