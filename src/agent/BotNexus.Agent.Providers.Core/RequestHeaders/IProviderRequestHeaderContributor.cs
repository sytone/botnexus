using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Core.RequestHeaders;

/// <summary>
/// Adds headers a provider's service requires on a request that another package's wire transport
/// sends, for example the dynamic headers a provider expects when one of its models is driven
/// through a shared OpenAI or Anthropic wire format. Transports apply every registered contributor
/// to each outgoing request at the point where they add their own model-dependent headers, so the
/// transport package never names the provider whose headers it carries.
/// </summary>
/// <remarks>
/// Runs on every request: implementations must return immediately, without allocating, for models
/// they do not own.
/// </remarks>
public interface IProviderRequestHeaderContributor : IProviderContract
{
    /// <summary>
    /// Adds this provider's headers to <paramref name="request"/> when <paramref name="model"/>
    /// belongs to it; otherwise does nothing.
    /// </summary>
    /// <param name="request">The outgoing request.</param>
    /// <param name="model">The model the request targets.</param>
    /// <param name="messages">The conversation messages the request carries.</param>
    void Contribute(HttpRequestMessage request, LlmModel model, IReadOnlyList<Message> messages);
}
