using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Channels;
using BotNexus.Gateway.Abstractions.Events;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BotNexus.Extensions.Channels.BlueBubbles.Tests;

public sealed class BlueBubblesChannelAdapterTests
{
    private const string Chat = "iMessage;-;+15555550100";
    private const string Sender = "+15555550100";
    private const string Secret = "test-only-webhook-secret-at-least-32-characters";
    private const string Payload = """
        {"type":"new-message","data":{"guid":"message-1","text":"Hello",
        "isFromMe":false,"dateCreated":1700000000000,"handle":{"address":"+15555550100"},
        "chats":[{"guid":"iMessage;-;+15555550100"}],"associatedMessageGuid":null,"itemType":0}}
        """;

    [Fact]
    public async Task WebhookRegistration_DelegatesAuthenticationOnlyOnItsPostEndpoint()
    {
        var builder = WebApplication.CreateSlimBuilder();
        await using var app = builder.Build();
        new BlueBubblesWebhookEndpointContributor().MapEndpoints(app);

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).ToList();
        var endpoint = endpoints.ShouldHaveSingleItem();
        endpoint.Metadata.GetMetadata<IAllowAnonymous>().ShouldNotBeNull();
        endpoint.Metadata.GetMetadata<IHttpMethodMetadata>().ShouldNotBeNull()
            .HttpMethods.ShouldBe([HttpMethods.Post]);
    }

    private static BlueBubblesChannelOptions Options() => new()
    {
        ServerUrl = "https://mac.example.test",
        Password = "test &password?",
        WebhookSecret = Secret,
        AgentId = "assistant",
        AllowedChatGuids = [Chat],
        AllowedSenders = [Sender]
    };

    private static BlueBubblesChannelAdapter Create(
        BlueBubblesChannelOptions? options = null,
        HttpMessageHandler? handler = null,
        IConfiguration? configuration = null)
    {
        return new BlueBubblesChannelAdapter(
            NullLogger<BlueBubblesChannelAdapter>.Instance,
            Microsoft.Extensions.Options.Options.Create(options ?? Options()),
            configuration,
            handler ?? new RecordingHandler());
    }

    private static JsonElement Event(Action<JsonObject>? edit = null)
    {
        var node = JsonNode.Parse(Payload).ShouldBeOfType<JsonObject>();
        edit?.Invoke(node);
        return JsonSerializer.SerializeToElement(node);
    }

    [Fact]
    public async Task Webhook_ValidMessage_RoutesTypedIdentityAndNativeChat()
    {
        var adapter = Create();
        var dispatcher = new RecordingDispatcher();
        await adapter.StartAsync(dispatcher);
        (await adapter.HandleWebhookAsync(Event(), CancellationToken.None)).ShouldBe(BlueBubblesWebhookResult.Accepted);
        var message = dispatcher.Messages.ShouldHaveSingleItem();
        message.ChannelType.ShouldBe(ChannelKey.From("bluebubbles"));
        message.ChannelAddress.ShouldBe(ChannelAddress.From(Chat));
        message.SenderId.ShouldBe(Sender);
        message.Sender.AsUser.ShouldBe(UserId.From(Sender));
        message.Content.ShouldBe("Hello");
        message.Timestamp.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(1700000000000));
        message.RoutingHints.ShouldNotBeNull().RequestedAgentId.ShouldBe(AgentId.From("assistant"));
        message.StreamResponse.ShouldBeFalse();
        await adapter.StopAsync();
    }

    [Theory]
    [InlineData("self")]
    [InlineData("reaction")]
    [InlineData("system")]
    [InlineData("attachment")]
    [InlineData("update")]
    public async Task Webhook_NonTextOrSelfEvent_DoesNotStartAgent(string kind)
    {
        var adapter = Create();
        var dispatcher = new RecordingDispatcher();
        await adapter.StartAsync(dispatcher);
        var payload = Event(node =>
        {
            var data = node["data"].ShouldBeOfType<JsonObject>();
            switch (kind)
            {
                case "self": data["isFromMe"] = true; break;
                case "reaction":
                    data["associatedMessageGuid"] = "p:0/other";
                    data["associatedMessageType"] = 2000;
                    break;
                case "system": data["itemType"] = 1; break;
                case "attachment": data["text"] = "\uFFFC"; break;
                case "update": node["type"] = "updated-message"; break;
            }
        });
        (await adapter.HandleWebhookAsync(payload, CancellationToken.None)).ShouldBe(BlueBubblesWebhookResult.Ignored);
        dispatcher.Messages.ShouldBeEmpty();
        await adapter.StopAsync();
    }

    [Fact]
    public async Task Webhook_ThreadedTextReply_IsNotMistakenForReaction()
    {
        using var adapter = Create();
        var dispatcher = new RecordingDispatcher();
        await adapter.StartAsync(dispatcher);
        var payload = Event(node =>
        {
            var data = node["data"].ShouldBeOfType<JsonObject>();
            data["associatedMessageGuid"] = "earlier-message";
            data["associatedMessageType"] = 0;
            data["threadOriginatorGuid"] = "earlier-message";
        });
        (await adapter.HandleWebhookAsync(payload, CancellationToken.None)).ShouldBe(BlueBubblesWebhookResult.Accepted);
        dispatcher.Messages.ShouldHaveSingleItem().Content.ShouldBe("Hello");
        await adapter.StopAsync();
    }

    [Theory]
    [InlineData("love")]
    [InlineData("-love")]
    public async Task Webhook_StringValuedTapback_DoesNotStartAgent(string association)
    {
        using var adapter = Create();
        var dispatcher = new RecordingDispatcher();
        await adapter.StartAsync(dispatcher);
        var payload = Event(node =>
        {
            var data = node["data"].ShouldBeOfType<JsonObject>();
            data["associatedMessageGuid"] = "p:0/earlier-message";
            data["associatedMessageType"] = association;
            data["text"] = "Loved \u201cHello\u201d";
        });
        (await adapter.HandleWebhookAsync(payload, CancellationToken.None)).ShouldBe(BlueBubblesWebhookResult.Ignored);
        dispatcher.Messages.ShouldBeEmpty();
        await adapter.StopAsync();
    }

    [Fact]
    public async Task Webhook_StringZeroAssociation_IsThreadedReply()
    {
        using var adapter = Create();
        var dispatcher = new RecordingDispatcher();
        await adapter.StartAsync(dispatcher);
        var payload = Event(node =>
        {
            var data = node["data"].ShouldBeOfType<JsonObject>();
            data["associatedMessageGuid"] = "earlier-message";
            data["associatedMessageType"] = "0";
            data["threadOriginatorGuid"] = "earlier-message";
        });
        (await adapter.HandleWebhookAsync(payload, CancellationToken.None)).ShouldBe(BlueBubblesWebhookResult.Accepted);
        dispatcher.Messages.ShouldHaveSingleItem();
        await adapter.StopAsync();
    }

    [Fact]
    public async Task Webhook_RequestAbort_DoesNotCancelTurnOrForgetMessage()
    {
        using var adapter = Create();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new RecordingDispatcher
        {
            BeforeDispatch = async () =>
            {
                entered.SetResult();
                await release.Task;
            }
        };
        await adapter.StartAsync(dispatcher);
        using var request = new CancellationTokenSource();
        var first = adapter.HandleWebhookAsync(Event(), request.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await request.CancelAsync();
        try
        {
            (await adapter.HandleWebhookAsync(Event(), CancellationToken.None)).ShouldBe(BlueBubblesWebhookResult.Unavailable);
        }
        finally
        {
            release.SetResult();
        }
        (await first).ShouldBe(BlueBubblesWebhookResult.Accepted);
        dispatcher.Messages.ShouldHaveSingleItem();
        dispatcher.LastToken.IsCancellationRequested.ShouldBeFalse();
        (await adapter.HandleWebhookAsync(Event(), CancellationToken.None)).ShouldBe(BlueBubblesWebhookResult.Ignored);
        await adapter.StopAsync();
    }

    [Theory]
    [InlineData("sender")]
    [InlineData("chat")]
    public async Task Webhook_BlockedIdentity_IsForbidden(string kind)
    {
        var options = Options();
        if (kind == "sender") options.AllowedSenders = ["+15555550999"];
        else options.AllowedChatGuids = ["iMessage;-;other"];
        var adapter = Create(options);
        var dispatcher = new RecordingDispatcher();
        await adapter.StartAsync(dispatcher);
        (await adapter.HandleWebhookAsync(Event(), CancellationToken.None)).ShouldBe(BlueBubblesWebhookResult.Forbidden);
        dispatcher.Messages.ShouldBeEmpty();
        await adapter.StopAsync();
    }

    [Fact]
    public async Task Webhook_Duplicate_DispatchesOnce()
    {
        var adapter = Create();
        var dispatcher = new RecordingDispatcher();
        await adapter.StartAsync(dispatcher);
        await adapter.HandleWebhookAsync(Event(), CancellationToken.None);
        (await adapter.HandleWebhookAsync(Event(), CancellationToken.None)).ShouldBe(BlueBubblesWebhookResult.Ignored);
        dispatcher.Messages.Count.ShouldBe(1);
        await adapter.StopAsync();
    }

    [Fact]
    public async Task Webhook_DispatchFailure_DoesNotRememberAsDelivered()
    {
        var adapter = Create();
        var dispatcher = new RecordingDispatcher { FailNext = true };
        await adapter.StartAsync(dispatcher);
        await Should.ThrowAsync<InvalidOperationException>(() => adapter.HandleWebhookAsync(Event(), CancellationToken.None));
        (await adapter.HandleWebhookAsync(Event(), CancellationToken.None)).ShouldBe(BlueBubblesWebhookResult.Accepted);
        dispatcher.Messages.Count.ShouldBe(1);
        await adapter.StopAsync();
    }

    [Fact]
    public async Task Webhook_ConcurrentDuplicate_DoesNotAcknowledgeBeforeDispatchCompletes()
    {
        using var adapter = Create();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new RecordingDispatcher
        {
            BeforeDispatch = async () =>
            {
                entered.SetResult();
                await release.Task;
            }
        };
        await adapter.StartAsync(dispatcher);
        var first = adapter.HandleWebhookAsync(Event(), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            (await adapter.HandleWebhookAsync(Event(), CancellationToken.None)).ShouldBe(BlueBubblesWebhookResult.Unavailable);
            dispatcher.Messages.ShouldBeEmpty();
        }
        finally
        {
            release.SetResult();
        }
        (await first).ShouldBe(BlueBubblesWebhookResult.Accepted);
        dispatcher.Messages.ShouldHaveSingleItem();
        await adapter.StopAsync();
    }

    [Theory]
    [InlineData("guid")]
    [InlineData("handle")]
    [InlineData("chats")]
    [InlineData("isFromMe")]
    [InlineData("dateCreated")]
    public async Task Webhook_MissingRequiredField_IsInvalid(string field)
    {
        var adapter = Create();
        await adapter.StartAsync(new RecordingDispatcher());
        (await adapter.HandleWebhookAsync(Event(n => n["data"].ShouldBeOfType<JsonObject>().Remove(field)), CancellationToken.None))
            .ShouldBe(BlueBubblesWebhookResult.Invalid);
        await adapter.StopAsync();
    }

    [Fact]
    public async Task Webhook_Stopped_IsUnavailable()
    {
        (await Create().HandleWebhookAsync(Event(), CancellationToken.None)).ShouldBe(BlueBubblesWebhookResult.Unavailable);
    }

    [Fact]
    public async Task Endpoint_InvalidSecret_RejectsBeforeReadingBody()
    {
        var adapter = Create();
        var services = new ServiceCollection().AddSingleton<IChannelAdapter>(adapter).BuildServiceProvider();
        await using var provider = services;
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?token=wrong");
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("not JSON"));
        var result = await BlueBubblesWebhookEndpointContributor.HandleAsync(context.Request, provider, CancellationToken.None);
        result.ShouldBeAssignableTo<IStatusCodeHttpResult>().StatusCode.ShouldBe(403);
        context.Request.Body.Position.ShouldBe(0);
    }

    [Theory]
    [InlineData("malformed", 400)]
    [InlineData("valid", 200)]
    [InlineData("oversized", 413)]
    public async Task Endpoint_AuthenticatedRequest_ReturnsExpectedStatus(string kind, int status)
    {
        var adapter = Create();
        await adapter.StartAsync(new RecordingDispatcher());
        await using var services = new ServiceCollection().AddSingleton<IChannelAdapter>(adapter).BuildServiceProvider();
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?token=" + Secret);
        var body = kind == "malformed" ? "{" : kind == "oversized" ? new string(' ', 65537) : Payload;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var result = await BlueBubblesWebhookEndpointContributor.HandleAsync(context.Request, services, CancellationToken.None);
        result.ShouldBeAssignableTo<IStatusCodeHttpResult>().StatusCode.ShouldBe(status);
        await adapter.StopAsync();
    }

    [Fact]
    public async Task Send_Reply_UsesBlueBubblesTextContract()
    {
        var handler = new RecordingHandler();
        var adapter = Create(handler: handler);
        await adapter.SendAsync(new OutboundMessage
        {
            ChannelType = ChannelKey.From("bluebubbles"), ChannelAddress = ChannelAddress.From(Chat), Content = "Reply"
        });
        handler.Uri.ShouldNotBeNull().AbsolutePath.ShouldBe("/api/v1/message/text");
        handler.Uri.Query.ShouldBe("?password=test%20%26password%3F");
        var body = handler.Body.ShouldNotBeNull();
        body.GetProperty("chatGuid").GetString().ShouldBe(Chat);
        body.GetProperty("message").GetString().ShouldBe("Reply");
        body.GetProperty("method").GetString().ShouldBe("apple-script");
        Guid.TryParse(body.GetProperty("tempGuid").GetString(), out _).ShouldBeTrue();
    }

    [Theory]
    [InlineData(401, 401)]
    [InlineData(500, 500)]
    [InlineData(200, 500)]
    public async Task Send_ApiFailure_IsNotReportedAsSuccess(int httpStatus, int apiStatus)
    {
        var handler = new RecordingHandler { Status = (HttpStatusCode)httpStatus, ApiStatus = apiStatus };
        var adapter = Create(handler: handler);
        await Should.ThrowAsync<HttpRequestException>(() => adapter.SendAsync(new OutboundMessage
        {
            ChannelType = ChannelKey.From("bluebubbles"), ChannelAddress = ChannelAddress.From(Chat), Content = "Reply"
        }));
    }

    [Fact]
    public async Task Send_DisallowedChat_IsRejectedBeforeApiCall()
    {
        var handler = new RecordingHandler();
        await Should.ThrowAsync<InvalidOperationException>(() => Create(handler: handler).SendAsync(new OutboundMessage
        {
            ChannelType = ChannelKey.From("bluebubbles"), ChannelAddress = ChannelAddress.From("iMessage;-;unknown"), Content = "Reply"
        }));
        handler.Uri.ShouldBeNull();
    }

    [Fact]
    public async Task Send_OversizedResponse_IsRejectedWithoutReadingUnboundedContent()
    {
        var handler = new RecordingHandler { ResponseBody = new string('x', 65537) };
        using var adapter = Create(handler: handler);
        await Should.ThrowAsync<HttpRequestException>(() => adapter.SendAsync(new OutboundMessage
        {
            ChannelType = ChannelKey.From("bluebubbles"),
            ChannelAddress = ChannelAddress.From(Chat),
            Content = "Reply"
        }));
    }

    [Fact]
    public async Task ConversationEvent_PersistedAssistantText_ProjectsToBoundChat()
    {
        var handler = new RecordingHandler();
        using var adapter = Create(handler: handler);
        await adapter.StartAsync(new RecordingDispatcher());
        await adapter.OnConversationEventAsync(PersistedEvent());
        handler.Body.ShouldNotBeNull().GetProperty("message").GetString().ShouldBe("Persisted reply");
        await adapter.StopAsync();
    }

    [Theory]
    [InlineData("muted")]
    [InlineData("other-channel")]
    [InlineData("origin")]
    [InlineData("user")]
    [InlineData("unbound")]
    public async Task ConversationEvent_UnrelatedOrOrigin_DoesNotSend(string kind)
    {
        var handler = new RecordingHandler();
        using var adapter = Create(handler: handler);
        await adapter.StartAsync(new RecordingDispatcher());
        var evt = PersistedEvent();
        evt = kind switch
        {
            "muted" => evt with { Bindings = [EventBinding() with { Mode = BindingMode.Muted }] },
            "other-channel" => evt with { Bindings = [EventBinding() with { ChannelType = ChannelKey.From("telegram") }] },
            "origin" => evt with { Origin = new ConversationEventOrigin(EventBinding().BindingId, null, null) },
            "user" => evt with { Item = new SessionEntry { Role = MessageRole.User, Content = "Private user text" } },
            _ => evt with { Bindings = [] }
        };
        await adapter.OnConversationEventAsync(evt);
        handler.Uri.ShouldBeNull();
        await adapter.StopAsync();
    }

    [Fact]
    public async Task ConversationEvent_Checkpoint_IsLeftToGatewayTextFallback()
    {
        // GatewayHost already sends a text ask_user prompt to every non-stream-event binding;
        // projecting the checkpoint here as well would ask the same question twice.
        var handler = new RecordingHandler();
        using var adapter = Create(handler: handler);
        await adapter.StartAsync(new RecordingDispatcher());
        var request = new AskUserRequest
        {
            RequestId = "prompt-1",
            AgentId = AgentId.From("assistant"),
            ConversationId = ConversationId.From("conversation-1"),
            SessionId = SessionId.From("session-1"),
            Prompt = "Which option?",
            InputType = AskUserInputType.SingleChoice,
            Choices = [new AskUserChoice { Value = "yes", Label = "Yes" }, new AskUserChoice { Value = "no", Label = "No" }]
        };
        await adapter.OnConversationEventAsync(new ConversationAgentEvent
        {
            AgentId = request.AgentId,
            ConversationId = request.ConversationId,
            SessionId = request.SessionId,
            Bindings = [EventBinding()],
            StreamEvent = new AgentStreamEvent
            {
                Type = AgentStreamEventType.UserInputRequired,
                UserInputRequest = request
            }
        });
        handler.Uri.ShouldBeNull();
        await adapter.StopAsync();
    }

    [Fact]
    public async Task ConversationEvent_ExecutionError_ProjectsToBoundChat()
    {
        var handler = new RecordingHandler();
        using var adapter = Create(handler: handler);
        await adapter.StartAsync(new RecordingDispatcher());
        await adapter.OnConversationEventAsync(new ConversationAgentEvent
        {
            AgentId = AgentId.From("assistant"),
            ConversationId = ConversationId.From("conversation-1"),
            SessionId = SessionId.From("session-1"),
            Origin = new ConversationEventOrigin(EventBinding().BindingId, null, null),
            Bindings = [EventBinding()],
            StreamEvent = new AgentStreamEvent
            {
                Type = AgentStreamEventType.Error,
                ErrorMessage = "Error: provider unavailable"
            }
        });
        handler.Body.ShouldNotBeNull().GetProperty("message").GetString().ShouldBe("Error: provider unavailable");
        await adapter.StopAsync();
    }

    [Theory]
    [InlineData("NO_REPLY")]
    [InlineData("  NO_REPLY\n")]
    public async Task Send_NoReplySentinel_IsSilent(string content)
    {
        var handler = new RecordingHandler();
        using var adapter = Create(handler: handler);
        await adapter.StartAsync(new RecordingDispatcher());
        await adapter.SendAsync(new OutboundMessage
        {
            ChannelType = ChannelKey.From("bluebubbles"),
            ChannelAddress = ChannelAddress.From(Chat),
            Content = content
        });
        handler.Uri.ShouldBeNull();
        await adapter.StopAsync();
    }

    private static ConversationBindingSnapshot EventBinding() => new(
        BindingId.From("binding-1"), ChannelKey.From("bluebubbles"), null,
        ChannelAddress.From(Chat), BindingMode.Interactive, ThreadingMode.Single);

    private static ConversationSessionItemPersistedEvent PersistedEvent() => new()
    {
        AgentId = AgentId.From("assistant"),
        ConversationId = ConversationId.From("conversation-1"),
        SessionId = SessionId.From("session-1"),
        Bindings = [EventBinding()],
        Item = new SessionEntry { Role = MessageRole.Assistant, Content = "Persisted reply" }
    };

    [Theory]
    [InlineData("url")]
    [InlineData("password")]
    [InlineData("secret")]
    [InlineData("chats")]
    [InlineData("senders")]
    public async Task Start_MissingConfiguration_FailsClosed(string field)
    {
        var options = Options();
        switch (field)
        {
            case "url": options.ServerUrl = "file:///mac"; break;
            case "password": options.Password = ""; break;
            case "secret": options.WebhookSecret = "short"; break;
            case "chats": options.AllowedChatGuids = []; break;
            case "senders": options.AllowedSenders = []; break;
        }
        await Should.ThrowAsync<OptionsValidationException>(() => Create(options).StartAsync(new RecordingDispatcher()));
    }

    [Fact]
    public async Task DynamicExtension_CentralConfiguration_BindsWithoutJsonProjection()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["gateway:extensions:botnexus-bluebubbles:serverUrl"] = "https://mac.example.test",
            ["gateway:extensions:botnexus-bluebubbles:password"] = "test-only",
            ["gateway:extensions:botnexus-bluebubbles:webhookSecret"] = Secret,
            ["gateway:extensions:botnexus-bluebubbles:agentId"] = "assistant",
            ["gateway:extensions:botnexus-bluebubbles:allowedChatGuids:0"] = Chat,
            ["gateway:extensions:botnexus-bluebubbles:allowedSenders:0"] = Sender
        }).Build();
        var adapter = Create(new BlueBubblesChannelOptions(), configuration: configuration);
        var dispatcher = new RecordingDispatcher();
        await adapter.StartAsync(dispatcher);
        await adapter.HandleWebhookAsync(Event(), CancellationToken.None);
        dispatcher.Messages.Count.ShouldBe(1);
        await adapter.StopAsync();
    }

    [Fact]
    public async Task DynamicExtension_ShorterAuthoritativeAllowList_DoesNotInheritStaleEntries()
    {
        const string RemovedSender = "+15555550199";
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["gateway:extensions:botnexus-bluebubbles:allowedChatGuids:0"] = Chat,
                ["gateway:extensions:botnexus-bluebubbles:allowedChatGuids:1"] = "iMessage;-;removed",
                ["gateway:extensions:botnexus-bluebubbles:allowedSenders:0"] = Sender,
                ["gateway:extensions:botnexus-bluebubbles:allowedSenders:1"] = RemovedSender
            })
            .AddInMemoryCollection(CentralSettings())
            .Build();
        using var adapter = Create(new BlueBubblesChannelOptions(), configuration: configuration);
        var dispatcher = new RecordingDispatcher();
        await adapter.StartAsync(dispatcher);
        var fromRemoved = Event(node => node["data"].ShouldBeOfType<JsonObject>()["handle"] = new JsonObject { ["address"] = RemovedSender });
        (await adapter.HandleWebhookAsync(fromRemoved, CancellationToken.None)).ShouldBe(BlueBubblesWebhookResult.Forbidden);
        await Should.ThrowAsync<InvalidOperationException>(() => adapter.SendAsync(new OutboundMessage
        {
            ChannelType = ChannelKey.From("bluebubbles"),
            ChannelAddress = ChannelAddress.From("iMessage;-;removed"),
            Content = "Hello"
        }));
        dispatcher.Messages.ShouldBeEmpty();
        await adapter.StopAsync();
    }

    [Fact]
    public async Task DynamicExtension_EmptyAuthoritativeAllowList_FailsClosed()
    {
        var authoritative = CentralSettings();
        authoritative.Remove("gateway:extensions:botnexus-bluebubbles:allowedSenders:0");
        authoritative["gateway:extensions:botnexus-bluebubbles:allowedSenders"] = null;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["gateway:extensions:botnexus-bluebubbles:allowedSenders:0"] = Sender
            })
            .AddInMemoryCollection(authoritative)
            .Build();
        using var adapter = Create(new BlueBubblesChannelOptions(), configuration: configuration);
        await Should.ThrowAsync<OptionsValidationException>(() => adapter.StartAsync(new RecordingDispatcher()));
    }

    private static Dictionary<string, string?> CentralSettings() => new()
    {
        ["gateway:extensions:botnexus-bluebubbles:serverUrl"] = "https://mac.example.test",
        ["gateway:extensions:botnexus-bluebubbles:password"] = "test-only",
        ["gateway:extensions:botnexus-bluebubbles:webhookSecret"] = Secret,
        ["gateway:extensions:botnexus-bluebubbles:agentId"] = "assistant",
        ["gateway:extensions:botnexus-bluebubbles:allowedChatGuids:0"] = Chat,
        ["gateway:extensions:botnexus-bluebubbles:allowedSenders:0"] = Sender
    };

    private sealed class RecordingDispatcher : IChannelDispatcher
    {
        public List<InboundMessage> Messages { get; } = [];
        public bool FailNext { get; set; }
        public Func<Task>? BeforeDispatch { get; init; }
        public CancellationToken LastToken { get; private set; }
        public async Task DispatchAsync(InboundMessage message, CancellationToken cancellationToken = default)
        {
            LastToken = cancellationToken;
            if (BeforeDispatch is { } before)
                await before();
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("test dispatch failure");
            }
            Messages.Add(message);
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Uri? Uri { get; private set; }
        public JsonElement? Body { get; private set; }
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public int ApiStatus { get; init; } = 200;
        public string? ResponseBody { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            var content = request.Content.ShouldNotBeNull();
            Body = JsonSerializer.Deserialize<JsonElement>(await content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(Status)
            {
                Content = new StringContent(ResponseBody ?? JsonSerializer.Serialize(new { status = ApiStatus, data = new { guid = "sent-1" } }), Encoding.UTF8, "application/json")
            };
        }
    }
}
