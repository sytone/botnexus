using System.Net;
using BotNexus.Agent.Providers.Copilot.Responses;

namespace BotNexus.Agent.Providers.Copilot.Tests.Responses;

/// <summary>
/// #4789: the Responses WebSocket handshake must not follow a redirect off the trusted endpoint,
/// or the conversation sent after the handshake would reach whichever host the redirect named.
/// </summary>
public sealed class CopilotResponsesWebSocketRedirectTests
{
    [Fact]
    public async Task Handshake_RedirectToAnotherHost_IsRejectedWithoutContactingIt()
    {
        var handler = new RedirectingHandler(new Uri("wss://copilot-api.contoso.ghe.com/responses"));
        using var invoker = new HttpMessageInvoker(handler);
        await using var transport = new CopilotResponsesWebSocketTransport(invoker);

        var ex = await Should.ThrowAsync<CopilotResponsesWebSocketHandshakeException>(() => transport
            .ConnectAsync(new Uri("wss://copilot-api.acme.ghe.com/responses"), new Dictionary<string, string>(), CancellationToken.None)
            .AsTask());

        ex.StatusCode.ShouldBe(302);
        handler.Requests.ShouldHaveSingleItem().Host.ShouldBe("copilot-api.acme.ghe.com");
    }

    [Fact]
    public void DefaultHandshakeHandler_DoesNotFollowRedirects()
    {
        using var handler = CopilotResponsesWebSocketTransport.CreateHandshakeHandler();

        handler.AllowAutoRedirect.ShouldBeFalse();
    }

    private sealed class RedirectingHandler(Uri location) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri ?? throw new InvalidOperationException("Request has no URI."));
            var response = new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = request };
            response.Headers.Location = location;
            return Task.FromResult(response);
        }
    }
}
