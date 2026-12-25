using System.Collections.Immutable;
using BotNexus.Extensions.Channels.SignalR;
using BotNexus.Gateway.Abstractions.Events;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Activity;
using BotNexus.Domain.Primitives;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace BotNexus.Gateway.Tests;

public sealed class SignalRChannelAdapterTests
{
    [Fact]
    public async Task GatewayHost_ColdResumeFailure_DeliversTerminalErrorToExistingConversation()
    {
        var received = new List<AgentStreamEvent>();
        var client = new Mock<IGatewayHubClient>(MockBehavior.Strict);
        client.Setup(value => value.Error(It.IsAny<AgentStreamEvent>()))
            .Callback<AgentStreamEvent>(received.Add).Returns(Task.CompletedTask);
        var clients = new Mock<IHubClients<IGatewayHubClient>>(MockBehavior.Strict);
        clients.Setup(value => value.Group("conversation:existing-conversation")).Returns(client.Object);
        var context = new Mock<IHubContext<GatewayHub, IGatewayHubClient>>();
        context.SetupGet(value => value.Clients).Returns(clients.Object);
        var adapter = new SignalRChannelAdapter(NullLogger<SignalRChannelAdapter>.Instance, context.Object);
        var manager = new Mock<BotNexus.Gateway.Abstractions.Channels.IChannelManager>();
        manager.SetupGet(value => value.Adapters).Returns([adapter]);
        manager.Setup(value => value.Get(ChannelKey.From("signalr"), It.IsAny<string?>())).Returns(adapter);
        var router = new Mock<BotNexus.Gateway.Abstractions.Routing.IMessageRouter>();
        router.Setup(value => value.ResolveAsync(It.IsAny<InboundMessage>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["agent-a"]);
        var sessions = new BotNexus.Gateway.Sessions.InMemorySessionStore();
        var session = await sessions.GetOrCreateAsync(SessionId.From("existing-session"), AgentId.From("agent-a"));
        session.ConversationId = ConversationId.From("existing-conversation");
        var supervisor = new Mock<BotNexus.Gateway.Abstractions.Agents.IAgentSupervisor>();
        supervisor.Setup(value => value.GetOrCreateAsync(session.AgentId, session.SessionId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Retained tool evidence contains an unfinished or orphaned call."));
        var activity = new Mock<IActivityBroadcaster>();
        activity.Setup(value => value.PublishAsync(It.IsAny<GatewayActivity>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);
        await using var host = new BotNexus.Gateway.GatewayHost(
            supervisor.Object, router.Object, sessions, activity.Object,
            manager.Object, Mock.Of<BotNexus.Gateway.Abstractions.Sessions.ISessionCompactor>(),
            new TestOptionsMonitor<BotNexus.Gateway.Abstractions.Sessions.CompactionOptions>(
                new BotNexus.Gateway.Abstractions.Sessions.CompactionOptions()),
            NullLogger<BotNexus.Gateway.GatewayHost>.Instance);
        var message = new InboundMessage
        {
            ChannelType = ChannelKey.From("signalr"), ChannelAddress = ChannelAddress.From("connection-id"),
            SenderId = "sender-1", Sender = BotNexus.Domain.World.CitizenId.Of(UserId.From("sender-1")),
            Content = "Continue.", RoutingHints = InboundMessageRoutingHints.LiftFromStrings(null, session.SessionId.Value, null),
            ChannelRequestId = "request-id"
        };

        await host.ProcessAsync(message, CancellationToken.None);

        var error = received.ShouldHaveSingleItem();
        error.Type.ShouldBe(AgentStreamEventType.Error);
        error.AgentId.ShouldBe(session.AgentId);
        error.SessionId.ShouldBe(session.SessionId);
        error.ConversationId.ShouldBe(session.ConversationId);
        error.ErrorMessage.ShouldNotBeNull().ShouldContain("Retained tool evidence");
        clients.Verify(value => value.Group("conversation:existing-conversation"), Times.Once);
        client.Verify(value => value.Error(It.IsAny<AgentStreamEvent>()), Times.Once);
        client.VerifyNoOtherCalls();
        session.History.ShouldContain(entry => entry.Role == MessageRole.User && entry.Content == "Continue.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("different-session")]
    public async Task Post_ProcessingFailure_ConcreteAdapterTargetsRequestedConversation(string? sessionId)
    {
        var clientProxy = new Mock<IGatewayHubClient>(MockBehavior.Strict);
        clientProxy.Setup(proxy => proxy.ContentDelta(It.IsAny<object>())).Returns(Task.CompletedTask);
        var clients = new Mock<IHubClients<IGatewayHubClient>>(MockBehavior.Strict);
        clients.Setup(value => value.Group("conversation:failed-conversation")).Returns(clientProxy.Object);
        var hubContext = new Mock<IHubContext<GatewayHub, IGatewayHubClient>>();
        hubContext.SetupGet(value => value.Clients).Returns(clients.Object);
        var adapter = new SignalRChannelAdapter(NullLogger<SignalRChannelAdapter>.Instance, hubContext.Object);
        var manager = new Mock<BotNexus.Gateway.Abstractions.Channels.IChannelManager>();
        manager.Setup(value => value.Get(ChannelKey.From("signalr"))).Returns(adapter);
        var processor = new Mock<BotNexus.Gateway.Dispatching.IInboundMessageProcessor>();
        processor.Setup(value => value.ProcessAsync(It.IsAny<InboundMessage>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("private persistence failure"));
        var message = new InboundMessage
        {
            ChannelType = ChannelKey.From("signalr"),
            ChannelAddress = ChannelAddress.From("different-connection"),
            SenderId = "sender-1",
            Sender = BotNexus.Domain.World.CitizenId.Of(UserId.From("sender-1")),
            Content = "hello",
            RoutingHints = InboundMessageRoutingHints.LiftFromStrings(null, sessionId, "failed-conversation"),
            ChannelRequestId = "different-request"
        };
        var orchestrator = new BotNexus.Gateway.Dispatching.DefaultInboundMessageOrchestrator(
            processor.Object,
            NullLogger<BotNexus.Gateway.Dispatching.DefaultInboundMessageOrchestrator>.Instance,
            manager.Object);

        orchestrator.Post(message).ShouldBeTrue();
        await orchestrator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        clients.Verify(value => value.Group("conversation:failed-conversation"), Times.Once);
        clientProxy.Verify(proxy => proxy.ContentDelta(It.Is<object>(arg =>
            arg is ContentDeltaPayload &&
            ((ContentDeltaPayload)arg).ConversationId == "failed-conversation" &&
            ((ContentDeltaPayload)arg).ContentDelta ==
                "Your message could not be processed because an internal error occurred.")), Times.Once);
        clients.VerifyNoOtherCalls();
        processor.Verify(value => value.ProcessAsync(message, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SendStreamEventAsync_RoutesByConversationGroup_AndSurfacesSessionOnPayload()
    {
        // After #682, SignalRChannelAdapter routes to "conversation:{id}" groups so the
        // subscription survives session compaction. The session id still appears on the
        // payload for provenance.
        var clientProxy = new Mock<IGatewayHubClient>();
        clientProxy.Setup(proxy => proxy.ContentDelta(It.IsAny<object>()))
            .Returns(Task.CompletedTask);

        var clients = new Mock<IHubClients<IGatewayHubClient>>();
        clients.Setup(value => value.Group("conversation:conv-1")).Returns(clientProxy.Object);

        var hubContext = new Mock<IHubContext<GatewayHub, IGatewayHubClient>>();
        hubContext.SetupGet(value => value.Clients).Returns(clients.Object);

        var adapter = new SignalRChannelAdapter(NullLogger<SignalRChannelAdapter>.Instance, hubContext.Object);
        var streamEvent = new AgentStreamEvent { Type = AgentStreamEventType.ContentDelta, ContentDelta = "delta" };

        var target = new ChannelStreamTarget(
            ConversationId.From("conv-1"),
            SessionId.From("session-1"),
            ChannelAddress.From("addr-1"),
            null);
        await adapter.SendStreamEventAsync(target, streamEvent, CancellationToken.None);

        clients.Verify(value => value.Group("conversation:conv-1"), Times.Once);
        clientProxy.Verify(proxy => proxy.ContentDelta(
                It.Is<object>(arg =>
                    arg is AgentStreamEvent &&
                    ((AgentStreamEvent)arg).SessionId == SessionId.From("session-1") &&
                    ((AgentStreamEvent)arg).ConversationId == ConversationId.From("conv-1"))),
            Times.Once);
    }

    [Fact]
    public async Task OnConversationEventAsync_TwoBindingsForOneConversation_DeliversOnceToConversationGroup()
    {
        var clientProxy = new Mock<IGatewayHubClient>();
        clientProxy.Setup(proxy => proxy.ContentDelta(It.IsAny<object>()))
            .Returns(Task.CompletedTask);

        var clients = new Mock<IHubClients<IGatewayHubClient>>();
        clients.Setup(value => value.Group("conversation:conv-1")).Returns(clientProxy.Object);

        var hubContext = new Mock<IHubContext<GatewayHub, IGatewayHubClient>>();
        hubContext.SetupGet(value => value.Clients).Returns(clients.Object);

        var adapter = new SignalRChannelAdapter(NullLogger<SignalRChannelAdapter>.Instance, hubContext.Object);
        var conversationId = ConversationId.From("conv-1");
        var sessionId = SessionId.From("session-1");
        var streamEvent = new AgentStreamEvent
        {
            Type = AgentStreamEventType.ContentDelta,
            ContentDelta = "delta",
            ConversationId = conversationId,
            SessionId = sessionId,
            AgentId = AgentId.From("agent-1")
        };
        var conversationEvent = new ConversationAgentEvent
        {
            AgentId = AgentId.From("agent-1"),
            ConversationId = conversationId,
            SessionId = sessionId,
            Bindings = ImmutableArray.Create(
                new ConversationBindingSnapshot(
                    BindingId.From("binding-tab-1"),
                    ChannelKey.From("signalr"),
                    null,
                    ChannelAddress.From("connection-1"),
                    BindingMode.Interactive,
                    ThreadingMode.Single),
                new ConversationBindingSnapshot(
                    BindingId.From("binding-tab-2"),
                    ChannelKey.From("signalr"),
                    null,
                    ChannelAddress.From("connection-2"),
                    BindingMode.Interactive,
                    ThreadingMode.Single)),
            StreamEvent = streamEvent
        };

        await adapter.OnConversationEventAsync(conversationEvent);

        clients.Verify(value => value.Group("conversation:conv-1"), Times.Once);
        clientProxy.Verify(proxy => proxy.ContentDelta(It.IsAny<object>()), Times.Once);
    }

    [Fact]
    public async Task SendStreamEventAsync_UserInputRequired_InvokesDedicatedClientEvent()
    {
        var clientProxy = new Mock<IGatewayHubClient>();
        clientProxy.Setup(proxy => proxy.UserInputRequired(It.IsAny<AgentStreamEvent>()))
            .Returns(Task.CompletedTask);

        var clients = new Mock<IHubClients<IGatewayHubClient>>();
        clients.Setup(value => value.Group("conversation:conv-2")).Returns(clientProxy.Object);

        var hubContext = new Mock<IHubContext<GatewayHub, IGatewayHubClient>>();
        hubContext.SetupGet(value => value.Clients).Returns(clients.Object);

        var adapter = new SignalRChannelAdapter(NullLogger<SignalRChannelAdapter>.Instance, hubContext.Object);
        var streamEvent = new AgentStreamEvent
        {
            Type = AgentStreamEventType.UserInputRequired,
            UserInputRequest = new AskUserRequest
            {
                RequestId = "request-1",
                AgentId = AgentId.From("agent-a"),
                SessionId = SessionId.From("session-2"),
                ConversationId = ConversationId.From("conv-2"),
                Prompt = "Pick one"
            }
        };

        var target = new ChannelStreamTarget(
            ConversationId.From("conv-2"),
            SessionId.From("session-2"),
            ChannelAddress.From("addr-2"),
            null);
        await adapter.SendStreamEventAsync(target, streamEvent, CancellationToken.None);

        clientProxy.Verify(proxy => proxy.UserInputRequired(
                It.Is<AgentStreamEvent>(evt => evt.Type == AgentStreamEventType.UserInputRequired)),
            Times.Once);
    }

    [Fact]
    public async Task SendStreamEventAsync_TurnEnd_RoutesToConversationGroupAndCallsTurnEnd()
    {
        // #668: TurnEnd must be forwarded to the SignalR group so the portal clears
        // IsStreaming on tool-only turns that produce no MessageEnd.
        var clientProxy = new Mock<IGatewayHubClient>();
        clientProxy.Setup(proxy => proxy.TurnEnd(It.IsAny<AgentStreamEvent>()))
            .Returns(Task.CompletedTask);

        var clients = new Mock<IHubClients<IGatewayHubClient>>();
        clients.Setup(value => value.Group("conversation:conv-2")).Returns(clientProxy.Object);

        var hubContext = new Mock<IHubContext<GatewayHub, IGatewayHubClient>>();
        hubContext.SetupGet(value => value.Clients).Returns(clients.Object);

        var adapter = new SignalRChannelAdapter(NullLogger<SignalRChannelAdapter>.Instance, hubContext.Object);
        var target = new ChannelStreamTarget(
            ConversationId.From("conv-2"),
            SessionId.From("sess-2"),
            ChannelAddress.From("addr-2"),
            null);

        var streamEvent = new AgentStreamEvent { Type = AgentStreamEventType.TurnEnd };
        await adapter.SendStreamEventAsync(target, streamEvent);

        // TurnEnd must route to the conversation group and call TurnEnd on the client.
        clientProxy.Verify(proxy => proxy.TurnEnd(It.Is<AgentStreamEvent>(evt =>
            evt.Type == AgentStreamEventType.TurnEnd &&
            evt.ConversationId == ConversationId.From("conv-2") &&
            evt.SessionId == SessionId.From("sess-2"))), Times.Once);
    }

    [Fact]
    public async Task SendStreamEventAsync_RunStarted_RoutesToConversationGroupAndCallsRunStarted()
    {
        // RunStarted brackets the whole loop; it must reach the portal so steer/follow-up/stop
        // controls show for the entire run, not just while a single step is active.
        var clientProxy = new Mock<IGatewayHubClient>();
        clientProxy.Setup(proxy => proxy.RunStarted(It.IsAny<AgentStreamEvent>()))
            .Returns(Task.CompletedTask);

        var clients = new Mock<IHubClients<IGatewayHubClient>>();
        clients.Setup(value => value.Group("conversation:conv-3")).Returns(clientProxy.Object);

        var hubContext = new Mock<IHubContext<GatewayHub, IGatewayHubClient>>();
        hubContext.SetupGet(value => value.Clients).Returns(clients.Object);

        var adapter = new SignalRChannelAdapter(NullLogger<SignalRChannelAdapter>.Instance, hubContext.Object);
        var target = new ChannelStreamTarget(
            ConversationId.From("conv-3"),
            SessionId.From("sess-3"),
            ChannelAddress.From("addr-3"),
            null);

        var streamEvent = new AgentStreamEvent { Type = AgentStreamEventType.RunStarted };
        await adapter.SendStreamEventAsync(target, streamEvent);

        clientProxy.Verify(proxy => proxy.RunStarted(It.Is<AgentStreamEvent>(evt =>
            evt.Type == AgentStreamEventType.RunStarted &&
            evt.ConversationId == ConversationId.From("conv-3") &&
            evt.SessionId == SessionId.From("sess-3"))), Times.Once);
    }

    [Fact]
    public async Task SendStreamEventAsync_RunEnded_RoutesToConversationGroupAndCallsRunEnded()
    {
        // RunEnded is the authoritative idle signal; it must reach the portal so the controls
        // collapse back to Send only once the entire loop has settled.
        var clientProxy = new Mock<IGatewayHubClient>();
        clientProxy.Setup(proxy => proxy.RunEnded(It.IsAny<AgentStreamEvent>()))
            .Returns(Task.CompletedTask);

        var clients = new Mock<IHubClients<IGatewayHubClient>>();
        clients.Setup(value => value.Group("conversation:conv-4")).Returns(clientProxy.Object);

        var hubContext = new Mock<IHubContext<GatewayHub, IGatewayHubClient>>();
        hubContext.SetupGet(value => value.Clients).Returns(clients.Object);

        var adapter = new SignalRChannelAdapter(NullLogger<SignalRChannelAdapter>.Instance, hubContext.Object);
        var target = new ChannelStreamTarget(
            ConversationId.From("conv-4"),
            SessionId.From("sess-4"),
            ChannelAddress.From("addr-4"),
            null);

        var streamEvent = new AgentStreamEvent { Type = AgentStreamEventType.RunEnded };
        await adapter.SendStreamEventAsync(target, streamEvent);

        clientProxy.Verify(proxy => proxy.RunEnded(It.Is<AgentStreamEvent>(evt =>
            evt.Type == AgentStreamEventType.RunEnded &&
            evt.ConversationId == ConversationId.From("conv-4") &&
            evt.SessionId == SessionId.From("sess-4"))), Times.Once);
    }

    // #1651 (post-as-assistant Step 3/3): the non-streaming SendAsync fan-out previously
    // produced a ContentDeltaPayload that dropped the role entirely, so the client could only
    // ever render the post as an assistant bubble. The stamped role now rides on
    // OutboundMessage.SpeakAs and must be carried through onto the wire payload so the live
    // fan-out reflects the correct role for both the assistant and user cases.
    [Fact]
    public async Task SendAsync_CarriesSpeakAsRoleOntoContentDeltaPayload()
    {
        var clientProxy = new Mock<IGatewayHubClient>();
        clientProxy.Setup(proxy => proxy.ContentDelta(It.IsAny<object>()))
            .Returns(Task.CompletedTask);

        var clients = new Mock<IHubClients<IGatewayHubClient>>();
        clients.Setup(value => value.Group("conversation:conv-5")).Returns(clientProxy.Object);

        var hubContext = new Mock<IHubContext<GatewayHub, IGatewayHubClient>>();
        hubContext.SetupGet(value => value.Clients).Returns(clients.Object);

        var adapter = new SignalRChannelAdapter(NullLogger<SignalRChannelAdapter>.Instance, hubContext.Object);

        await adapter.SendAsync(new OutboundMessage
        {
            ChannelType = ChannelKey.From("signalr"),
            ChannelAddress = ChannelAddress.From("addr-5"),
            Content = "kicking off on behalf of the user",
            SessionId = "session-5",
            ConversationId = "conv-5",
            SpeakAs = MessageRole.User
        });

        clientProxy.Verify(proxy => proxy.ContentDelta(
                It.Is<object>(arg =>
                    arg is ContentDeltaPayload &&
                    ((ContentDeltaPayload)arg).Role == "user" &&
                    ((ContentDeltaPayload)arg).ConversationId == "conv-5")),
            Times.Once);
    }

    // #1651: no regression -- when the outbound post carries no SpeakAs override (the common
    // case: the agent's own reply / ordinary fan-out) the payload role is null so the client
    // falls back to its existing "Assistant" default.
    [Fact]
    public async Task SendAsync_LeavesRoleNull_WhenNoSpeakAsOverride()
    {
        var clientProxy = new Mock<IGatewayHubClient>();
        clientProxy.Setup(proxy => proxy.ContentDelta(It.IsAny<object>()))
            .Returns(Task.CompletedTask);

        var clients = new Mock<IHubClients<IGatewayHubClient>>();
        clients.Setup(value => value.Group("conversation:conv-6")).Returns(clientProxy.Object);

        var hubContext = new Mock<IHubContext<GatewayHub, IGatewayHubClient>>();
        hubContext.SetupGet(value => value.Clients).Returns(clients.Object);

        var adapter = new SignalRChannelAdapter(NullLogger<SignalRChannelAdapter>.Instance, hubContext.Object);

        await adapter.SendAsync(new OutboundMessage
        {
            ChannelType = ChannelKey.From("signalr"),
            ChannelAddress = ChannelAddress.From("addr-6"),
            Content = "an ordinary reply",
            SessionId = "session-6",
            ConversationId = "conv-6"
        });

        clientProxy.Verify(proxy => proxy.ContentDelta(
                It.Is<object>(arg =>
                    arg is ContentDeltaPayload &&
                    ((ContentDeltaPayload)arg).Role == null)),
            Times.Once);
    }

}
