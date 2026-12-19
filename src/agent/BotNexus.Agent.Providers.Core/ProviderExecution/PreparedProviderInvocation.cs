using BotNexus.Agent.Providers.Core.Models;
using System.Text.Json;
namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Sealed opaque host binding captures selected account, prepared prompt/tools and bounded semantic and execution policy.</summary>
public sealed class PreparedProviderInvocation : IDisposable
{
    private readonly ProviderModelResolution _resolution;
    private readonly ProviderInvocationRun _run;
    private readonly PreparedInvocationValidator _validator;
    private readonly ProviderAccountIdentity _identity;
    private readonly ProviderExecutionOptions _execution;
    private readonly GenerationOptions _generation;
    private readonly string? _systemPrompt;
    private readonly string _tools;
    private int _disposed;

    private PreparedProviderInvocation(ProviderModelResolution resolution, ProviderInvocationRun run,
        Context context, GenerationOptions generation, ProviderExecutionOptions execution, PreparedInvocationValidator validator)
    {
        _resolution = resolution; _run = run; _validator = validator;
        _identity = execution.AccountIdentity ?? throw new ProviderPreparationException();
        _execution = execution with { Headers = execution.Headers is null ? null : new(execution.Headers),
            Metadata = execution.Metadata is null ? null : new(execution.Metadata) };
        _generation = generation with { };
        _systemPrompt = context.SystemContext;
        _tools = JsonSerializer.Serialize(context.Tools);
        if (_identity.Instance != resolution.Model.Provider || _identity.Endpoint != resolution.Model.BaseUrl.TrimEnd('/')
            || generation.MaxTokens is not > 0 || generation.MaxTokens > resolution.Model.MaxTokens
            || generation.ContextWindow is <= 0 || generation.ContextWindow > resolution.Model.ContextWindow
            || generation.CancellationToken.IsCancellationRequested || !run.IsActive)
            throw new ProviderPreparationException();
        run.Register(this, resolution, _identity);
    }

    internal static PreparedProviderInvocation Bind(ProviderModelResolution resolution, ProviderInvocationRun run,
        Context context, GenerationOptions generation, ProviderExecutionOptions execution, PreparedInvocationValidator validator)
    {
        try
        {
            return new(resolution, run, context, generation, execution, validator);
        }
        catch
        {
            // Failed successors cannot release a still-admitted owner's anchor.
            // An initial failed binding consumes and releases its unowned resolution.
            resolution.AbandonIfUnowned();
            throw;
        }
    }

    /// <summary>Mints a request only for a live binding, unchanged prompt/tools, and equal or narrower prepared intent.</summary>
    public PreparedProviderRequest CreateRequest(Context context, GenerationOptions generation)
    {
        ValidateIntent(context, generation);
        return new(this, context, generation with { });
    }

