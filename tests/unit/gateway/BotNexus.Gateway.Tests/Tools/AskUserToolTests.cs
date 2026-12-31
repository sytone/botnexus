using System.Text.Json;
using BotNexus.Agent.Core.Types;
using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Conversations;
using BotNexus.Gateway.Services;
using BotNexus.Gateway.Tools;
using NSubstitute;

namespace BotNexus.Gateway.Tests.Tools;

public sealed class AskUserToolTests
{
    [Fact]
    public async Task ExecuteAsync_AbandonedWhileCancellationCallbackBlocks_InvalidatesLiveWait()
    {
        using var scope = ToolExecutionScope.Begin();
        using var registry = new AskUserResponseRegistry();
        using var cancellation = new CancellationTokenSource();
        var store = Substitute.For<IConversationStore>();
        var persistence = new TaskCompletionSource<Conversation?>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.GetAsync(ConversationId.From("conversation-blocked-callback"), CancellationToken.None)
            .ReturnsForAnyArgs(persistence.Task);
        var tool = CreateTool(registry, "conversation-blocked-callback", store);
        var execution = tool.ExecuteAsync("ask", new Dictionary<string, object?> { ["prompt"] = "Proceed?" }, cancellation.Token);
        var conversationId = ConversationId.From("conversation-blocked-callback");
        registry.TryGetPendingRequestId(conversationId, out var requestId).ShouldBeTrue();
        using var releaseCallback = new ManualResetEventSlim();
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var blockingCallback = cancellation.Token.Register(() =>
        {
            callbackEntered.TrySetResult();
            releaseCallback.Wait();
        });
        var cleanup = cancellation.CancelAsync();
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            scope.Abandon();
            registry.TryComplete(conversationId, requestId, CreateResponse(requestId, "late answer")).ShouldBeFalse();
            releaseCallback.IsSet.ShouldBeFalse();
        }
        finally
        {
            releaseCallback.Set();
            await cleanup.WaitAsync(TimeSpan.FromSeconds(10));
            persistence.TrySetResult(null);
            await Should.ThrowAsync<OperationCanceledException>(() => execution);
        }
    }

    [Fact]
    public async Task ExecuteAsync_CancelledWhilePersisting_InvalidatesLiveWaitImmediately()
    {
        using var registry = new AskUserResponseRegistry();
        using var cancellation = new CancellationTokenSource();
        var store = Substitute.For<IConversationStore>();
        var persistence = new TaskCompletionSource<Conversation?>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.GetAsync(ConversationId.From("conversation-cancel"), CancellationToken.None)
            .ReturnsForAnyArgs(persistence.Task);
        var tool = CreateTool(registry, "conversation-cancel", store);
        var execution = tool.ExecuteAsync("ask", new Dictionary<string, object?> { ["prompt"] = "Proceed?" }, cancellation.Token);
        var conversationId = ConversationId.From("conversation-cancel");
        registry.TryGetPendingRequestId(conversationId, out var requestId).ShouldBeTrue();
        try
        {
            cancellation.Cancel();
            registry.TryComplete(conversationId, requestId, CreateResponse(requestId, "late answer")).ShouldBeFalse();
        }
        finally
        {
            persistence.TrySetResult(null);
            await Should.ThrowAsync<OperationCanceledException>(() => execution);
        }
    }

    [Fact]
    public async Task ExecuteAsync_EmitsUserInputRequiredEvent()
    {
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-1");
        var updates = new List<AgentToolResult>();
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Which environment should I deploy to?"
        });

        var executionTask = tool.ExecuteAsync("call-ask-user", arguments, onUpdate: updates.Add);
        var request = await WaitForRequestAsync(updates);
        registry.TryComplete(request.ConversationId, request.RequestId, CreateResponse(request.RequestId, freeFormText: "staging")).ShouldBeTrue();
        await executionTask;

        updates.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_BlocksUntilResponseReceived()
    {
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-1");
        var updates = new List<AgentToolResult>();
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "What name should I use?"
        });

        var executionTask = tool.ExecuteAsync("call-ask-user", arguments, onUpdate: updates.Add);
        var request = await WaitForRequestAsync(updates);
        executionTask.IsCompleted.ShouldBeFalse();
        registry.TryComplete(request.ConversationId, request.RequestId, CreateResponse(request.RequestId, freeFormText: "Hermes")).ShouldBeTrue();
        await executionTask;
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsUserFreeFormText()
    {
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-1");
        var updates = new List<AgentToolResult>();
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "What should the release be called?"
        });

        var executionTask = tool.ExecuteAsync("call-ask-user", arguments, onUpdate: updates.Add);
        var request = await WaitForRequestAsync(updates);
        registry.TryComplete(request.ConversationId, request.RequestId, CreateResponse(request.RequestId, freeFormText: "Project Hermes")).ShouldBeTrue();
        var result = await executionTask;

        ReadText(result).ShouldContain("Project Hermes");
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsSelectedValues()
    {
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-1");
        var updates = new List<AgentToolResult>();
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Select deployment targets",
            ["input_type"] = "multiple_choice",
            ["allow_multiple"] = true,
            ["choices"] = new[]
            {
                new Dictionary<string, object?> { ["value"] = "dev", ["label"] = "Development" },
                new Dictionary<string, object?> { ["value"] = "staging", ["label"] = "Staging" },
                new Dictionary<string, object?> { ["value"] = "prod", ["label"] = "Production" }
            }
        });

        var executionTask = tool.ExecuteAsync("call-ask-user", arguments, onUpdate: updates.Add);
        var request = await WaitForRequestAsync(updates);
        registry.TryComplete(
            request.ConversationId,
            request.RequestId,
            CreateResponse(request.RequestId, freeFormText: null, selectedValues: ["dev", "staging"])).ShouldBeTrue();

        var result = await executionTask;
        var resultText = ReadText(result);
        resultText.ShouldContain("dev");
        resultText.ShouldContain("staging");
    }

    [Fact]
    public async Task ExecuteAsync_OnTimeout_ReturnsTimeoutResult()
    {
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-1");
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Respond soon",
            ["timeout_seconds"] = 1
        });

        var result = await tool.ExecuteAsync("call-ask-user", arguments, onUpdate: _ => { });

        var json = JsonDocument.Parse(ReadText(result));
        json.RootElement.GetProperty("wasTimeout").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_OnCancel_ReturnsCancelledResult()
    {
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-1");
        var updates = new List<AgentToolResult>();
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Should I continue?"
        });

        var executionTask = tool.ExecuteAsync("call-ask-user", arguments, onUpdate: updates.Add);
        var request = await WaitForRequestAsync(updates);
        registry.Cancel(request.RequestId);
        var result = await executionTask;

        var json = JsonDocument.Parse(ReadText(result));
        json.RootElement.GetProperty("wasCancelled").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_WithChoices_IncludesChoicesInRequest()
    {
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-1");
        var updates = new List<AgentToolResult>();
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Choose a target environment",
            ["input_type"] = "single_choice",
            ["choices"] = new[]
            {
                new Dictionary<string, object?> { ["value"] = "dev", ["label"] = "Development" },
                new Dictionary<string, object?> { ["value"] = "prod", ["label"] = "Production" }
            }
        });

        var executionTask = tool.ExecuteAsync("call-ask-user", arguments, onUpdate: updates.Add);
        var request = await WaitForRequestAsync(updates);
        registry.TryComplete(request.ConversationId, request.RequestId, CreateResponse(request.RequestId, selectedValues: ["prod"], freeFormText: null)).ShouldBeTrue();
        await executionTask;

        request.Choices.ShouldNotBeNull();
        request.Choices.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ExecuteAsync_RequiresPrompt_ThrowsOnMissing()
    {
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-1");

        Func<Task> act = () => tool.PrepareArgumentsAsync(new Dictionary<string, object?>());

        await act.ShouldThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task ExecuteAsync_ResolvesConversationIdFromContext()
    {
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-from-context");
        var updates = new List<AgentToolResult>();
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Confirm context resolution"
        });

        var executionTask = tool.ExecuteAsync("call-ask-user", arguments, onUpdate: updates.Add);
        var request = await WaitForRequestAsync(updates);
        registry.TryComplete(request.ConversationId, request.RequestId, CreateResponse(request.RequestId, freeFormText: "ok")).ShouldBeTrue();
        await executionTask;

        request.ConversationId.ShouldBe(ConversationId.From("conversation-from-context"));
    }

    // ── ask_user durability (#1488): persist while pending, clear on resolve ──

    [Fact]
    public async Task ExecuteAsync_UserInputRequiredCallback_CanReadPersistedPendingPrompt()
    {
        var registry = new AskUserResponseRegistry();
        var store = new InMemoryConversationStore();
        var conversationId = ConversationId.From("conversation-1");
        await SeedConversationAsync(store, conversationId.Value);
        var tool = CreateTool(registry, conversationId.Value, store);
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Which environment should I deploy to?"
        });
        string? pendingJsonObservedByCallback = null;
        AskUserRequest? emittedRequest = null;

        var executionTask = tool.ExecuteAsync(
            "call-ask-user",
            arguments,
            onUpdate: update =>
            {
                emittedRequest = update.Details as AskUserRequest;
                pendingJsonObservedByCallback = store.GetAsync(conversationId).GetAwaiter().GetResult()?.PendingAskUserJson;
            });

        emittedRequest.ShouldNotBeNull();
        pendingJsonObservedByCallback.ShouldNotBeNull(
            "the pending checkpoint must be readable before UserInputRequired becomes observable");
        using (var document = JsonDocument.Parse(pendingJsonObservedByCallback))
        {
            document.RootElement.GetProperty("requestId").GetString().ShouldBe(emittedRequest.RequestId);
            document.RootElement.GetProperty("prompt").GetString().ShouldBe(emittedRequest.Prompt);
        }

        registry.TryComplete(
            conversationId,
            emittedRequest.RequestId,
            CreateResponse(emittedRequest.RequestId, freeFormText: "staging")).ShouldBeTrue();
        await executionTask;
    }

    [Fact]
    public async Task ExecuteAsync_PersistsPendingPrompt_WhileWaiting()
    {
        var registry = new AskUserResponseRegistry();
        var store = new InMemoryConversationStore();
        await SeedConversationAsync(store, "conversation-1");
        var tool = CreateTool(registry, "conversation-1", store);
        var updates = new List<AgentToolResult>();
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Pick a deploy target",
            ["input_type"] = "single_choice",
            ["choices"] = new[]
            {
                new Dictionary<string, object?> { ["value"] = "prod", ["label"] = "Production" }
            }
        });

        var executionTask = tool.ExecuteAsync("call-ask-user", arguments, onUpdate: updates.Add);
        var request = await WaitForRequestAsync(updates);

        // While the tool is blocked waiting, the prompt is durably persisted on the conversation row
        // so a reloaded/newly-opened/mobile client can hydrate it on connect.
        var pending = await WaitForPendingJsonAsync(store, request.ConversationId, expectPresent: true);
        pending.ShouldNotBeNull();
        using (var doc = JsonDocument.Parse(pending!))
        {
            doc.RootElement.GetProperty("requestId").GetString().ShouldBe(request.RequestId);
            doc.RootElement.GetProperty("prompt").GetString().ShouldBe("Pick a deploy target");
            doc.RootElement.GetProperty("inputType").GetString().ShouldBe("SingleChoice");
        }

        registry.TryComplete(request.ConversationId, request.RequestId, CreateResponse(request.RequestId, selectedValues: ["prod"], freeFormText: null)).ShouldBeTrue();
        await executionTask;
    }

    [Fact]
    public async Task ExecuteAsync_ClearsPendingPrompt_AfterAnswer()
    {
        var registry = new AskUserResponseRegistry();
        var store = new InMemoryConversationStore();
        await SeedConversationAsync(store, "conversation-1");
        var tool = CreateTool(registry, "conversation-1", store);
        var updates = new List<AgentToolResult>();
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "What name should I use?"
        });

        var executionTask = tool.ExecuteAsync("call-ask-user", arguments, onUpdate: updates.Add);
        var request = await WaitForRequestAsync(updates);
        registry.TryComplete(request.ConversationId, request.RequestId, CreateResponse(request.RequestId, freeFormText: "Hermes")).ShouldBeTrue();
        await executionTask;

        // Once the wait resolves, the durable copy is cleared so a stale prompt never rehydrates.
        var pending = await WaitForPendingJsonAsync(store, request.ConversationId, expectPresent: false);
        pending.ShouldBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_ClearsPendingPrompt_AfterTimeout()
    {
        var registry = new AskUserResponseRegistry();
        var store = new InMemoryConversationStore();
        await SeedConversationAsync(store, "conversation-1");
        var tool = CreateTool(registry, "conversation-1", store);
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Respond soon",
            ["timeout_seconds"] = 1
        });

        await tool.ExecuteAsync("call-ask-user", arguments, onUpdate: _ => { });

        var loaded = await store.GetAsync(ConversationId.From("conversation-1"));
        loaded.ShouldNotBeNull();
        loaded!.PendingAskUserJson.ShouldBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_OnShutdownCancellation_PreservesDurableCheckpoint()
    {
        // #2047: a graceful gateway shutdown cancels the caller token mid-wait. The durable prompt
        // must be PRESERVED (not cleared) so a restarted gateway can resume it - unlike an explicit
        // user cancel, which is terminal and clears it.
        var registry = new AskUserResponseRegistry();
        var store = new InMemoryConversationStore();
        await SeedConversationAsync(store, "conversation-1");
        var tool = CreateTool(registry, "conversation-1", store);
        var updates = new List<AgentToolResult>();
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Survive a restart?"
        });

        using var shutdown = new CancellationTokenSource();
        var executionTask = tool.ExecuteAsync("call-ask-user", arguments, shutdown.Token, updates.Add);
        var request = await WaitForRequestAsync(updates);
        await WaitForPendingJsonAsync(store, request.ConversationId, expectPresent: true);

        shutdown.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(async () => await executionTask);

        // The checkpoint is intentionally still present after a shutdown-driven cancellation.
        var loaded = await store.GetAsync(request.ConversationId);
        loaded!.PendingAskUserJson.ShouldNotBeNull();
    }

    [Fact]
    public async Task ExecuteAsync_WithNoTimeoutArgument_HasNoHardExpiry()
    {
        // #2047: without an explicit timeout_seconds the prompt no longer defaults to 300s; it stays
        // pending well beyond the former default until the user answers.
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-1");
        var updates = new List<AgentToolResult>();
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "No expiry"
        });

        var executionTask = tool.ExecuteAsync("call-ask-user", arguments, onUpdate: updates.Add);
        var request = await WaitForRequestAsync(updates);

        // The emitted request advertises no timeout policy.
        request.Timeout.ShouldBeNull();
        // Emitting the request proves registration completed. With no timeout policy, the only
        // remaining completion paths are an explicit answer, cancellation, or caller shutdown.
        executionTask.IsCompleted.ShouldBeFalse();

        registry.TryComplete(request.ConversationId, request.RequestId, CreateResponse(request.RequestId, freeFormText: "late but fine")).ShouldBeTrue();
        ReadText(await executionTask).ShouldContain("late but fine");
    }

    [Fact]
    public async Task ExecuteAsync_WithoutStore_DoesNotThrow()
    {
        // The conversation store is optional; the prompt must still work with no durability wired.
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-1");
        var updates = new List<AgentToolResult>();
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Still works?"
        });

        var executionTask = tool.ExecuteAsync("call-ask-user", arguments, onUpdate: updates.Add);
        var request = await WaitForRequestAsync(updates);
        registry.TryComplete(request.ConversationId, request.RequestId, CreateResponse(request.RequestId, freeFormText: "yes")).ShouldBeTrue();
        var result = await executionTask;

        ReadText(result).ShouldContain("yes");
    }

    // -- ask_user pending soft-lock (#1916): pending state must never leak on failure --

    [Fact]
    public async Task PrepareArgumentsAsync_WithNonIntegerTimeout_ThrowsWithoutRegisteringPending()
    {
        // A validation failure (e.g. a non-integer timeout_seconds) must abort during argument
        // preparation and NEVER create pending-input state. A call that never validated must not
        // leave a live prompt behind.
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-1");

        Func<Task> act = () => tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Respond soon",
            ["timeout_seconds"] = "not-a-number"
        });

        await act.ShouldThrowAsync<ArgumentException>();
        registry.TryGetPendingRequestId(ConversationId.From("conversation-1"), out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_WhenUpdateCallbackThrows_AutoCancelsPendingSoSessionUnblocks()
    {
        // If anything fails after the registry entry is created (e.g. the widget-emit callback
        // throws), the pending request must be auto-cancelled so the conversation does not stay
        // permanently in pending-input state silently swallowing user messages (#1916, criterion 4).
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-1");
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Which environment?"
        });

        Func<Task> act = () => tool.ExecuteAsync(
            "call-ask-user",
            arguments,
            onUpdate: _ => throw new InvalidOperationException("widget emit failed"));

        await act.ShouldThrowAsync<InvalidOperationException>();

        // The pending registration must not survive the failure.
        registry.TryGetPendingRequestId(ConversationId.From("conversation-1"), out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_WithNumericStringTimeout_CoercesAndTimesOut()
    {
        // A numeric-string timeout must be coerced (not rejected after pending UI is created).
        var registry = new AskUserResponseRegistry();
        var tool = CreateTool(registry, "conversation-1");
        var arguments = await tool.PrepareArgumentsAsync(new Dictionary<string, object?>
        {
            ["prompt"] = "Respond soon",
            ["timeout_seconds"] = "1"
        });

        var result = await tool.ExecuteAsync("call-ask-user", arguments, onUpdate: _ => { });

        var json = JsonDocument.Parse(ReadText(result));
        json.RootElement.GetProperty("wasTimeout").GetBoolean().ShouldBeTrue();
        registry.TryGetPendingRequestId(ConversationId.From("conversation-1"), out _).ShouldBeFalse();
    }
    private static async Task SeedConversationAsync(InMemoryConversationStore store, string conversationId)
    {
        await store.CreateAsync(new Conversation
        {
            ConversationId = ConversationId.From(conversationId),
            AgentId = AgentId.From("agent-a"),
            Title = "Ask convo"
        });
    }

    private static async Task<string?> WaitForPendingJsonAsync(
        InMemoryConversationStore store,
        ConversationId conversationId,
        bool expectPresent)
    {
        string? pending = null;
        await TestAwait.EventuallyAsync(
            async () =>
            {
                var conversation = await store.GetAsync(conversationId);
                pending = conversation?.PendingAskUserJson;
                return expectPresent ? pending is not null : pending is null;
            },
            expectPresent
                ? "the pending ask-user prompt to be persisted"
                : "the pending ask-user prompt to be cleared");

        return pending;
    }

    private static AskUserTool CreateTool(AskUserResponseRegistry registry, string conversationId)
        => new(
            registry,
            AgentId.From("agent-a"),
            SessionId.From("session-1"),
            ConversationId.From(conversationId));

    private static AskUserTool CreateTool(AskUserResponseRegistry registry, string conversationId, IConversationStore conversationStore)
        => new(
            registry,
            AgentId.From("agent-a"),
            SessionId.From("session-1"),
            ConversationId.From(conversationId),
            conversationStore);

    private static async Task<AskUserRequest> WaitForRequestAsync(IReadOnlyList<AgentToolResult> updates)
    {
        await TestAwait.EventuallyAsync(
            () => updates.Count > 0,
            "the ask-user update callback to emit a request");

        return updates[^1].Details as AskUserRequest
            ?? throw new InvalidOperationException("Ask user update payload was not available in tool result details.");
    }

    private static AskUserResponse CreateResponse(
        string requestId,
        string? freeFormText = "answer",
        IReadOnlyList<string>? selectedValues = null,
        bool wasCancelled = false,
        bool wasTimeout = false)
        => new()
        {
            RequestId = requestId,
            FreeFormText = freeFormText,
            SelectedValues = selectedValues,
            WasCancelled = wasCancelled,
            WasTimeout = wasTimeout
        };

    private static string ReadText(AgentToolResult result)
        => result.Content.Single(c => c.Type == AgentToolContentType.Text).Value;
}
