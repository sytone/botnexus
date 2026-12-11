using System.Net;
using System.Text;
using BotNexus.Extensions.Channels.BlueBubbles;
using BotNexus.Extensions.Channels.SignalR;
using BotNexus.Gateway.Abstractions.Channels;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace BotNexus.Gateway.Tests.Channels;

public sealed class BlueBubblesGatewayAuthenticationTests
{
    [Fact]
    public async Task Webhook_UsesExtensionAuthenticationThroughGatewayPipeline()
    {
        const string secret = "test-only-webhook-secret-at-least-32-characters";
        var adapter = new BlueBubblesChannelAdapter(
            NullLogger<BlueBubblesChannelAdapter>.Instance,
            Options.Create(new BlueBubblesChannelOptions
            {
                ServerUrl = "https://mac.example.test",
                Password = "test-password",
                WebhookSecret = secret,
                AgentId = "assistant",
                AllowedChatGuids = ["chat"],
                AllowedSenders = ["sender"]
            }));
        await adapter.StartAsync(new Mock<IChannelDispatcher>().Object);
        var auth = new Mock<IGatewayAuthHandler>();
        auth.Setup(handler => handler.AuthenticateAsync(It.IsAny<GatewayAuthContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GatewayAuthResult.Failure("Missing API key."));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(auth.Object);
        builder.Services.AddSingleton<IChannelAdapter>(adapter);
        var app = builder.Build();
        var portalDirectory = Directory.CreateTempSubdirectory("bn-webhook-portal-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(portalDirectory.FullName, "index.html"), "portal shell");
            app.UseRouting();
            SignalREndpointContributor.MapBlazorApp(app, portalDirectory.FullName, pathPrefix: null);
            new BlueBubblesWebhookEndpointContributor().MapEndpoints(app);
            app.UseMiddleware<GatewayAuthMiddleware>();
            await app.StartAsync();
            using var client = app.GetTestClient();

            using var rejected = await client.PostAsync("/bluebubbles/webhook?token=wrong",
                new StringContent("not json", Encoding.UTF8, "application/json"));
            rejected.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            using var accepted = await client.PostAsync("/bluebubbles/webhook?token=" + secret,
                new StringContent("""{"type":"other"}""", Encoding.UTF8, "application/json"));
            accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
            using var wrongMethod = await client.GetAsync("/bluebubbles/webhook");
            wrongMethod.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            using var childRoute = await client.PostAsync("/bluebubbles/webhook/other", null);
            childRoute.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            using var portal = await client.GetAsync("/portal-page");
            portal.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await portal.Content.ReadAsStringAsync()).ShouldBe("portal shell");
        }
        finally
        {
            await adapter.StopAsync();
            await app.DisposeAsync();
            portalDirectory.Delete(recursive: true);
        }
    }
}
