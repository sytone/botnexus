using System.CommandLine;
using BotNexus.Agent.Providers.Core.Cli;

namespace BotNexus.Agent.Providers.Ollama.Cli;

/// <summary>
/// Contributes <c>botnexus provider ollama</c> (<c>status</c>, <c>models</c> and <c>test</c>),
/// operator diagnostics for a local Ollama server.
/// </summary>
public sealed class OllamaProviderCliContributor : IProviderCliContributor
{
    private const string DefaultPrompt = "Respond with the single word: ok.";

    private readonly OllamaDiagnostics _diagnostics;

    /// <summary>Creates the contributor over the host's console.</summary>
    /// <param name="display">The host console port.</param>
    public OllamaProviderCliContributor(IProviderCliDisplay display)
    {
        ArgumentNullException.ThrowIfNull(display);
        _diagnostics = new OllamaDiagnostics(display);
    }

    /// <inheritdoc />
    public int Order => 40;

    /// <inheritdoc />
    public Command BuildCommand(ProviderCliContext context)
    {
        var ollama = new Command("ollama", "Ollama local model diagnostics and helpers.");
        ollama.AddCommand(BuildStatus());
        ollama.AddCommand(BuildModels());
        ollama.AddCommand(BuildTest());
        return ollama;
    }

    private Command BuildStatus()
    {
        var urlOption = CreateUrlOption();
        var cmd = new Command("status", "Check Ollama server connectivity and version.");
        cmd.AddOption(urlOption);
        cmd.SetHandler(async context =>
        {
            var url = context.ParseResult.GetValueForOption(urlOption) ?? OllamaApi.DefaultBaseUrl;
            context.ExitCode = await _diagnostics.ExecuteStatusAsync(url, CancellationToken.None);
        });
        return cmd;
    }

    private Command BuildModels()
    {
        var urlOption = CreateUrlOption();
        var cmd = new Command("models", "List models available on the local Ollama instance.");
        cmd.AddOption(urlOption);
        cmd.SetHandler(async context =>
        {
            var url = context.ParseResult.GetValueForOption(urlOption) ?? OllamaApi.DefaultBaseUrl;
            context.ExitCode = await _diagnostics.ExecuteModelsAsync(url, CancellationToken.None);
        });
        return cmd;
    }

    private Command BuildTest()
    {
        var urlOption = CreateUrlOption();
        var modelOption = new Option<string?>("--model", () => null, "Model to test (default: first available model).");
        var promptOption = new Option<string>("--prompt", () => DefaultPrompt, "Prompt to send.");
        var cmd = new Command("test", "Round-trip a single request through Ollama to confirm end-to-end connectivity.");
        cmd.AddOption(urlOption);
        cmd.AddOption(modelOption);
        cmd.AddOption(promptOption);
        cmd.SetHandler(async context =>
        {
            var url = context.ParseResult.GetValueForOption(urlOption) ?? OllamaApi.DefaultBaseUrl;
            var model = context.ParseResult.GetValueForOption(modelOption);
            var prompt = context.ParseResult.GetValueForOption(promptOption) ?? DefaultPrompt;
            context.ExitCode = await _diagnostics.ExecuteTestAsync(url, model, prompt, CancellationToken.None);
        });
        return cmd;
    }

    private static Option<string?> CreateUrlOption()
        => new("--url", () => null, $"Ollama server URL (default: {OllamaApi.DefaultBaseUrl}).");
}
