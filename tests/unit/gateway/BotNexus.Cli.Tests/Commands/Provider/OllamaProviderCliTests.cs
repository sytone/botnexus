using System.Net;
using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Agent.Providers.Ollama.Cli;
using BotNexus.Cli.Commands.Provider;

namespace BotNexus.Cli.Tests.Commands.Provider;

/// <summary>
/// The Ollama provider's CLI surface: <c>provider ollama status|models|test</c> diagnostics and the
/// setup-wizard flow, exercised through the Ollama CLI package the way the CLI composes it.
/// </summary>
public sealed class OllamaProviderCliTests
{
    private const string UnreachableBaseUrl = "http://localhost:19999";

    [Fact]
    public void DefaultBaseUrl_IsLocalhost11434()
    {
        OllamaApi.DefaultBaseUrl.ShouldBe("http://localhost:11434");
    }

    [Fact]
    public async Task ExecuteStatusAsync_UnreachableServer_ReturnsNonZero()
    {
        var result = await Diagnostics().ExecuteStatusAsync(UnreachableBaseUrl, CancellationToken.None);

        result.ShouldNotBe(0);
    }

    [Fact]
    public async Task ExecuteModelsAsync_UnreachableServer_ReturnsNonZero()
    {
        var result = await Diagnostics().ExecuteModelsAsync(UnreachableBaseUrl, CancellationToken.None);

        result.ShouldNotBe(0);
    }

    [Fact]
    public async Task ExecuteTestAsync_UnreachableServer_ReturnsNonZero()
    {
        var result = await Diagnostics().ExecuteTestAsync(
            UnreachableBaseUrl, "nonexistent-model", "hello", CancellationToken.None);

        result.ShouldNotBe(0);
    }

    [Theory]
    [InlineData("status")]
    [InlineData("models")]
    [InlineData("test")]
    public void Build_registers_ollama_subcommand_under_provider(string name)
    {
        var provider = ProviderCliTestServices.Command().Build(
            new System.CommandLine.Option<bool>("--verbose"), new System.CommandLine.Option<string?>("--target"));

        provider.Subcommands.Single(c => c.Name == "ollama").Subcommands.ShouldContain(c => c.Name == name);
    }

    [Fact]
    public async Task Setup_PointsTheInstanceAtTheOpenAiCompatibleEndpoint_AndLeavesModelUnsetWhenServerUnreachable()
    {
        var display = new ScriptedProviderCliDisplay("http://ollama.local:1234");
        var setup = new OllamaProviderSetup(
            display,
            () => new HttpClient(new UnreachableHandler()));

        var session = await setup.BeginAsync(new ProviderSetupRequest("ollama", "home"), CancellationToken.None);
        session.ShouldNotBeNull();
        var result = await session.ConfigureAsync(CancellationToken.None);

        result.ShouldNotBeNull();
        result.BaseUrl.ShouldBe("http://ollama.local:1234/v1");
        result.Api.ShouldBe("openai-completions");
        result.DefaultModel.ShouldBeNull();
        display.Output.ShouldContain("Could not reach Ollama to discover models.");
        display.Output.ShouldContain("botnexus config set providers.ollama.defaultModel <model>");
    }

    /// <summary>#5288: characterises the Ollama subtree operators see in <c>--help</c>.</summary>
    [Fact]
    public void Ollama_command_surface_is_unchanged()
    {
        var ollama = CommandSurfaceRenderer.ProviderCommand().Subcommands.Single(c => c.Name == "ollama");

        CommandSurfaceRenderer.Render(ollama).ShouldBe("""
            ollama: Ollama local model diagnostics and helpers.
              status: Check Ollama server connectivity and version.
                --url [default: null]: Ollama server URL (default: http://localhost:11434).
              models: List models available on the local Ollama instance.
                --url [default: null]: Ollama server URL (default: http://localhost:11434).
              test: Round-trip a single request through Ollama to confirm end-to-end connectivity.
                --url [default: null]: Ollama server URL (default: http://localhost:11434).
                --model [default: null]: Model to test (default: first available model).
                --prompt [default: Respond with the single word: ok.]: Prompt to send.

            """.ReplaceLineEndings("\n"));
    }

    private static OllamaDiagnostics Diagnostics() => new(new SpectreProviderCliDisplay());

    private sealed class UnreachableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("unreachable", null, HttpStatusCode.ServiceUnavailable);
    }
}
