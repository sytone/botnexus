using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotNexus.Agent.Providers.Ollama.Cli;

/// <summary>
/// The parts of the native Ollama HTTP API the CLI uses (<c>/api/tags</c> and <c>/api/chat</c>),
/// shared by the diagnostics commands and the setup flow.
/// </summary>
internal static class OllamaApi
{
    internal const string DefaultBaseUrl = "http://localhost:11434";

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static HttpClient CreateHttpClient() => new() { Timeout = TimeSpan.FromSeconds(30) };

    internal static Task<OllamaTagsResponse?> GetTagsAsync(HttpClient http, string baseUrl, CancellationToken ct)
        => http.GetFromJsonAsync<OllamaTagsResponse>($"{baseUrl.TrimEnd('/')}/api/tags", JsonOptions, ct);
}

internal sealed class OllamaTagsResponse
{
    [JsonPropertyName("models")]
    public List<OllamaModel> Models { get; set; } = [];
}

internal sealed class OllamaModel
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("modified_at")]
    public DateTime? ModifiedAt { get; set; }

    [JsonPropertyName("details")]
    public OllamaModelDetails? Details { get; set; }
}

internal sealed class OllamaModelDetails
{
    [JsonPropertyName("family")]
    public string? Family { get; set; }

    [JsonPropertyName("parameter_size")]
    public string? ParameterSize { get; set; }
}

internal sealed class OllamaChatRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = "";

    [JsonPropertyName("messages")]
    public List<OllamaChatMessage> Messages { get; set; } = [];

    [JsonPropertyName("stream")]
    public bool Stream { get; set; }
}

internal sealed class OllamaChatMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = "";

    [JsonPropertyName("content")]
    public string Content { get; set; } = "";
}

internal sealed class OllamaChatResponse
{
    [JsonPropertyName("message")]
    public OllamaChatMessage? Message { get; set; }
}