    /// <summary>Revalidates the opaque run/request, exact account/options and authoritative host/lease policy. Denial is terminal.</summary>
    public async ValueTask ValidateAsync(LlmModel model, Context context, GenerationOptions generation,
        ProviderExecutionOptions? execution, PreparedProviderRequest? request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidatePair(model, context, generation, request);
        ValidateExecution(execution);
        await _validator(execution, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (_resolution.Lease is { } lease) await lease.ValidateAsync(execution, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        ValidatePair(model, context, generation, request);
        ValidateExecution(execution);
    }

    /// <summary>Creates a live successor for a host-authorized trusted transition on the same run and resolution.</summary>
    public PreparedProviderInvocation BindSuccessor(ProviderInvocationRun run, Context context,
        GenerationOptions generation, ProviderExecutionOptions execution, PreparedInvocationValidator validator)
    {
        if (!BelongsTo(run) || validator is null || execution is null)
            throw new ProviderPreparationException();
        ValidateExecution(execution);
        return new(_resolution, _run, context, generation, execution, validator);
    }

    /// <summary>Checks exact run reference and active lifetime without exposing binding internals.</summary>
    public bool BelongsTo(ProviderInvocationRun run) => ReferenceEquals(_run, run) && _run.IsActive && Volatile.Read(ref _disposed) == 0;

    /// <summary>The follow-on phase this binding executes, or null for the primary execution.</summary>
    public ProviderPhaseKind? Phase => _resolution.Phase;

    /// <summary>Reports the next unreserved phase of this binding's plan and its concrete model, while the binding is live.</summary>
    public bool TryGetNextPhase(out ProviderPhaseKind phase, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out LlmModel? model)
    {
        phase = default;
        model = null;
        if (!BelongsTo(_run) || _resolution.Plan is not { } plan || !plan.TryPeek(out var next) || next.Phase is not { } kind)
            return false;
        phase = kind;
        model = next.Model;
        return true;
    }

    /// <summary>
    /// Reserves the next phase of this binding's plan and binds it on the same run and account.
    /// The reservation is consumed even when binding fails, so a phase runs at most once.
    /// </summary>
    public PreparedProviderInvocation BindPhase(ProviderInvocationRun run, ProviderPhaseKind phase, Context context,
        GenerationOptions generation, ProviderExecutionOptions execution, PreparedInvocationValidator validator)
    {
        if (!BelongsTo(run) || validator is null || execution is null || _resolution.Plan is not { } plan)
            throw new ProviderPreparationException();
        ValidateExecution(execution);
        return Bind(plan.Reserve(phase), _run, context, generation, execution, validator);
    }

    /// <summary>True when this binding executes a reserved phase of the same plan as <paramref name="primary"/>.</summary>
    public bool IsPhaseOf(PreparedProviderInvocation primary)
        => primary is not null && _resolution.Phase is not null && _resolution.Plan is { } plan
            && ReferenceEquals(plan, primary._resolution.Plan);

    /// <summary>
    /// Lets the provider that minted the resolution lease read lease-scoped wire state (for example a
    /// routing session token) while sending under this live binding. Returns false for another lease
    /// type, a static resolution, or once the binding or its run has ended. Lease types should stay
    /// internal to their provider assembly so no other code can name them here.
    /// </summary>
    public bool TryGetLease<TLease>([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TLease? lease)
        where TLease : class, IProviderExecutionLease
    {
        lease = _run.IsActive && Volatile.Read(ref _disposed) == 0 ? _resolution.Lease as TLease : null;
        return lease is not null;
    }

    private void ValidateIntent(Context context, GenerationOptions generation)
    {
        if (!_run.IsActive || Volatile.Read(ref _disposed) != 0 || context is null || generation is null
            || generation.CancellationToken.IsCancellationRequested || context.SystemContext != _systemPrompt
            || (JsonSerializer.Serialize(context.Tools) != _tools && !(generation.ToolChoiceMode == ToolChoice.None && context.Tools is not { Count: > 0 }))
            || generation.MaxTokens is not > 0 || generation.MaxTokens > _generation.MaxTokens
            || generation.ContextWindow is <= 0 || (generation.ContextWindow ?? _resolution.Model.ContextWindow) > (_generation.ContextWindow ?? _resolution.Model.ContextWindow)
            || generation.Temperature != _generation.Temperature
            || (generation.ToolChoiceMode != _generation.ToolChoiceMode && generation.ToolChoiceMode != ToolChoice.None)
            || (generation.Reasoning != _generation.Reasoning && generation.Reasoning is not null)
            || (generation.ThinkingBudgets != _generation.ThinkingBudgets && generation.ThinkingBudgets is not null))
            throw new ProviderPreparationException();
    }

    internal void ValidatePair(LlmModel model, Context context, GenerationOptions generation, PreparedProviderRequest? request)
    {
        ValidateIntent(context, generation);
        if (request is null || !ReferenceEquals(request.Invocation, this) || !ReferenceEquals(request.Context, context)
            || !ReferenceEquals(model.PreparedOrigin, _resolution.Model.PreparedOrigin)
            || model.Id != _resolution.Model.Id || model.Api != _resolution.Model.Api || model.Provider != _resolution.Model.Provider
            || model.BaseUrl != _resolution.Model.BaseUrl || model.ContextWindow != _resolution.Model.ContextWindow || model.MaxTokens != _resolution.Model.MaxTokens
            || generation.MaxTokens != request.Generation.MaxTokens || generation.ContextWindow != request.Generation.ContextWindow
            || generation.Temperature != request.Generation.Temperature || generation.ToolChoiceMode != request.Generation.ToolChoiceMode
            || generation.Reasoning != request.Generation.Reasoning || generation.ThinkingBudgets != request.Generation.ThinkingBudgets)
            throw new ProviderPreparationException();
    }

    private void ValidateExecution(ProviderExecutionOptions? execution)
    {
        if (execution is null || !_identity.Matches(execution.AccountIdentity) || execution.ApiKey != _execution.ApiKey
            || execution.Transport != _execution.Transport || !ReferenceEquals(execution.OnPayload, _execution.OnPayload)
            || !SameDictionary(_execution.Headers, execution.Headers) || !SameDictionary(_execution.Metadata, execution.Metadata)
            || execution.MaxRetryDelayMs != _execution.MaxRetryDelayMs || execution.StreamSetupTimeoutMs != _execution.StreamSetupTimeoutMs
            || execution.StreamIdleTimeoutMs != _execution.StreamIdleTimeoutMs)
            throw new ProviderPreparationException();
    }

    private static bool SameDictionary<T>(Dictionary<string,T>? expected, Dictionary<string,T>? actual)
        => expected is null ? actual is null : actual is not null && expected.Count == actual.Count
            && expected.All(item => actual.TryGetValue(item.Key, out var value) && EqualityComparer<T>.Default.Equals(item.Value, value));

    /// <summary>Invalidates only this binding and its requests. The admitted run retains and releases the private resolution lease.</summary>
    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
    /// <inheritdoc/>
    public override string ToString() => "Prepared provider invocation";
}
