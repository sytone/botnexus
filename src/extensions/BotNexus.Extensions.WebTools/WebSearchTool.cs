using System.Text;
using System.Text.Json;
using BotNexus.Agent.Core.Tools;
using BotNexus.Agent.Core.Types;
using BotNexus.Domain.Text;
using BotNexus.Extensions.WebTools.Search;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Security;
using Microsoft.Extensions.Logging;

namespace BotNexus.Extensions.WebTools;

/// <summary>
/// Web search tool with multi-engine support (Brave, Tavily, Bing, Microsoft) and search served by
/// the agent's own model provider.
/// Returns formatted markdown results.
/// </summary>
public sealed class WebSearchTool : IAgentTool, IDisposable, IAsyncDisposable
{
    private readonly WebSearchConfig _config;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ProviderServiceEndpoint? _providerSearch;
    private readonly ILogger<WebSearchTool> _logger;
    private readonly ILoggerFactory? _loggerFactory;

    /// <summary>
    /// Optional secret redactor (#3360). Consumed at exactly one place -- <see cref="ErrorResult"/> --
    /// so a future <c>catch</c> branch cannot reach an unredacted message by forgetting to call it,
    /// mirroring the single-choke-point discipline
    /// <see cref="BotNexus.Agent.Providers.Core.ProviderHttpErrorHelper.ThrowForFailedResponse"/>
    /// established for the provider path in #2881.
    /// </summary>
    private readonly ISecretRedactor? _secretRedactor;

    private readonly object _providerGate = new();
    private ISearchProvider? _provider;
    private bool _disposed;

