using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.RequestHeaders;
using BotNexus.Agent.Providers.Core.Streaming;
using BotNexus.Gateway.Abstractions.Security;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.OpenAI;

/// <summary>
/// Contributes the OpenAI Chat Completions and Responses transports over the host's shared provider
/// HTTP client.
/// </summary>
/// <param name="httpClients">Creates the host's provider HTTP clients.</param>
/// <param name="loggerFactory">Creates the transports' loggers.</param>
/// <param name="headerContributors">Provider-declared headers the shared transports apply to every request.</param>
/// <param name="compatDefaults">Provider-declared Chat Completions wire quirks per endpoint.</param>
/// <param name="toolCallIdLimits">Provider-declared maximum tool-call id lengths.</param>
/// <param name="secretRedactor">Scrubs credentials from provider error text, when the host has one.</param>
public sealed class OpenAIApiProviderContributor(
    IProviderHttpClientFactory httpClients,
    ILoggerFactory loggerFactory,
    IEnumerable<IProviderRequestHeaderContributor> headerContributors,
    IEnumerable<IChatCompletionsCompatDefaults> compatDefaults,
    IEnumerable<IToolCallIdLengthLimit> toolCallIdLimits,
    ISecretRedactor? secretRedactor = null) : IApiProviderContributor
{
    /// <inheritdoc />
    public IReadOnlyList<IApiProvider> CreateApiProviders()
    {
        var httpClient = httpClients.CreateClient(IProviderHttpClientFactory.DefaultClientName);
        return
        [
            new OpenAICompletionsProvider(httpClient, loggerFactory.CreateLogger<OpenAICompletionsProvider>(), secretRedactor, headerContributors, compatDefaults, toolCallIdLimits),
            new OpenAIResponsesProvider(httpClient, loggerFactory.CreateLogger<OpenAIResponsesProvider>(), secretRedactor, headerContributors),
        ];
    }
}
