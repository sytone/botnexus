using BotNexus.Agent.Providers.Core.Models;
namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Sealed opaque host-approved binding. Resolver output or public headers cannot manufacture this object.</summary>
public sealed class PreparedProviderInvocation : IDisposable
{
    private readonly ProviderModelResolution _resolution;
    private readonly ProviderInvocationRun _run;
    private readonly PreparedInvocationValidator _validator;
    private int _disposed;
    private PreparedProviderInvocation(ProviderModelResolution resolution, ProviderInvocationRun run, PreparedInvocationValidator validator)
    { _resolution = resolution; _run = run; _validator = validator; }
    internal static PreparedProviderInvocation Bind(ProviderModelResolution resolution, ProviderInvocationRun run, PreparedInvocationValidator validator)
        => new(resolution, run, validator);
    /// <summary>Trusted loop pipeline mints a reference for concrete request input and generation intent.</summary>
    public PreparedProviderRequest CreateRequest(Context context, GenerationOptions generation)
    {
        if (!_run.IsActive || Volatile.Read(ref _disposed) != 0) throw new ProviderPreparationException();
        return new(this, context, generation);
    }
    /// <summary>Revalidates actual model/request pair and live host/lease policy; later adapters call again at final send.</summary>
    public async ValueTask ValidateAsync(LlmModel model, Context context, GenerationOptions generation,
        ProviderExecutionOptions? execution, PreparedProviderRequest? request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidatePair(model, context, generation, request);
        await _validator(execution, cancellationToken).ConfigureAwait(false);
        if (_resolution.Lease is { } lease) await lease.ValidateAsync(execution, cancellationToken).ConfigureAwait(false);
        if (!_run.IsActive || Volatile.Read(ref _disposed) != 0) throw new ProviderPreparationException();
    }
    internal void ValidatePair(LlmModel model, Context context, GenerationOptions generation, PreparedProviderRequest? request)
    {
        if (!_run.IsActive || Volatile.Read(ref _disposed) != 0 || request is null || !ReferenceEquals(request.Invocation, this)
            || !ReferenceEquals(request.Context, context) || !ReferenceEquals(model.PreparedOrigin, _resolution.Origin)
            || model.Id != _resolution.Model.Id || model.Api != _resolution.Model.Api || model.Provider != _resolution.Model.Provider
            || model.BaseUrl != _resolution.Model.BaseUrl || generation.MaxTokens != request.Generation.MaxTokens
            || generation.ToolChoiceMode != request.Generation.ToolChoiceMode || generation.Reasoning != request.Generation.Reasoning)
            throw new ProviderPreparationException();
    }
    /// <summary>Invalidates the binding and disposes its private lease.</summary>
    public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) _resolution.Lease?.Dispose(); }
    /// <inheritdoc/>
    public override string ToString() => "Prepared provider invocation";
}
