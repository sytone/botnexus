using BotNexus.Accounting;
using System.Diagnostics;
using BotNexus.Agent.Providers.Core.Diagnostics;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;

namespace BotNexus.Agent.Providers.Core;

/// <summary>
/// Admit a stream before dispatch or throw if accounting has closed. The returned lease
/// ends after final observation; hosts without a durable writer may return null.
/// </summary>
public delegate IDisposable? ProviderStreamAdmission();

/// <summary>
/// Top-level streaming functions. Port of pi-mono's stream.ts.
/// Resolves the API provider from the registry and delegates.
/// </summary>
public sealed class LlmClient
{
    /// <summary>
    /// Gets the api providers.
    /// </summary>
    public ApiProviderRegistry ApiProviders { get; }
    /// <summary>
    /// Gets the models.
    /// </summary>
    public ModelRegistry Models { get; }

    private readonly Action<ProviderAttemptUsage>? _observe;
    private readonly ProviderStreamAdmission? _admitStream;

    public LlmClient(ApiProviderRegistry apiProviderRegistry, ModelRegistry modelRegistry)
        : this(apiProviderRegistry, modelRegistry, null) { }

    /// <summary>Optional synchronous usage observation. Observer failures never change provider results.</summary>
    public LlmClient(ApiProviderRegistry apiProviderRegistry, ModelRegistry modelRegistry,
        Action<ProviderAttemptUsage>? observeAttempt)
        : this(apiProviderRegistry, modelRegistry, observeAttempt, null) { }

    /// <summary>Optionally track observed streams from dispatch through their last attempt.</summary>
    public LlmClient(ApiProviderRegistry apiProviderRegistry, ModelRegistry modelRegistry,
        Action<ProviderAttemptUsage>? observeAttempt, ProviderStreamAdmission? admitStream)
    {
        _admitStream = admitStream;
        _observe = observeAttempt;
        ApiProviders = apiProviderRegistry ?? throw new ArgumentNullException(nameof(apiProviderRegistry));
        Models = modelRegistry ?? throw new ArgumentNullException(nameof(modelRegistry));
    }

