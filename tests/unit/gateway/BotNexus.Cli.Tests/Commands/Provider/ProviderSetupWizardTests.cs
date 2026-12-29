using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Cli.Commands.Provider;
using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Cli.Tests.Commands.Provider;

/// <summary>
/// The shared <c>botnexus provider setup</c> flow: Spectre prompts ignore cancellation, so the
/// wizard itself must refuse to prompt once the operator has cancelled.
/// </summary>
public sealed class ProviderSetupWizardTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("ollama")]
    public async Task RunAsync_AlreadyCancelled_ThrowsWithoutPrompting(string? preselectedProvider)
    {
        var display = new ScriptedProviderCliDisplay();
        using var services = new ServiceCollection()
            .AddSingleton<IProviderCliDisplay>(display)
            .AddProviderCli()
            .BuildServiceProvider();
        var wizard = services.GetRequiredService<ProviderSetupWizard>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var home = Path.Combine(Path.GetTempPath(), "botnexus-cli-test-" + Guid.NewGuid().ToString("N"));

        await Should.ThrowAsync<OperationCanceledException>(
            () => wizard.RunAsync(home, verbose: false, preselectedProvider, cancelled.Token));

        display.Output.ShouldBeEmpty();
        Directory.Exists(home).ShouldBeFalse();
    }
}
