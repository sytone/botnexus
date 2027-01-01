using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.Logging;
using BotNexus.Agent.Providers.Core.Resilience;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Extensions;

/// <summary>
/// Owns the HTTP pipeline every provider request flows through: exceptional diagnostics, transient
/// retry, request logging and usage metering. Provider packages never build this pipeline; they use
/// the shared client or register a named client through
/// <see cref="IProviderModuleBuilder.AddProviderHttpClient"/>, which attaches the same handlers.
/// </summary>
public static class ProviderHttpPipelineServiceCollectionExtensions
{
    /// <summary>
    /// Registers the provider handlers, the shared provider client
    /// (<see cref="IProviderHttpClientFactory.DefaultClientName"/>) and the
    /// <see cref="IProviderHttpClientFactory"/> providers resolve clients through. Idempotent.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddProviderHttpPipeline(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(d => d.ServiceType == typeof(IProviderHttpClientFactory)))
            return services;

        services.AddSingleton<IProviderHttpClientFactory, HostProviderHttpClientFactory>();

        // Provider usage: rate-limit headroom captured off every provider response, plus the observed
        // burn derived from it. Singleton because the whole point is a live rolling view held across
        // requests; nothing here is persisted (see ProviderUsageStore for why).
        services.TryAddSingleton<IProviderUsageStore, ProviderUsageStore>();
        // Rate-limit capture attributes hosts and reads headers through provider contracts.
        services.TryAddSingleton<ProviderHostResolver>();
        services.TryAddSingleton<RateLimitHeaderReader>();
        services.TryAddTransient<ProviderRateLimitHandler>();

        services.AddHttpClient();
        services.TryAddTransient<ProviderExceptionalDiagnosticsHandler>();
        services.TryAddTransient<ProviderLoggingHandler>(sp =>
        {
            // Always wire the gateway's shared SecretRedactor into the handler so that any API key or
            // token that leaks into a request/response body (not just the well-known auth headers) is
            // scrubbed before it is written to the logs. Redaction is applied unconditionally whenever
            // the handler logs; the config flag below only controls whether the handler logs at all.
            var redactor = sp.GetService<ISecretRedactor>();
            // #3282: the flag is captured as a PREDICATE over the live options monitor, not as a bool.
            // Reading it here would freeze the operator's choice at DI-construction time, which is exactly
            // the restart requirement this indirection removes.
            var configMonitor = sp.GetService<IOptionsMonitor<PlatformConfig>>();
            return new ProviderLoggingHandler(
                sp.GetRequiredService<ILogger<ProviderLoggingHandler>>(),
                redactor is null ? null : redactor.Redact,
                () => configMonitor?.CurrentValue?.Gateway?.EnableProviderRequestLogging == true);
        });

        services.AddProviderHttpClient(IProviderHttpClientFactory.DefaultClientName, new ProviderHttpClientOptions());
        // AddHttpClient() registers a transient unnamed HttpClient with the framework defaults; direct
        // HttpClient consumers must instead get the shared provider client and its handlers.
        services.Replace(ServiceDescriptor.Singleton<HttpClient>(sp =>
            sp.GetRequiredService<IProviderHttpClientFactory>().CreateClient(IProviderHttpClientFactory.DefaultClientName)));
        return services;
    }

    /// <summary>
    /// Registers a named client carrying the provider handlers, shaped by <paramref name="options"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The client name.</param>
    /// <param name="options">The client's timeout and optional primary handler.</param>
    public static IServiceCollection AddProviderHttpClient(this IServiceCollection services, string name, ProviderHttpClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(options);

        var builder = services.AddHttpClient(name, client => client.Timeout = options.Timeout);
        if (options.PrimaryHandlerFactory is { } primaryHandler)
            builder.ConfigurePrimaryHttpMessageHandler(primaryHandler);

        builder
            .AddHttpMessageHandler<ProviderExceptionalDiagnosticsHandler>()
            .AddHttpMessageHandler(sp =>
                // Retry transient provider transport failures (notably HTTP 421 Misdirected Request)
                // inside the terminal exceptional-diagnostics handler, so exhausted retries produce one
                // payload-free event before they are converted into exceptions/empty responses.
                // Benefits every provider that flows through the provider clients, including the
                // session compaction summary call.
                new TransientHttpRetryHandler(
                    sp.GetService<ILoggerFactory>()?.CreateLogger<TransientHttpRetryHandler>()))
            // #3282: attached UNCONDITIONALLY. IHttpClientFactory caches this pipeline for the named
            // client's handler lifetime, so any branch taken here is permanent until restart. The
            // handler itself re-reads the config flag and the Debug level on every request, which is
            // what makes `botnexus config set gateway.enableProviderRequestLogging true` take effect
            // on a live gateway.
            .AddHttpMessageHandler(sp => sp.GetRequiredService<ProviderLoggingHandler>())
            // Innermost of the provider handlers, deliberately: the retry handler invokes this inner
            // pipeline once per HTTP wire attempt, so usage records every response, including
            // intermediate retriable failures. Transport exceptions have no response and are
            // therefore not observed.
            .AddHttpMessageHandler(sp => sp.GetRequiredService<ProviderRateLimitHandler>());
        // Wrap the transport itself so additional handlers and factory logging cannot run
        // between the final lifetime check and dispatch. Preserve the configured transport.
        services.PostConfigure<HttpClientFactoryOptions>(name, clientOptions =>
            clientOptions.HttpMessageHandlerBuilderActions.Add(pipeline =>
                pipeline.PrimaryHandler = new DispatchValidationHandler { InnerHandler = pipeline.PrimaryHandler }));
        return services;
    }

    private sealed class DispatchValidationHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Options.TryGetValue(TransientHttpRetryHandler.ValidateAttempt, out var validate))
                validate();
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class HostProviderHttpClientFactory(IHttpClientFactory httpClientFactory) : IProviderHttpClientFactory
    {
        public HttpClient CreateClient(string name) => httpClientFactory.CreateClient(name);
    }
}
