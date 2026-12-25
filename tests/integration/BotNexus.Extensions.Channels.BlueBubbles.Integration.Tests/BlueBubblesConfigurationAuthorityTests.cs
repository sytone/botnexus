using System.Text.Json;
using System.Text.Json.Nodes;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Channels;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Extensions.Channels.BlueBubbles.Integration.Tests;

/// <summary>
/// Proves the adapter reads its options from the physical home-rooted <c>config.sqlite</c>
/// authority, and that a <c>config.json</c> projection beside it is never consulted.
/// </summary>
public sealed class BlueBubblesConfigurationAuthorityTests
{
    private const string Chat = "iMessage;-;+15555550100";
    private const string Sender = "+15555550100";
    private const string Secret = "test-only-webhook-secret-at-least-32-characters";
    private const string Payload = """
        {"type":"new-message","data":{"guid":"message-1","text":"Hello",
        "isFromMe":false,"dateCreated":1700000000000,"handle":{"address":"+15555550100"},
        "chats":[{"guid":"iMessage;-;+15555550100"}],"associatedMessageGuid":null,"itemType":0}}
        """;

    [Theory]
    [InlineData("absent")]
    [InlineData("corrupt")]
    [InlineData("conflicting")]
    public async Task DynamicExtension_SqliteAuthority_IgnoresProjection(string projection)
    {
        var home = Path.Combine(Path.GetTempPath(), "bluebubbles-config-" + Guid.NewGuid().ToString("N"));
        var storePath = Path.Combine(home, ConfigStoreBootstrap.StoreFileName);
        Directory.CreateDirectory(home);
        try
        {
            var configPath = Path.Combine(home, "config.json");
            var seed = new JsonObject
            {
                ["version"] = 1,
                ["gateway"] = new JsonObject
                {
                    ["extensions"] = new JsonObject
                    {
                        ["botnexus-bluebubbles"] = JsonSerializer.SerializeToNode(new BlueBubblesChannelOptions
                        {
                            ServerUrl = "https://mac.example.test",
                            Password = "test &password?",
                            WebhookSecret = Secret,
                            AgentId = "assistant",
                            AllowedChatGuids = [Chat],
                            AllowedSenders = [Sender]
                        }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                    }
                }
            };
            await ConfigStoreBootstrap.PopulateAsync(storePath, seed);
            if (projection != "absent")
                await File.WriteAllTextAsync(configPath, projection == "corrupt" ? "{" : """{"gateway":{"extensions":{"botnexus-bluebubbles":{"webhookSecret":"wrong","agentId":"wrong"}}}}""");
            var configuration = new ConfigurationBuilder().AddPlatformConfiguration(configPath).Build();
            using var configurationLifetime = (IDisposable)configuration;
            using var adapter = new BlueBubblesChannelAdapter(
                NullLogger<BlueBubblesChannelAdapter>.Instance,
                Microsoft.Extensions.Options.Options.Create(new BlueBubblesChannelOptions()),
                configuration);
            var dispatcher = new RecordingDispatcher();
            await adapter.StartAsync(dispatcher);
            adapter.AuthenticateWebhook(Secret).ShouldBeTrue();
            await adapter.HandleWebhookAsync(JsonSerializer.Deserialize<JsonElement>(Payload), CancellationToken.None);
            dispatcher.Messages.ShouldHaveSingleItem().RoutingHints.ShouldNotBeNull()
                .RequestedAgentId.ShouldBe(AgentId.From("assistant"));
            await adapter.StopAsync();
        }
        finally
        {
            ConfigStoreBootstrap.ReleaseConnections(storePath);
            Directory.Delete(home, recursive: true);
        }
    }

    private sealed class RecordingDispatcher : IChannelDispatcher
    {
        public List<InboundMessage> Messages { get; } = [];

        public Task DispatchAsync(InboundMessage message, CancellationToken cancellationToken = default)
        {
            Messages.Add(message);
            return Task.CompletedTask;
        }
    }
}
