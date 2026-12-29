using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Abstractions.Security;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.OpenAI;

/// <summary>
/// Contributes the OpenAI Chat Completions and Responses transports over the host's shared provider
/// HTTP client.
/// </summary>
/// <param name="httpClients">Creates the host's provider HTTP clients.</param>
/// <param name="loggerFactory">Creates the transports' loggers.</param>
/// <param name="secretRedactor">Scrubs credentials from provider error text, when the host has one.</param>
public sealed class OpenAIApiProviderContributor(
    IProviderHttpClientFactory httpClients,
    ILoggerFactory loggerFactory,
    ISecretRedactor? secretRedactor = null) : IApiProviderContributor
{
    /// <inheritdoc />
    public IReadOnlyList<IApiProvider> CreateApiProviders()
    {
        var httpClient = httpClients.CreateClient(IProviderHttpClientFactory.DefaultClientName);
        return
        [
            new OpenAICompletionsProvider(httpClient, loggerFactory.CreateLogger<OpenAICompletionsProvider>(), secretRedactor),
            new OpenAIResponsesProvider(httpClient, loggerFactory.CreateLogger<OpenAIResponsesProvider>(), secretRedactor),
        ];
    }
}
