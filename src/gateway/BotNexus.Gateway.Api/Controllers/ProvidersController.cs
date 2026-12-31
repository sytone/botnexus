using BotNexus.Agent.Providers.Core.AccountUsage;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
namespace BotNexus.Gateway.Api.Controllers;
/// <summary>
/// REST API for available LLM providers and their health status.
/// </summary>
[ApiController]
[Route("api/providers")]
public sealed class ProvidersController : ControllerBase
{
    private readonly IModelFilter _modelFilter;
    private readonly IProviderHealthCheck? _healthCheck;
    private readonly IOptionsMonitor<PlatformConfig>? _platformConfig;
    private readonly ConfigDefinedModelRegistryReconciler? _configModelReconciler;
    private readonly IReadOnlyList<IProviderAccountUsageSource> _usageSources;

    /// <inheritdoc cref="ProvidersController"/>
    /// <param name="modelFilter">The providers visible to callers.</param>
    /// <param name="healthCheck">Checks a provider's credentials and catalogue.</param>
    /// <param name="platformConfig">The configured provider instances and their types.</param>
    /// <param name="configModelReconciler">Reports config revisions the registry rejected.</param>
    /// <param name="usageSources">
    /// The providers' instance contracts; an unconfigured instance key one of them serves (such as a
    /// provider's legacy alias) reports that provider's type.
    /// </param>
    public ProvidersController(
        IModelFilter modelFilter,
        IProviderHealthCheck? healthCheck = null,
        IOptionsMonitor<PlatformConfig>? platformConfig = null,
        ConfigDefinedModelRegistryReconciler? configModelReconciler = null,
        IEnumerable<IProviderAccountUsageSource>? usageSources = null)
    {
        _modelFilter = modelFilter ?? throw new ArgumentNullException(nameof(modelFilter));
        _healthCheck = healthCheck;
        _platformConfig = platformConfig;
        _configModelReconciler = configModelReconciler;
        _usageSources = usageSources?.ToList() ?? [];
    }

    /// <summary>
    /// Get all available providers.
    /// </summary>
    [HttpGet]
    public ActionResult<IEnumerable<ProviderInfo>> GetProviders()
    {
        var configuredProviders = _platformConfig?.CurrentValue.Providers;
        var providers = _modelFilter.GetProviders()
            .Select(provider => new ProviderInfo(
                Name: provider,
                ProviderId: provider,
                Id: provider,
                Type: ResolveProviderType(provider, configuredProviders, _usageSources)))
            .ToList();
        return Ok(providers);
    }

    private static string ResolveProviderType(
        string providerInstance,
        IReadOnlyDictionary<string, ProviderConfig>? configuredProviders,
        IReadOnlyList<IProviderAccountUsageSource> usageSources)
    {
        if (configuredProviders is not null &&
            configuredProviders.TryGetValue(providerInstance, out var providerConfig) &&
            !string.IsNullOrWhiteSpace(providerConfig.Type))
        {
            return providerConfig.Type;
        }

        return usageSources.FirstOrDefault(source => source.Serves(providerInstance))?.ProviderType ?? providerInstance;
    }

    /// <summary>
    /// Check health of a specific provider. Validates credential availability
    /// and model registration.
    /// </summary>
    /// <param name="id">Provider instance identifier (e.g. "anthropic", "openai").</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Health status with latency, model count, and credential state.</returns>
    [HttpGet("{id}/health")]
    [ProducesResponseType(typeof(ProviderHealthResponse), 200)]
    [ProducesResponseType(typeof(ProviderHealthResponse), 503)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> CheckHealth(string id, CancellationToken cancellationToken)
    {
        if (_healthCheck is null)
        {
            return NotFound("Provider health check service not available.");
        }

        // A rejected config revision can leave the provider absent from the live registry or retain
        // its previous catalogue. Surface that activation result before ordinary registry health so
        // persistence is never mistaken for readiness.
        if (_configModelReconciler?.GetActivationFailure(id) is { } activationFailure)
        {
            return StatusCode(503, new ProviderHealthResponse
            {
                ProviderId = id,
                Status = "activation_failed",
                LatencyMs = 0,
                CheckedAt = DateTimeOffset.UtcNow,
                Models = 0,
                HasCredentials = false,
                Error = activationFailure
            });
        }

        // Verify provider exists in the registry
        var providers = _modelFilter.GetProviders();
        if (!providers.Contains(id, StringComparer.OrdinalIgnoreCase))
        {
            return NotFound($"Provider '{id}' not found.");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        ProviderHealthResult result;
        try
        {
            result = await _healthCheck.CheckAsync(id, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            result = new ProviderHealthResult(
                id,
                ProviderHealthStatus.Unhealthy,
                10_000,
                DateTimeOffset.UtcNow,
                0,
                false,
                "Health check timed out after 10 seconds.");
        }

        var response = new ProviderHealthResponse
        {
            ProviderId = result.ProviderId,
            Status = result.Status.ToString().ToLowerInvariant(),
            LatencyMs = result.LatencyMs,
            CheckedAt = result.CheckedAt,
            Models = result.ModelCount,
            HasCredentials = result.HasCredentials,
            Error = result.Error
        };

        return result.Status == ProviderHealthStatus.Healthy
            ? Ok(response)
            : StatusCode(503, response);
    }
}
/// <summary>
/// Provider information for WebUI dropdown.
/// </summary>
/// <param name="Name">Display name of the provider.</param>
/// <param name="ProviderId">Provider identifier.</param>
/// <param name="Id">Provider-instance identifier (alias for providerId).</param>
/// <param name="Type">Built-in provider type implemented by the instance.</param>
public sealed record ProviderInfo(
    string Name,
    string ProviderId,
    string Id,
    string Type
);

/// <summary>
/// Response DTO for provider health check endpoint.
/// </summary>
public sealed class ProviderHealthResponse
{
    /// <summary>Provider identifier.</summary>
    public required string ProviderId { get; init; }
    /// <summary>Health status: healthy, unhealthy, or unknown.</summary>
    public required string Status { get; init; }
    /// <summary>Time taken for the health check in milliseconds.</summary>
    public required long LatencyMs { get; init; }
    /// <summary>When the check was performed.</summary>
    public required DateTimeOffset CheckedAt { get; init; }
    /// <summary>Number of models registered for this provider.</summary>
    public required int Models { get; init; }
    /// <summary>Whether valid credentials could be resolved.</summary>
    public required bool HasCredentials { get; init; }
    /// <summary>Error details if unhealthy, null otherwise.</summary>
    public string? Error { get; init; }
}