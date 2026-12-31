using System.Net.Http.Json;
using BotNexus.Agent.Providers.Core.Cli;
using Spectre.Console;

namespace BotNexus.Agent.Providers.Ollama.Cli;

/// <summary>
/// The <c>botnexus provider ollama</c> diagnostics: <c>status</c>, <c>models</c> and <c>test</c>.
/// They talk to a local Ollama server directly, without a gateway round-trip, so an operator can
/// check connectivity, see the pulled models and confirm a model answers.
/// </summary>
internal sealed class OllamaDiagnostics(IProviderCliDisplay display)
{
    internal async Task<int> ExecuteStatusAsync(string baseUrl, CancellationToken ct)
    {
        var console = display.Console;
        using var http = OllamaApi.CreateHttpClient();
        try
        {
            var response = await http.GetAsync(baseUrl.TrimEnd('/'), ct);
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                console.MarkupLine($"[green]✓[/] Ollama is running at [green]{SafeUrl(baseUrl)}[/]");
                if (!string.IsNullOrWhiteSpace(body))
                    console.MarkupLine($"[dim]{display.Safe(body.Trim())}[/]");
                return 0;
            }

            console.MarkupLine($"[red]✗[/] Ollama returned HTTP {(int)response.StatusCode} at {SafeUrl(baseUrl)}");
            return 2;
        }
        catch (HttpRequestException ex)
        {
            console.MarkupLine($"[red]✗[/] Cannot reach Ollama at {SafeUrl(baseUrl)}: {SafeMessage(ex.Message)}");
            console.MarkupLine("[dim]Is Ollama running? Start with: ollama serve[/]");
            return 1;
        }
    }

    internal async Task<int> ExecuteModelsAsync(string baseUrl, CancellationToken ct)
    {
        var console = display.Console;
        using var http = OllamaApi.CreateHttpClient();
        OllamaTagsResponse? tags;
        try
        {
            tags = await OllamaApi.GetTagsAsync(http, baseUrl, ct);
        }
        catch (HttpRequestException ex)
        {
            console.MarkupLine($"[red]Cannot reach Ollama at {SafeUrl(baseUrl)}:[/] {SafeMessage(ex.Message)}");
            return 1;
        }

        var models = tags?.Models ?? [];
        if (models.Count == 0)
        {
            console.MarkupLine("[yellow]No models pulled.[/] Run [green]ollama pull <model>[/] to download one.");
            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("Name")
            .AddColumn("Size")
            .AddColumn("Modified")
            .AddColumn("Family")
            .AddColumn("Parameters");

        foreach (var m in models.OrderBy(m => m.Name))
        {
            table.AddRow(
                display.Safe(m.Name ?? "—"),
                FormatSize(m.Size),
                m.ModifiedAt?.ToString("yyyy-MM-dd HH:mm") ?? "—",
                display.Safe(m.Details?.Family ?? "—"),
                display.Safe(m.Details?.ParameterSize ?? "—"));
        }

        console.Write(table);
        console.MarkupLine($"[dim]{models.Count} model(s) at {SafeUrl(baseUrl)}[/]");
        return 0;
    }

    internal async Task<int> ExecuteTestAsync(string baseUrl, string? modelId, string prompt, CancellationToken ct)
    {
        var console = display.Console;
        using var http = OllamaApi.CreateHttpClient();

        // If no model specified, pick the first available
        if (string.IsNullOrWhiteSpace(modelId))
        {
            OllamaTagsResponse? tags;
            try
            {
                tags = await OllamaApi.GetTagsAsync(http, baseUrl, ct);
            }
            catch (HttpRequestException ex)
            {
                console.MarkupLine($"[red]Cannot reach Ollama:[/] {SafeMessage(ex.Message)}");
                return 1;
            }

            modelId = tags?.Models?.FirstOrDefault()?.Name;
            if (string.IsNullOrWhiteSpace(modelId))
            {
                console.MarkupLine("[red]No models available.[/] Pull one first: [green]ollama pull llama3.2[/]");
                return 1;
            }
        }

        console.MarkupLine($"[dim]→ {SafeUrl(baseUrl)} | model: {display.Safe(modelId)}[/]");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var request = new OllamaChatRequest
            {
                Model = modelId,
                Messages = [new OllamaChatMessage { Role = "user", Content = prompt }],
                Stream = false
            };

            var response = await http.PostAsJsonAsync(
                $"{baseUrl.TrimEnd('/')}/api/chat", request, OllamaApi.JsonOptions, ct);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(ct);
                console.MarkupLine($"[red]Ollama returned HTTP {(int)response.StatusCode}:[/] {display.Safe(errorBody)}");
                return 2;
            }

            var result = await response.Content.ReadFromJsonAsync<OllamaChatResponse>(OllamaApi.JsonOptions, ct);
            sw.Stop();

            var text = result?.Message?.Content?.Trim() ?? "";
            console.MarkupLine($"[green]✓[/] Round-trip succeeded in {sw.ElapsedMilliseconds} ms.");
            if (!string.IsNullOrWhiteSpace(text))
                console.MarkupLine($"[dim]Reply:[/] {display.Safe(text)}");

            return 0;
        }
        catch (HttpRequestException ex)
        {
            console.MarkupLine($"[red]Request failed:[/] {SafeMessage(ex.Message)}");
            return 1;
        }
    }

    internal static string FormatSize(long bytes)
    {
        return bytes switch
        {
            >= 1_073_741_824 => $"{bytes / 1_073_741_824.0:0.#} GB",
            >= 1_048_576 => $"{bytes / 1_048_576.0:0.#} MB",
            _ => $"{bytes / 1024.0:0.#} KB"
        };
    }

    private string SafeUrl(string url) => display.Safe(display.ProjectUrl(url));

    private string SafeMessage(string message) => display.Safe(display.ProjectMessage(message));
}
