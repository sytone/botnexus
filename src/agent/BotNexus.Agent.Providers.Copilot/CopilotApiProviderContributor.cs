using BotNexus.Agent.Providers.Copilot.Completions;
using BotNexus.Agent.Providers.Copilot.Fusion;
using BotNexus.Agent.Providers.Copilot.Headers;
using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Copilot.Responses;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;
using BotNexus.Gateway.Abstractions.Security;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// Contributes the Copilot Messages, Completions and Responses transports and Fusion routing. All
/// of them send through the redirect-refusing Copilot client and report quota response headers to
/// the shared <see cref="CopilotHeaderQuotaStore"/>.
/// </summary>
public sealed class CopilotApiProviderContributor : IApiProviderContributor
{
    private readonly IProviderHttpClientFactory _httpClients;
    private readonly CopilotHeaderQuotaStore _headerSink;
    private readonly ModelRegistry _models;
    private readonly IProviderInstanceSource _instances;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IChatCompletionsCompatDefaults[] _compatDefaults;
    private readonly IToolCallIdLengthLimit[] _toolCallIdLimits;
    private readonly ISecretRedactor? _secretRedactor;

    /// <summary>Creates the contributor over the host's provider-neutral ports.</summary>
    /// <param name="httpClients">Creates the Copilot HTTP client registered by <see cref="CopilotProviderModule"/>.</param>
    /// <param name="headerSink">Receives quota observations from response headers.</param>
    /// <param name="models">Resolves the concrete model a Fusion request routes to (#5179).</param>
    /// <param name="instances">The configured provider instances, read for each instance's authority.</param>
    /// <param name="loggerFactory">Creates the transports' loggers.</param>
    /// <param name="compatDefaults">Provider-declared Chat Completions wire quirks per endpoint.</param>
    /// <param name="toolCallIdLimits">Provider-declared maximum tool-call id lengths.</param>
    /// <param name="secretRedactor">Scrubs credentials from provider error text, when the host has one.</param>
    public CopilotApiProviderContributor(
        IProviderHttpClientFactory httpClients,
        CopilotHeaderQuotaStore headerSink,
        ModelRegistry models,
        IProviderInstanceSource instances,
        ILoggerFactory loggerFactory,
        IEnumerable<IChatCompletionsCompatDefaults> compatDefaults,
        IEnumerable<IToolCallIdLengthLimit> toolCallIdLimits,
        ISecretRedactor? secretRedactor = null)
    {
        ArgumentNullException.ThrowIfNull(httpClients);
        ArgumentNullException.ThrowIfNull(headerSink);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(compatDefaults);
        ArgumentNullException.ThrowIfNull(toolCallIdLimits);
        _httpClients = httpClients;
        _headerSink = headerSink;
        _models = models;
        _instances = instances;
        _loggerFactory = loggerFactory;
        _compatDefaults = compatDefaults.ToArray();
        _toolCallIdLimits = toolCallIdLimits.ToArray();
        _secretRedactor = secretRedactor;
    }

    /// <inheritdoc />
    public IReadOnlyList<IApiProvider> CreateApiProviders()
    {
        var httpClient = _httpClients.CreateClient(CopilotHttpClient.Name);
        return
        [
            new CopilotMessagesProvider(httpClient, _secretRedactor, _headerSink),
            new CopilotCompletionsProvider(httpClient, _loggerFactory.CreateLogger<CopilotCompletionsProvider>(), _secretRedactor, _headerSink, _compatDefaults, _toolCallIdLimits),
            new CopilotResponsesProvider(httpClient, _loggerFactory.CreateLogger<CopilotResponsesProvider>(), _secretRedactor, _headerSink),
            // #4789: Fusion's routing endpoint is checked against the instance's configured
            // authority, so a GHE.com instance only ever routes on its own tenant.
            new CopilotFusionProvider(
                httpClient,
                _models.GetModel,
                _loggerFactory.CreateLogger<CopilotFusionProvider>(),
                authorityLookup: instance => CopilotProviderInstances.ConfiguredAuthority(_instances.GetConfiguredProviderInstances(), instance)),
        ];
    }
}
