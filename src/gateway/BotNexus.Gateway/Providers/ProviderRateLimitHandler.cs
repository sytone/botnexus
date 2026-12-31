using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace BotNexus.Gateway.Providers;

/// <summary>
/// Captures provider rate-limit headroom from every provider response.
/// </summary>
/// <remarks>
/// <para>
/// Sits in the shared provider <c>HttpClient</c> pipeline alongside the logging and retry handlers,
/// so one implementation covers every provider rather than each provider growing its own copy.
/// </para>
/// <para>
/// <b>It never reads the response body.</b> Agent turns stream as <c>text/event-stream</c> and the
/// streaming guard exists precisely to stop anything buffering them. Headers are available before
/// the body and cost nothing, which is the whole reason this is viable at all.
/// </para>
/// <para>
/// It does read the <em>request</em> body, to recover the model id. That is safe where the response
/// body is not: the request was serialised by this process moments earlier and is sitting in memory
/// as a buffered string, so reading it re-reads a local buffer rather than consuming a network
/// stream. It is size-capped anyway, because a large tool-result payload is not worth scanning to
/// find a field in the first 200 bytes.
/// </para>
/// <para>
/// Every failure path is swallowed. This is observability: a malformed header, an unparseable body
/// or an unknown host must never turn a working agent turn into an error.
/// </para>
/// </remarks>
public sealed class ProviderRateLimitHandler : DelegatingHandler
{
    /// <summary>Cap on the request bytes scanned for the model id.</summary>
    private const int MaxRequestScanBytes = 64 * 1024;

    private readonly IProviderUsageStore _store;
    private readonly ProviderHostResolver _hosts;
    private readonly RateLimitHeaderReader _headers;
    private readonly ILogger<ProviderRateLimitHandler> _logger;

    /// <summary>Creates the handler.</summary>
    /// <param name="store">Where snapshots and samples are recorded.</param>
    /// <param name="hosts">Attributes each request to a provider from its host.</param>
    /// <param name="headers">Reads the provider's rate-limit headers.</param>
    /// <param name="logger">Logger; used only at Debug.</param>
    public ProviderRateLimitHandler(
        IProviderUsageStore store,
        ProviderHostResolver hosts,
        RateLimitHeaderReader headers,
        ILogger<ProviderRateLimitHandler> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _hosts = hosts ?? throw new ArgumentNullException(nameof(hosts));
        _headers = headers ?? throw new ArgumentNullException(nameof(headers));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var model = await TryReadModelAsync(request, cancellationToken).ConfigureAwait(false);
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        try
        {
            var provider = _hosts.ResolveProvider(request.RequestUri);
            if (provider is not null)
            {
                var snapshot = _headers.Parse(provider, response, DateTimeOffset.UtcNow);
                var failed = !response.IsSuccessStatusCode;

                // Request and failure counts do not depend on optional model or rate-limit data.
                // The store retains an explicit unknown-model sample and advances token baselines
                // only when this response supplied a usable counter.
                _store.Record(snapshot, model, failed);
            }
        }
        catch (Exception ex)
        {
            // Observability must never break the call it is observing.
            _logger.LogDebug(ex, "Rate-limit capture failed; continuing.");
        }

        return response;
    }

    /// <summary>
    /// Recovers the <c>model</c> field from a buffered JSON request body.
    /// </summary>
    /// <param name="request">The outgoing request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The model id, or null when it cannot be determined cheaply.</returns>
    private static async Task<string?> TryReadModelAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            if (request.Content is null)
                return null;

            // Only inspect content already sitting in memory. Anything else could be a stream that
            // reading here would consume out from under the request itself.
            if (request.Content is not StringContent and not ByteArrayContent)
                return null;

            var length = request.Content.Headers.ContentLength;
            if (length is > MaxRequestScanBytes)
                return null;

            var json = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("model", out var m) &&
                m.ValueKind == JsonValueKind.String)
            {
                return m.GetString();
            }
        }
        catch
        {
            // A body that is not JSON, is too large, or cannot be re-read is simply not a source of
            // a model id. Never a reason to fail the request.
        }

        return null;
    }
}
