using BotNexus.Agent.Providers.Core.AccountUsage;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace BotNexus.Gateway.Api.Controllers;

/// <summary>
/// Admin-only provider account quota: the locally cached state and an explicitly requested refresh,
/// for whichever provider reports on the requested instance.
/// </summary>
[ApiController]
[Route("api/providers/quota")]
[Produces("application/json")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ProviderQuotaController(ProviderAccountUsageSources sources) : ControllerBase
{
    private bool IsAdmin => HttpContext?.Items.TryGetValue(GatewayAuthMiddleware.CallerIdentityItemKey, out var caller) == true &&
        caller is GatewayCallerIdentity { IsAdmin: true };

    /// <summary>Returns local cached state immediately; never fetches from the provider.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <param name="instance">The configured instance; the default instance when omitted.</param>
    [HttpGet]
    [ProducesResponseType<ProviderAccountQuotaState>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public IActionResult GetQuota(CancellationToken cancellationToken, [FromQuery] string? instance = null)
    {
        if (!IsAdmin) return StatusCode(StatusCodes.Status403Forbidden);
        cancellationToken.ThrowIfCancellationRequested();
        var (source, resolved) = sources.Snapshot().Resolve(instance);
        return Ok(source.ReadQuota(resolved));
    }

    /// <summary>Requests a single bounded refresh; concurrent requests do not queue.</summary>
    /// <param name="cancellationToken">Cancels the refresh.</param>
    /// <param name="instance">The configured instance; the default instance when omitted.</param>
    /// <param name="force">Whether to refresh before a cached success expires.</param>
    [HttpPost("refresh")]
    [ProducesResponseType<ProviderAccountQuotaState>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> RefreshQuota(CancellationToken cancellationToken, [FromQuery] string? instance = null, [FromQuery] bool force = false)
    {
        if (!IsAdmin) return StatusCode(StatusCodes.Status403Forbidden);
        var (source, resolved) = sources.Snapshot().Resolve(instance);
        return Ok(await source.RefreshQuotaAsync(resolved, force, cancellationToken).ConfigureAwait(false));
    }
}
