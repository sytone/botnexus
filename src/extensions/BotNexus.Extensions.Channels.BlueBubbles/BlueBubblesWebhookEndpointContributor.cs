using System.Text.Json;
using BotNexus.Gateway.Abstractions.Channels;
using BotNexus.Gateway.Abstractions.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BotNexus.Extensions.Channels.BlueBubbles;

/// <summary>
/// Receives BlueBubbles webhooks. BlueBubbles supports a URL but no custom authentication header,
/// so the URL carries a separate shared token; reverse proxies must redact its query string.
/// </summary>
public sealed class BlueBubblesWebhookEndpointContributor : IEndpointContributor
{
    /// <inheritdoc />
    public void MapEndpoints(WebApplication app) =>
        app.MapPost("/bluebubbles/webhook", HandleAsync).WithName("BlueBubblesWebhook").AllowAnonymous().ExcludeFromDescription();

    internal static async Task<IResult> HandleAsync(HttpRequest request, IServiceProvider services, CancellationToken cancellationToken)
    {
        var adapter = services.GetServices<IChannelAdapter>().OfType<BlueBubblesChannelAdapter>().FirstOrDefault();
        if (adapter is null)
            return Results.NotFound();
        var logger = services.GetService<ILogger<BlueBubblesWebhookEndpointContributor>>();
        if (!adapter.AuthenticateWebhook(request.Query["token"].ToString()))
        {
            logger?.LogWarning("BlueBubbles rejected unauthenticated webhook");
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        if (!adapter.IsRunning)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

        // Bound streamed/chunked bodies too, not just the untrusted Content-Length header.
        var buffer = new byte[65537];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await request.Body.ReadAsync(buffer.AsMemory(count), cancellationToken);
            if (read == 0)
                break;
            count += read;
        }
        if (count == buffer.Length)
        {
            logger?.LogWarning("BlueBubbles rejected an oversized webhook");
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, count));
            var result = await adapter.HandleWebhookAsync(document.RootElement, cancellationToken);
            return result switch
            {
                BlueBubblesWebhookResult.Invalid => Results.BadRequest(),
                BlueBubblesWebhookResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                BlueBubblesWebhookResult.Unavailable => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
                _ => Results.Ok()
            };
        }
        catch (JsonException)
        {
            logger?.LogWarning("BlueBubbles rejected malformed webhook JSON");
            return Results.BadRequest();
        }
    }
}
