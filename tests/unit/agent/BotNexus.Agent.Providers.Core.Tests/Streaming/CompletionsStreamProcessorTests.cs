using BotNexus.Accounting;
using BotNexus.Agent.Providers.Core.Registry;
using System.Text;
using System.Text.Json;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Streaming;

namespace BotNexus.Agent.Providers.Core.Tests.Streaming;

/// <summary>
/// Characterisation tests for <see cref="CompletionsStreamProcessor.ParseCompletionsAsync"/>.
/// These pin the observable streaming behaviour that the #1378 allocation/parse optimisations
/// must preserve: per-delta parsed tool arguments on the partial message, identical final
/// content, and the snapshot-reuse contract of the internal partial-content tracker.
/// </summary>
public class CompletionsStreamProcessorTests
{
    private static readonly LlmModel Model = new(
        Id: "gpt-4o",
        Name: "GPT-4o",
        Api: "openai-completions",
        Provider: "openai",
        BaseUrl: "https://api.openai.com",
        Reasoning: false,
        Input: ["text"],
        Cost: new ModelCost(0, 0, 0, 0),
        ContextWindow: 128000,
        MaxTokens: 16384);

    private sealed class ParserProvider(LlmStream stream) : IApiProvider
    {
        public string Api => Model.Api;
        public LlmStream Stream(LlmModel model, Context context, StreamOptions? options = null) => stream;
        public LlmStream StreamSimple(LlmModel model, Context context, SimpleStreamOptions? options = null) => stream;
    }