    /// <summary>
    /// Executes stream.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <returns>The stream result.</returns>
    public LlmStream Stream(LlmModel model, Context context, StreamOptions? options = null)
    {
        using var activity = ProviderDiagnostics.Source.StartActivity("llm.stream", ActivityKind.Client);
        TagActivity(activity, model);

        try
        {
            var provider = ResolveProvider(model.Api);
            ValidatePreparedPair(provider, model, context, options);
            var stream = Invoke(model, options, () => provider.Stream(model, context, options));
            activity?.SetStatus(ActivityStatusCode.Ok);
            return stream;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Executes complete async.
    /// </summary>
    /// <returns>The complete async result.</returns>
    public async Task<AssistantMessage> CompleteAsync(
        LlmModel model, Context context, StreamOptions? options = null)
    {
        var stream = Stream(model, context, options);
        return await stream.GetResultAsync();
    }

    /// <summary>
    /// Executes stream simple.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="context">The context.</param>
    /// <param name="options">The options.</param>
    /// <returns>The stream simple result.</returns>
    public LlmStream StreamSimple(LlmModel model, Context context, SimpleStreamOptions? options = null)
    {
        using var activity = ProviderDiagnostics.Source.StartActivity("llm.stream_simple", ActivityKind.Client);
        TagActivity(activity, model);

        try
        {
            var provider = ResolveProvider(model.Api);
            ValidatePreparedPair(provider, model, context, options);
            var stream = Invoke(model, options, () => provider.StreamSimple(model, context, options));
            activity?.SetStatus(ActivityStatusCode.Ok);
            return stream;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    /// <summary>Executes a semantic generation using separate provider execution policy.</summary>
    public LlmStream StreamSimple(
        LlmModel model,
        Context context,
        GenerationOptions generation,
        ProviderExecutionOptions? execution)
        => StreamSimple(model, context, MapSimpleOptions(generation, execution));

    /// <summary>Completes a semantic generation using separate provider execution policy.</summary>
    public async Task<AssistantMessage> CompleteSimpleAsync(
        LlmModel model,
        Context context,
        GenerationOptions generation,
        ProviderExecutionOptions? execution)
        => await StreamSimple(model, context, generation, execution).GetResultAsync();
    /// <summary>
    /// Executes complete simple async.
    /// </summary>
    /// <returns>The complete simple async result.</returns>
    public async Task<AssistantMessage> CompleteSimpleAsync(
        LlmModel model, Context context, SimpleStreamOptions? options = null)
    {
        var stream = StreamSimple(model, context, options);
        return await stream.GetResultAsync();
    }

    /// <summary>
    /// The capabilities declared by the provider that will serve <paramref name="model"/> (#2432).
    /// <para>
    /// Returns <see cref="ProviderCapabilities.Default"/> -- every quirk workaround OFF -- when no
    /// provider is registered for the model's api. This read is a QUERY, made on the way into a
    /// turn, and must not throw where the subsequent stream call will already throw a far better
    /// diagnostic naming the missing api.
    /// </para>
    /// </summary>
    /// <param name="model">The model whose serving provider is being asked.</param>
    /// <returns>The declared capabilities, or the default when the api is unregistered.</returns>
    public ProviderCapabilities GetCapabilities(LlmModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return ApiProviders.Get(model.Api)?.Capabilities ?? ProviderCapabilities.Default;
    }

    /// <summary>Resolves optional provider model selection; static providers return the selected model without a lease.</summary>
    public async Task<ProviderExecution.ProviderModelResolution> ResolveModelAsync(
        LlmModel model, Context context, GenerationOptions generation, ProviderExecutionOptions? execution,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = ResolveProvider(model.Api);
        if (provider is not ProviderExecution.IProviderModelResolver resolver)
            return new ProviderExecution.ProviderModelResolution(model);
        var resolution = await resolver.ResolveAsync(new(model, context, generation, execution), cancellationToken).ConfigureAwait(false)
            ?? throw new ProviderExecution.ProviderPreparationException();
        cancellationToken.ThrowIfCancellationRequested();
        resolution.MarkDynamic();
        return resolution;
    }

    /// <summary>Trusted host binding after concrete permission, prompt and budget preparation; never called by resolution itself.</summary>
    public ProviderExecution.PreparedProviderInvocation BindPreparedInvocation(
        ProviderExecution.ProviderModelResolution resolution, ProviderExecution.ProviderInvocationRun run,
        ProviderExecution.PreparedInvocationValidator validator)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(validator);
        throw new ProviderExecution.ProviderPreparationException();
    }

    /// <summary>Trusted host binding captures exact prepared semantic limits, selected account and execution policy after authorization.</summary>
    public ProviderExecution.PreparedProviderInvocation BindPreparedInvocation(
        ProviderExecution.ProviderModelResolution resolution, ProviderExecution.ProviderInvocationRun run,
        Context preparedContext, GenerationOptions preparedGeneration, ProviderExecutionOptions execution,
        ProviderExecution.PreparedInvocationValidator validator)
    {
        if (resolution is null || run is null || preparedContext is null || preparedGeneration is null || execution is null || validator is null)
            throw new ProviderExecution.ProviderPreparationException();
        return ProviderExecution.PreparedProviderInvocation.Bind(resolution, run, preparedContext, preparedGeneration, execution, validator);
    }

    private static void ValidatePreparedPair(IApiProvider provider, LlmModel model, Context context, StreamOptions? options)
    {
        if (provider is ProviderExecution.IProviderModelResolver || model.PreparedOrigin is not null)
        {
            if (options?.PreparedInvocation is not { } invocation || options.PreparedRequest is not { } request)
                throw new ProviderExecution.ProviderPreparationException();
            invocation.ValidatePair(model, context, options, request);
        }
    }

    internal static SimpleStreamOptions MapSimpleOptions(
        GenerationOptions generation,
        ProviderExecutionOptions? execution)
    {
        ArgumentNullException.ThrowIfNull(generation);
        return new SimpleStreamOptions
        {
            ToolChoiceMode = generation.ToolChoiceMode,
            Temperature = generation.Temperature,
            MaxTokens = generation.MaxTokens,
            ContextWindow = generation.ContextWindow,
            CancellationToken = generation.CancellationToken,
            CacheRetention = generation.CacheRetention,
            SessionId = generation.SessionId,
            UsageRunId = generation.UsageRunId,
            UsageParentSessionId = generation.UsageParentSessionId,
            UsagePurpose = generation.UsagePurpose,
            Reasoning = generation.Reasoning,
            ThinkingBudgets = generation.ThinkingBudgets,
            ApiKey = execution?.ApiKey,
            Transport = execution?.Transport ?? Transport.Sse,
            Headers = execution?.Headers is null ? null : new Dictionary<string, string>(execution.Headers),
            OnPayload = execution?.OnPayload,
            Metadata = execution?.Metadata is null ? null : new Dictionary<string, object>(execution.Metadata),
            MaxRetryDelayMs = execution?.MaxRetryDelayMs ?? new ProviderExecutionOptions().MaxRetryDelayMs,
            StreamSetupTimeoutMs = execution?.StreamSetupTimeoutMs ?? 0,
            AccountIdentity = execution?.AccountIdentity,
            PreparedInvocation = execution?.PreparedInvocation,
            PreparedRequest = execution?.PreparedRequest,
            StreamIdleTimeoutMs = execution?.StreamIdleTimeoutMs
        };
    }

    private LlmStream Invoke(LlmModel model, GenerationOptions? options, Func<LlmStream> start)
    {
        if (_observe is null) return start();
        var observe = CreateObserver(_observe, model.Provider, model.Id, new GenerationOptions
        {
            SessionId = options?.SessionId,
            UsageParentSessionId = options?.UsageParentSessionId,
            UsageRunId = options?.UsageRunId,
            UsagePurpose = options?.UsagePurpose ?? ProviderUsagePurpose.Foreground
        });
        var lease = _admitStream?.Invoke();
        try
        {
            var stream = start();
            stream.ObserveAttempts(observe, lease);
            return stream;
        }
        catch (Exception ex)
        {
            using (lease)
            {
                observe(ex is OperationCanceledException && options?.CancellationToken.IsCancellationRequested == true
                    ? ProviderAttemptOutcome.Cancelled : ProviderAttemptOutcome.Failed, null);
            }
            throw;
        }
    }

    // Keep provider credentials, request bodies and cancellation registrations out of the stream callback.
    private static Action<ProviderAttemptOutcome, ReportedUsage?> CreateObserver(
        Action<ProviderAttemptUsage> observers, string provider, string model, GenerationOptions correlation) =>
        (outcome, reported) =>
        {
            var attempt = ProviderAttemptUsage.Create(correlation, provider, model, outcome, reported);
            foreach (var observer in Delegate.EnumerateInvocationList(observers))
            {
                try { observer(attempt); }
                catch (Exception) { Trace.TraceWarning("Provider usage observer failed; accounting may be incomplete."); }
            }
        };

    private IApiProvider ResolveProvider(string api)
    {
        return ApiProviders.Get(api)
               ?? throw new InvalidOperationException($"No API provider registered for api: {api}");
    }

    private static void TagActivity(Activity? activity, LlmModel model)
    {
        activity?.SetTag("botnexus.provider.name", model.Provider);
        activity?.SetTag("botnexus.model", model.Id);
        activity?.SetTag("botnexus.model.api", model.Api);
    }
}
