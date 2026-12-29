namespace BotNexus.Agent.Providers.Core.Streaming;

/// <summary>
/// Declares the longest tool-call id a provider accepts, so the shared Chat Completions converter can
/// shorten an id carried over from another model without Providers.Core naming the provider.
/// </summary>
/// <remarks>
/// When several registered limits apply to one provider the shortest wins, so the result does not
/// depend on registration order. Called while converting each foreign tool call, so implementations
/// must be allocation-free.
/// </remarks>
public interface IToolCallIdLengthLimit : IProviderContract
{
    /// <summary>
    /// Returns the maximum tool-call id length <paramref name="targetProviderId"/> accepts, or
    /// <c>null</c> when this package sets no limit for it.
    /// </summary>
    /// <param name="targetProviderId">The provider id of the model that will receive the request.</param>
    int? MaxLengthFor(string targetProviderId);
}