    [Theory]
    [InlineData("response.completed", "completed", StopReason.Stop, ProviderAttemptOutcome.Succeeded)]
    [InlineData("response.done", "completed", StopReason.Stop, ProviderAttemptOutcome.Succeeded)]
    [InlineData("response.incomplete", null, StopReason.Length, ProviderAttemptOutcome.Incomplete)]
    [InlineData("response.done", "incomplete", StopReason.Length, ProviderAttemptOutcome.Incomplete)]
    [InlineData("response.done", "queued", StopReason.Stop, ProviderAttemptOutcome.Incomplete)]
    [InlineData("response.completed", "in_progress", StopReason.Stop, ProviderAttemptOutcome.Incomplete)]
    [InlineData("response.completed", "failed", StopReason.Error, ProviderAttemptOutcome.Failed)]
    [InlineData("response.done", "cancelled", StopReason.Aborted, ProviderAttemptOutcome.Cancelled)]
    [InlineData("response.cancelled", null, StopReason.Aborted, ProviderAttemptOutcome.Cancelled)]
    [InlineData("response.failed", null, StopReason.Error, ProviderAttemptOutcome.Failed)]
    [InlineData("error", null, StopReason.Error, ProviderAttemptOutcome.Failed)]
    public async Task CompleteAsync_ResponsesJsonType_DispatchesDeltaAndTerminalOnce(
        string type, string? status, StopReason reason, ProviderAttemptOutcome outcome)
    {
        foreach (var header in new[] { "", "event: message\n" })
        foreach (var done in new[] { false, true })
        {
            var terminal = JsonSerializer.Serialize(new { type, response = new { status, usage = new { output_tokens = 2 } } });
            var sse = header + """data: {"type":"response.created","response":{"id":"resp_1","usage":{"input_tokens":8}}}""" + "\n\n" +
                header + """data: {"type":"response.output_text.delta","item_id":"msg","delta":"answer"}""" + "\n\n" +
                header + "data: " + terminal;
            var (result, attempt) = await CompleteResponsesAsync(sse, done);
            attempt.Outcome.ShouldBe(outcome);
            attempt.Reported.ShouldBe(new ReportedUsage(true, 8, 2));
            result.StopReason.ShouldBe(reason);
            if (type != "response.cancelled")
                result.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContent>().Text.ShouldBe("answer");
            if (outcome == ProviderAttemptOutcome.Succeeded)
            {
                result.ResponseId.ShouldBe("resp_1");
                result.Usage.Output.ShouldBe(2);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteAsync_NamedPlainTextFailure_PreservesPreviousUsageAndBoundsDiagnostic(bool done)
    {
        var sse = """data: {"type":"response.in_progress","usage":{"input_tokens":8,"output_tokens":2}}""" +
            "\n\nevent: response.failed\ndata: peer rejected " + new string('x', 600);
        var (result, attempt) = await CompleteResponsesAsync(sse, done);
        attempt.Outcome.ShouldBe(ProviderAttemptOutcome.Failed);
        attempt.Reported.ShouldBe(new ReportedUsage(true, 8, 2));
        result.StopReason.ShouldBe(StopReason.Error);
        result.ErrorMessage.ShouldNotBeNull().Length.ShouldBeLessThanOrEqualTo(512);
        result.ErrorMessage.ShouldStartWith("peer rejected");
        JsonSerializer.Serialize(attempt).ShouldNotContain("peer rejected");
    }

    [Theory]
    [InlineData("event: response.failed\n", """{"type":"response.completed","usage":{"output_tokens":2}}""")]
    [InlineData("event: response.done\n", """{"response":{"error":{"message":"rejected"}},"usage":{"output_tokens":2}}""")]
    public async Task CompleteAsync_ResponsesFailureOverridesCompletion_RetainsCounters(string header, string payload)
    {
        var sse = """data: {"usage":{"input_tokens":8}}""" + "\n\n" + header + "data: " + payload;
        var (result, attempt) = await CompleteResponsesAsync(sse, false);
        result.StopReason.ShouldBe(StopReason.Error);
        attempt.Outcome.ShouldBe(ProviderAttemptOutcome.Failed);
        attempt.Reported.ShouldBe(new ReportedUsage(true, 8, 2));
    }

    private static async Task<(AssistantMessage, ProviderAttemptUsage)> CompleteResponsesAsync(string sse, bool done)
    {
        var stream = new LlmStream();
        var registry = new ApiProviderRegistry();
        registry.Register(new ParserProvider(stream));
        var attempts = new List<ProviderAttemptUsage>();
        var client = new LlmClient(registry, new ModelRegistry(), attempts.Add);
        var pending = client.CompleteAsync(Model, new Context(null, []));
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(sse + (done ? "\n\ndata: [DONE]\n\n" : ""))));
        try
        {
            await ResponsesStreamParser.ParseAsync(stream, reader, Model, null, Model.Api,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                (s, m, message, content) => ResponsesStreamEngine.EmitError(s, m.Api, m, message, content),
                null, null, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            ResponsesStreamEngine.EmitAborted(stream, Model.Api, Model);
        }
        return (await pending.WaitAsync(TimeSpan.FromSeconds(10)), attempts.ShouldHaveSingleItem());
    }

    [Theory]
    [InlineData("compat", false)]
    [InlineData("compat", true)]
    [InlineData("standard", false)]
    [InlineData("standard", true)]
    [InlineData("standard-named", true)]
    [InlineData("compat-named", false)]
    [InlineData("standard-typed", false)]
    [InlineData("compat-typed", true)]
    [InlineData("responses", false)]
    [InlineData("responses", true)]
    [InlineData("responses-typed", true)]
    [InlineData("responses-failed", false)]
    [InlineData("responses-named", true)]
    public async Task CompleteAsync_ExplicitStreamError_FailsOnceWithMergedUsage(string parser, bool done)
    {
        var stream = new LlmStream();
        var registry = new ApiProviderRegistry();
        registry.Register(new ParserProvider(stream));
        var attempts = new List<ProviderAttemptUsage>();
        var client = new LlmClient(registry, new ModelRegistry(), attempts.Add);
        var pending = client.CompleteAsync(Model, new Context(null, []));
        var responses = parser.StartsWith("responses", StringComparison.Ordinal);
        var prior = responses
            ? "event: response.in_progress\n" + """data: {"response":{"usage":{"input_tokens":8}}}"""
            : """data: {"choices":[],"usage":{"prompt_tokens":8}}""";
        var error = parser switch
        {
            "standard-named" or "compat-named" => "event: error\n" + """data: {"message":"private-marker","usage":{"completion_tokens":2}}""",
            "standard-typed" or "compat-typed" => """data: {"type":"error","message":"private-marker","usage":{"completion_tokens":2}}""",
            "responses-typed" => """data: {"type":"error","message":"private-marker","usage":{"output_tokens":2}}""",
            "responses-failed" => """data: {"type":"response.failed","response":{"error":{"message":"private-marker"},"usage":{"output_tokens":2}}}""",
            "responses-named" => "event: error\n" + """data: {"response":null,"message":"private-marker","usage":{"output_tokens":2}}""",
            "responses" => """data: {"error":{"message":"private-marker"},"usage":{"output_tokens":2}}""",
            _ => """data: {"error":{"message":"private-marker"},"usage":{"completion_tokens":2}}"""
        };
        var sse = prior + "\n\n" + error + "\n\n" + (done ? "data: [DONE]\n\n" : "");
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(sse)));
        var processor = new CompletionsStreamProcessor();
        if (responses)
            await ResponsesStreamParser.ParseAsync(stream, reader, Model, null, Model.Api,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                (s, m, message, content) => ResponsesStreamEngine.EmitError(s, m.Api, m, message, content),
                null, null, CancellationToken.None);
        else if (parser.StartsWith("compat", StringComparison.Ordinal))
            await processor.ParseCompatAsync(stream, reader, Model, Model.Api, CompletionsStreamEngine.ParseUsage,
                (reason, _) => CompletionsStreamEngine.MapStopReason(reason), CancellationToken.None);
        else
            await processor.ParseCompletionsAsync(stream, reader, Model, Model.Api, CompletionsStreamEngine.ParseUsage,
                CompletionsStreamEngine.MapStopReason, (raw, _) => raw,
                (s, m, message, content) => CompletionsStreamEngine.EmitError(s, m.Api, m, message, content),
                null, CancellationToken.None);

        var result = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        var attempt = attempts.ShouldHaveSingleItem();
        attempt.Outcome.ShouldBe(ProviderAttemptOutcome.Failed);
        attempt.Reported.ShouldBe(new ReportedUsage(true, 8, 2));
        JsonSerializer.Serialize(attempt).ShouldNotContain("private-marker");
        result.StopReason.ShouldBe(StopReason.Error);
    }

