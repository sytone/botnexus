using System.Net;
using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Agent.Providers.Core.Cli.Testing;
using Shouldly;

namespace BotNexus.Agent.Providers.Ollama.Cli.Tests;

/// <summary>
/// The Ollama provider's CLI surface: <c>provider ollama status|models|test</c> diagnostics and the
/// setup-wizard flow, exercised through the command the Ollama CLI package contributes.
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
    public void Build_registers_ollama_subcommand(string name)
        => ProviderCliRoot.CommandOf(new OllamaProviderCliContributor(new ScriptedProviderCliDisplay()))
            .Subcommands.ShouldContain(c => c.Name == name);

    [Fact]
    public async Task Setup_PointsTheInstanceAtTheOpenAiCompatibleEndpoint_AndLeavesModelUnsetWhenServerUnreachable()
    {
        var display = new ScriptedProviderCliDisplay("http://ollama.local:1234");
        var setup = new OllamaProviderSetup(
            display,
            new FixedProviderCliHome("home"),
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
        display.Output.ShouldNotContain("--target");
    }

    [Theory]
    [InlineData("other [home]")]
    [InlineData("/srv/botnexus/$team")]
    public async Task Setup_UnreachableServer_HintRemindsToReuseANonDefaultTarget(string home)
    {
        // The hint must reach the home being set up. Embedding the path would not survive a shell
        // copy and paste ($team expands in Bash and PowerShell), so it names a placeholder and
        // reminds the operator to pass the --target they used.
        var display = new ScriptedProviderCliDisplay();
        var setup = new OllamaProviderSetup(
            display,
            new FixedProviderCliHome("home"),
            () => new HttpClient(new UnreachableHandler()));

        var session = await setup.BeginAsync(new ProviderSetupRequest("ollama", home), CancellationToken.None);
        (await session.ShouldNotBeNull().ConfigureAsync(CancellationToken.None)).ShouldNotBeNull();

        display.Output.ShouldContain("botnexus config set providers.ollama.defaultModel <model> --target <home>");
        display.Output.ShouldContain("passing the same --target as this setup");
        display.Output.ShouldNotContain(home);
    }

    [Fact]
    public async Task Setup_OffersThePulledModels_WithTheirNamesShownLiterally()
    {
        // Model names come from the server, so they must not be parsed as console markup.
        var display = new ScriptedProviderCliDisplay(["", ""]);
        var setup = new OllamaProviderSetup(
            display,
            new FixedProviderCliHome("home"),
            () => new HttpClient(new TagsHandler("""{"models":[{"name":"zeta"},{"name":"llama[/]:8b"}]}""")));

        var session = await setup.BeginAsync(new ProviderSetupRequest("ollama", "home"), CancellationToken.None);
        var result = await session.ShouldNotBeNull().ConfigureAsync(CancellationToken.None);

        result.ShouldNotBeNull().DefaultModel.ShouldBe("llama[/]:8b");
        display.Output.ShouldContain("> llama[/]:8b");
        display.Output.ShouldContain("Default model: llama[/]:8b");
    }

    /// <summary>#5288: characterises the Ollama subtree operators see in <c>--help</c>.</summary>
    [Fact]
    public void Ollama_command_surface_is_unchanged()
    {
        var ollama = ProviderCliRoot.CommandOf(new OllamaProviderCliContributor(new ScriptedProviderCliDisplay()));

        ollama.Name.ShouldBe("ollama");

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

    private static OllamaDiagnostics Diagnostics() => new(new ScriptedProviderCliDisplay());

    private sealed class TagsHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
    }

    private sealed class UnreachableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("unreachable", null, HttpStatusCode.ServiceUnavailable);
    }
}