    public WebSearchTool(
        WebSearchConfig config,
        HttpClient? httpClient = null,
        ProviderServiceEndpoint? providerSearch = null,
        ILogger<WebSearchTool>? logger = null,
        ILoggerFactory? loggerFactory = null,
        ISecretRedactor? secretRedactor = null)
    {
        _config = config;
        _secretRedactor = secretRedactor;
        _providerSearch = providerSearch;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<WebSearchTool>.Instance;
        _loggerFactory = loggerFactory;

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            // #4789: provider-hosted search sends the provider instance's credential to the endpoint
            // that credential is bound to; a followed 307/308 would replay the query and credential to
            // whatever host it names, so the client this tool owns refuses redirects for it.
            OwnedHandler = new HttpClientHandler
            {
                AllowAutoRedirect = !config.UsesProviderHostedSearch
            };
            _httpClient = new HttpClient(OwnedHandler)
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            _ownsHttpClient = true;
        }
    }

    // The primary handler of the client this tool created itself; null when the caller supplied one.
    internal HttpClientHandler? OwnedHandler { get; }

    /// <inheritdoc />
    public string Name => "web_search";

    /// <inheritdoc />
    public string Label => "Web Search";

    /// <summary>Content source classification for turn-taint accumulation (#2519). Result titles and snippets are attacker-influenceable remote text (SEO-poisonable).</summary>
    public string ContentSource => ToolContentSource.Network;

    /// <inheritdoc />
    public Tool Definition => new(
        Name,
        "Search the web using a configurable provider and return formatted results.",
        JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "query": {
                  "type": "string",
                  "description": "Search query."
                },
                "count": {
                  "type": "integer",
                  "description": "Maximum number of results to return. Clamped to [1, configured max]. Default: configured max."
                }
              },
              "required": ["query"]
            }
            """).RootElement.Clone());

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, object?>> PrepareArgumentsAsync(
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var query = ReadString(arguments, "query");
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("query is required.");

        var count = ReadInt(args: arguments, key: "count");

        IReadOnlyDictionary<string, object?> prepared = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["query"] = query,
            ["count"] = count,
        };

        return Task.FromResult(prepared);
    }

    /// <inheritdoc />
    public async Task<AgentToolResult> ExecuteAsync(
        string toolCallId,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default,
        AgentToolUpdateCallback? onUpdate = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var query = (string)arguments["query"]!;
        var providerName = _config.Provider.ToLowerInvariant();
        _logger.LogInformation("WebSearch executing: provider={Provider} query={Query} maxResults={MaxResults}", providerName, query, _config.MaxResults);
        var apiKey = string.Empty;

        if (_config.UsesProviderHostedSearch)
        {
            // No binding means the agent's provider offers no search, so there is no endpoint its
            // credential may be sent to; fail here rather than at some fallback host.
            if (_providerSearch is null)
                return TextResult("Web search is configured to use the agent's provider, but that provider does not offer web search.");
        }
        else
        {
            apiKey = ResolveEnvValue(_config.ApiKey ?? string.Empty);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return TextResult(
                    "Web search requires an API key. Configure 'apiKey' in the 'botnexus-web' extension config.");
            }
        }

        // Create provider based on config
        var provider = CreateProvider(apiKey);
        if (provider is null)
        {
            return TextResult(
                $"Unknown search provider: '{_config.Provider}'. Supported: brave, tavily, bing, microsoft, {WebSearchConfig.ProviderHostedSearch}.");
        }

        try
        {
            var effectiveCount = _config.MaxResults;
            if (arguments.TryGetValue("count", out var countVal) && countVal is int requestedCount && requestedCount > 0)
            {
                effectiveCount = Math.Min(requestedCount, _config.MaxResults);
            }

            var results = await provider.SearchAsync(query, effectiveCount, cancellationToken)
                .ConfigureAwait(false);
            _logger.LogInformation("WebSearch completed: provider={Provider} query={Query} resultCount={Count}", providerName, query, results.Count);

            if (results.Count == 0)
            {
                return TextResult($"No results found for \"{query}\".");
            }

            // Format results as markdown
            var output = new StringBuilder();
            output.AppendLine($"## Search Results for \"{query}\"");
            output.AppendLine();

            for (var i = 0; i < results.Count; i++)
            {
                var result = results[i];
                output.AppendLine($"{i + 1}. **[{result.Title}]({result.Url})**");
                if (!string.IsNullOrWhiteSpace(result.Snippet))
                {
                    output.AppendLine($"   {result.Snippet}");
                }

                output.AppendLine();
            }

            // THE untrusted-content boundary for this tool (#2813). Titles, URLs and snippets are
            // written by whoever ranks for the query, so they are attacker-influenced text about to
            // be spliced into the turn - and, via the transcript, into durable memory.
            //
            // Applied EXACTLY ONCE, here, over the assembled document rather than per field or per
            // provider. Four providers already carry four verbatim copies of the size-cap decision;
            // a fifth duplicated decision - and five places for a new marker to be added to only
            // four of - is the defect this issue exists to prevent. Sanitizing the whole document
            // also catches markup a marker split ACROSS fields would smuggle past a per-field pass.
            // ISearchProvider therefore stays a pure transport contract: providers parse, this tool
            // sanitizes. WebSearchToolSanitizationTests pins that division.
            return TextResult(UntrustedContentSanitizer.Sanitize(output.ToString().TrimEnd()));
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "WebSearch HTTP error: provider={Provider} query={Query} status={Status}", providerName, query, ex.StatusCode);
            return ErrorResult($"Search API error: {ex.Message}");
        }
        catch (TaskCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ErrorResult("Search cancelled.");
        }
        catch (Exception ex)
        {
            return ErrorResult($"Error performing search: {ex.Message}");
        }
    }

    /// <summary>
    /// THE model-visible error boundary for this tool (#3360). Every failure branch returns through
    /// here so redaction is one decision rather than one-per-<c>catch</c>.
    ///
    /// <para>
    /// <b>Why error text needs this at all when success bodies already pass
    /// <c>UntrustedContentSanitizer</c> (#2813).</b> That sanitizer is a prompt-injection markup
    /// filter, not a secret redactor, and it never ran on these branches. Search providers echo
    /// request headers into 401/403 error pages, and an intermediary proxy can put a credential in
    /// any exception message; the resulting text is persisted to the transcript, which the memory
    /// indexer reads, so a leak here survives session deletion.
    /// </para>
    ///
    /// <para>
    /// <b>A null redactor is a deliberate pass-through, not a blanket drop.</b> Same contract as
    /// <c>ProviderHttpErrorHelper.Redact</c>: a host that has not wired the redactor keeps its
    /// diagnostics rather than silently losing them, so nothing breaks by omission.
    /// </para>
    /// </summary>
    private AgentToolResult ErrorResult(string message)
        => TextResult(_secretRedactor is null || string.IsNullOrEmpty(message)
            ? message
            : _secretRedactor.Redact(message));

    private ISearchProvider? CreateProvider(string? apiKey)
    {
        if (_provider is not null)
            return _provider;

        lock (_providerGate)
        {
            if (_config.UsesProviderHostedSearch && _providerSearch is not null)
                return _provider ??= new ProviderMcpSearchProvider(_providerSearch, _httpClient,
                    _loggerFactory?.CreateLogger<ProviderMcpSearchProvider>());

            _provider ??= _config.Provider.ToLowerInvariant() switch
            {
                "brave" when !string.IsNullOrWhiteSpace(apiKey) => new BraveSearchProvider(_httpClient, apiKey),
                "tavily" when !string.IsNullOrWhiteSpace(apiKey) => new TavilySearchProvider(_httpClient, apiKey),
                "bing" when !string.IsNullOrWhiteSpace(apiKey) => new BingSearchProvider(_httpClient, apiKey),
                "microsoft" or "microsoft-ai" when !string.IsNullOrWhiteSpace(apiKey) => new MicrosoftAiSearchProvider(_httpClient, apiKey),
                _ => null
            };
        }

        return _provider;
    }

    /// <summary>
    /// Resolves environment variable substitution patterns like ${env:VAR_NAME}.
    /// </summary>
    private static string ResolveEnvValue(string value)
    {
        if (!value.StartsWith("${env:", StringComparison.Ordinal) || !value.EndsWith('}'))
            return value;

        var inner = value.AsSpan(6, value.Length - 7); // strip ${env: and }
        var defaultSep = inner.IndexOf(":-", StringComparison.Ordinal);

        if (defaultSep >= 0)
        {
            var varName = inner[..defaultSep].ToString();
            var defaultValue = inner[(defaultSep + 2)..].ToString();
            return Environment.GetEnvironmentVariable(varName) ?? defaultValue;
        }

        return Environment.GetEnvironmentVariable(inner.ToString()) ?? string.Empty;
    }

    #region Argument Helpers

    private static string? ReadString(IReadOnlyDictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var value) || value is null) return null;
        return value switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
            JsonElement el => el.ToString(),
            _ => value.ToString()
        };
    }

    private static int? ReadInt(IReadOnlyDictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var value) || value is null) return null;
        return value switch
        {
            int i => i,
            long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
            // Tolerate fractional or out-of-range JSON numbers and non-numeric strings:
            // return null so callers fall back to the configured default instead of throwing.
            JsonElement { ValueKind: JsonValueKind.Number } el when el.TryGetInt32(out var n) => n,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => null
        };
    }

    private static AgentToolResult TextResult(string text)
        => new([new AgentToolContent(AgentToolContentType.Text, text)]);

    #endregion

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_provider is IAsyncDisposable asyncDisposableProvider)
        {
            asyncDisposableProvider.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        else if (_provider is IDisposable disposableProvider)
        {
            disposableProvider.Dispose();
        }

        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        if (_provider is IAsyncDisposable asyncDisposableProvider)
        {
            await asyncDisposableProvider.DisposeAsync().ConfigureAwait(false);
        }
        else if (_provider is IDisposable disposableProvider)
        {
            disposableProvider.Dispose();
        }

        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