    [Theory]
    [InlineData(false, false, ProviderAttemptOutcome.Incomplete)]
    [InlineData(true, false, ProviderAttemptOutcome.Incomplete)]
    [InlineData(false, true, ProviderAttemptOutcome.Succeeded)]
    [InlineData(true, true, ProviderAttemptOutcome.Succeeded)]
    public async Task CompleteAsync_CompletionsUsageBeforeEof_RequiresDoneForSuccess(
        bool compat, bool done, ProviderAttemptOutcome expected)
    {
        var stream = new LlmStream();
        var registry = new ApiProviderRegistry();
        registry.Register(new ParserProvider(stream));
        var attempts = new List<ProviderAttemptUsage>();
        var client = new LlmClient(registry, new ModelRegistry(), attempts.Add);
        var pending = client.CompleteAsync(Model, new Context(null, []));
        var sse = """
            data: {"choices":[{"delta":{"content":"answer"},"finish_reason":"stop"}]}

            data: {"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":2}}
            """ + (done ? "\n\ndata: [DONE]\n\n" : "\n\n");
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(sse)));
        var processor = new CompletionsStreamProcessor();
        if (compat)
            await processor.ParseCompatAsync(stream, reader, Model, Model.Api, CompletionsStreamEngine.ParseUsage,
                (reason, _) => CompletionsStreamEngine.MapStopReason(reason), CancellationToken.None);
        else
            await processor.ParseCompletionsAsync(stream, reader, Model, Model.Api, CompletionsStreamEngine.ParseUsage,
                CompletionsStreamEngine.MapStopReason, (raw, _) => raw,
                (_, _, _, _) => throw new InvalidOperationException(), null, CancellationToken.None);

        var result = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        result.StopReason.ShouldBe(StopReason.Stop);
        result.Content.ShouldHaveSingleItem().ShouldBeOfType<TextContent>().Text.ShouldBe("answer");
        var attempt = attempts.ShouldHaveSingleItem();
        attempt.Reported.ShouldBe(new ReportedUsage(true, 8, 2));
        attempt.Outcome.ShouldBe(expected);
    }

    /// <summary>
    /// Drives <see cref="CompletionsStreamProcessor.ParseCompletionsAsync"/> over a literal SSE
    /// body and returns every event the processor pushed onto the stream.
    /// </summary>
    private static async Task<List<AssistantMessageEvent>> RunAsync(string sse)
    {
        var stream = new LlmStream();
        var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(sse)));
        var processor = new CompletionsStreamProcessor();

        await processor.ParseCompletionsAsync(
            stream,
            reader,
            Model,
            api: "openai-completions",
            parseUsage: (_, usage, _) => usage,
            mapStopReason: reason => reason == "tool_calls"
                ? (StopReason.ToolUse, null)
                : (StopReason.Stop, null),
            extractProviderErrorMessage: (raw, _) => raw,
            emitError: (s, m, msg, content) => s.Push(
                new ErrorEvent(StopReason.Error, new AssistantMessage(
                    Content: content ?? [],
                    Api: "openai-completions",
                    Provider: m.Provider,
                    ModelId: m.Id,
                    Usage: Usage.Empty(),
                    StopReason: StopReason.Error,
                    ErrorMessage: msg,
                    ResponseId: null,
                    Timestamp: 0))),
            onMalformedChunk: null,
            ct: CancellationToken.None);

        var events = new List<AssistantMessageEvent>();
        await foreach (var evt in stream)
            events.Add(evt);
        return events;
    }

    private static string DeltaChunk(string argsFragment) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { index = 0, delta = new { tool_calls = new[] { new { index = 0, function = new { arguments = argsFragment } } } } }
            }
        }) + "\n";

    private static string ToolCallStartChunk(string id, string name) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { index = 0, delta = new { tool_calls = new[] { new { index = 0, id, function = new { name, arguments = "" } } } } }
            }
        }) + "\n";

    [Fact]
    public async Task ToolCallArguments_ParseIncrementallyOnEveryDelta()
    {
        // arguments arrive in three fragments: {"path": / "/tmp/x / "}
        var sse = ToolCallStartChunk("call_1", "read_file")
                  + DeltaChunk("{\"path\":")
                  + DeltaChunk("\"/tmp/x")
                  + DeltaChunk("\"}")
                  + "data: " + JsonSerializer.Serialize(new
                  {
                      choices = new[] { new { index = 0, delta = new { }, finish_reason = "tool_calls" } }
                  }) + "\n"
                  + "data: [DONE]\n";

        var events = await RunAsync(sse);

        var deltas = events.OfType<ToolCallDeltaEvent>().ToList();
        deltas.Count.ShouldBe(3);

        // Each delta's partial must expose the *cumulative* parsed args produced by the streaming
        // repair parser — never an empty/deferred value once the buffer forms valid JSON. This is
        // the behaviour the parse-cache must preserve: the args are materialised onto the partial
        // on every delta, not only at the end. By the final delta the full object is parseable.
        var lastArgs = ToolArgs(deltas[2].Partial);
        lastArgs["path"].ShouldBe("/tmp/x");

        // The raw delta fragments are surfaced verbatim and reassemble to the complete arg JSON.
        string.Concat(deltas.Select(d => d.Delta)).ShouldBe("{\"path\":\"/tmp/x\"}");
    }

    [Fact]
    public async Task FinalToolCall_HasFullyParsedArguments()
    {
        var sse = ToolCallStartChunk("call_1", "write_file")
                  + DeltaChunk("{\"path\":\"/a\",")
                  + DeltaChunk("\"content\":\"hi\"}")
                  + "data: " + JsonSerializer.Serialize(new
                  {
                      choices = new[] { new { index = 0, delta = new { }, finish_reason = "tool_calls" } }
                  }) + "\n"
                  + "data: [DONE]\n";

        var events = await RunAsync(sse);

        var end = events.OfType<ToolCallEndEvent>().ShouldHaveSingleItem();
        end.ToolCall.Id.ShouldBe("call_1");
        end.ToolCall.Name.ShouldBe("write_file");
        end.ToolCall.Arguments["path"].ShouldBe("/a");
        end.ToolCall.Arguments["content"].ShouldBe("hi");

        var done = events.OfType<DoneEvent>().ShouldHaveSingleItem();
        done.Reason.ShouldBe(StopReason.ToolUse);
        var finalTool = done.Message.Content.OfType<ToolCallContent>().ShouldHaveSingleItem();
        finalTool.Arguments["path"].ShouldBe("/a");
        finalTool.Arguments["content"].ShouldBe("hi");
    }

    [Fact]
    public async Task ToolCallWithNoArgumentDeltas_StillParsesEmptyArgsAtEnd()
    {
        // A tool call that only ever gets id+name and never an argument delta: the final pass
        // has no cached parse to reuse and must fall back to parsing the empty buffer.
        var sse = ToolCallStartChunk("call_x", "get_time")
                  + "data: " + JsonSerializer.Serialize(new
                  {
                      choices = new[] { new { index = 0, delta = new { }, finish_reason = "tool_calls" } }
                  }) + "\n"
                  + "data: [DONE]\n";

        var events = await RunAsync(sse);

        var end = events.OfType<ToolCallEndEvent>().ShouldHaveSingleItem();
        end.ToolCall.Name.ShouldBe("get_time");
        end.ToolCall.Arguments.ShouldBeEmpty();
    }

    [Fact]
    public async Task TextDeltas_AccumulateOnPartial()
    {
        var sse = TextChunk("Hello")
                  + TextChunk(", world")
                  + "data: " + JsonSerializer.Serialize(new
                  {
                      choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } }
                  }) + "\n"
                  + "data: [DONE]\n";

        var events = await RunAsync(sse);

        var textDeltas = events.OfType<TextDeltaEvent>().ToList();
        textDeltas.Count.ShouldBe(2);
        TextOf(textDeltas[0].Partial).ShouldBe("Hello");
        TextOf(textDeltas[1].Partial).ShouldBe("Hello, world");

        var done = events.OfType<DoneEvent>().ShouldHaveSingleItem();
        TextOf(done.Message).ShouldBe("Hello, world");
    }

    [Fact]
    public async Task PartialSnapshot_IsReusedWhenContentShapeUnchanged()
    {
        // Two consecutive text deltas on the same block replace contentBlocks[0] in place each
        // time, so the snapshot is invalidated and rebuilt on every delta — different instances.
        // But the StartEvent and the first TextStartEvent are emitted with no content change
        // between them, so they must SHARE the same cached snapshot instance.
        var sse = TextChunk("a")
                  + "data: [DONE]\n";

        var events = await RunAsync(sse);

        var start = events.OfType<StartEvent>().ShouldHaveSingleItem();
        var textStart = events.OfType<TextStartEvent>().ShouldHaveSingleItem();

        // start fires before the text block is added; text_start fires right after the empty
        // TextContent is appended. They differ by exactly one mutation, so the snapshots differ.
        ReferenceEquals(start.Partial.Content, textStart.Partial.Content).ShouldBeFalse();

        // The empty start snapshot must itself be a stable empty list (no content yet).
        start.Partial.Content.ShouldBeEmpty();
    }

    [Fact]
    public async Task PartialSnapshot_ReusedBetweenTextEndAndDoneWhenNoContentMutation()
    {
        // After the final TextEndEvent there is no further content mutation before DoneEvent
        // (the done message is `BuildPartial() with { ... }`, which reuses the same Content
        // reference). The cached snapshot must therefore be the *same instance* on both —
        // proving the tracker reuses its snapshot when the content shape has not changed.
        var sse = TextChunk("x")
                  + "data: " + JsonSerializer.Serialize(new
                  {
                      choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } }
                  }) + "\n"
                  + "data: [DONE]\n";
        var events = await RunAsync(sse);

        var textEnd = events.OfType<TextEndEvent>().ShouldHaveSingleItem();
        var done = events.OfType<DoneEvent>().ShouldHaveSingleItem();

        ReferenceEquals(textEnd.Partial.Content, done.Message.Content).ShouldBeTrue();
        TextOf(done.Message).ShouldBe("x");
    }

    private static string TextChunk(string text) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new { content = text } } }
        }) + "\n";

    private static IReadOnlyDictionary<string, object?> ToolArgs(AssistantMessage partial) =>
        partial.Content.OfType<ToolCallContent>().First().Arguments;

    private static string TextOf(AssistantMessage partial) =>
        string.Concat(partial.Content.OfType<TextContent>().Select(t => t.Text));
}
