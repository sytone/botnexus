using BotNexus.Agent.Providers.Core.Cli;
using Spectre.Console;

namespace BotNexus.Agent.Providers.Ollama.Cli;

/// <summary>
/// The <c>botnexus provider setup</c> flow for a local Ollama server: asks for the server URL,
/// points the instance at its OpenAI-compatible endpoint and offers the pulled models as the
/// default. No API key is needed.
/// </summary>
public sealed class OllamaProviderSetup : IProviderSetupContributor
{
    private readonly IProviderCliDisplay _display;
    private readonly Func<HttpClient> _createHttpClient;

    /// <summary>Creates the setup over the host's console.</summary>
    /// <param name="display">The host console port.</param>
    public OllamaProviderSetup(IProviderCliDisplay display)
        : this(display, OllamaApi.CreateHttpClient)
    {
    }

    internal OllamaProviderSetup(IProviderCliDisplay display, Func<HttpClient> createHttpClient)
    {
        ArgumentNullException.ThrowIfNull(display);
        ArgumentNullException.ThrowIfNull(createHttpClient);
        _display = display;
        _createHttpClient = createHttpClient;
    }

    /// <inheritdoc />
    public string ProviderKey => "ollama";

    /// <inheritdoc />
    public string DisplayName => "Ollama (local — no API key required)";

    /// <inheritdoc />
    public int Order => 40;

    /// <inheritdoc />
    public Task<IProviderSetupSession?> BeginAsync(ProviderSetupRequest request, CancellationToken cancellationToken)
        => Task.FromResult<IProviderSetupSession?>(new Session(this, request.Instance));

    private sealed class Session(OllamaProviderSetup setup, string instance) : IProviderSetupSession
    {
        public async Task<ProviderSetupResult?> ConfigureAsync(CancellationToken cancellationToken)
        {
            var display = setup._display;
            var baseUrl = display.Console.Prompt(
                new TextPrompt<string>("Ollama server URL:")
                    .DefaultValue(OllamaApi.DefaultBaseUrl)
                    .Validate(url => Uri.IsWellFormedUriString(url, UriKind.Absolute)
                        ? ValidationResult.Success()
                        : ValidationResult.Error("Must be a valid URL.")));

            display.Console.MarkupLine($"[dim]Base URL: {display.Safe(display.ProjectUrl(baseUrl))}, API: openai-completions[/]\n");

            return new ProviderSetupResult("ollama")
            {
                BaseUrl = baseUrl.TrimEnd('/') + "/v1",
                Api = "openai-completions",
                DefaultModel = await PickPulledModelAsync(baseUrl, cancellationToken),
            };
        }

        public Task CommitAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        // Offers the models already pulled on the server; an unreachable or empty server leaves the
        // default model unset rather than failing the setup.
        private async Task<string?> PickPulledModelAsync(string baseUrl, CancellationToken cancellationToken)
        {
            var display = setup._display;
            using var http = setup._createHttpClient();
            OllamaTagsResponse? tags;
            try
            {
                tags = await OllamaApi.GetTagsAsync(http, baseUrl, cancellationToken);
            }
            catch (HttpRequestException)
            {
                display.Console.MarkupLine("[yellow]Could not reach Ollama to discover models.[/]");
                display.Console.MarkupLine($"[dim]You can set the default model later with [green]botnexus config set providers.{display.Safe(instance)}.defaultModel <model>[/].[/]");
                return null;
            }

            var models = tags?.Models ?? [];
            if (models.Count == 0)
            {
                display.Console.MarkupLine("[yellow]No models pulled on Ollama.[/] Run [green]ollama pull <model>[/] after setup.");
                return null;
            }

            var modelNames = models.Select(m => m.Name ?? "unknown").OrderBy(n => n).ToList();
            var selected = display.Console.Prompt(
                new SelectionPrompt<string>()
                    .Title("Select a default model:")
                    .PageSize(15)
                    .AddChoices(modelNames));

            display.Console.MarkupLine($"Default model: [green]{display.Safe(selected)}[/]\n");
            return selected;
        }
    }
}
