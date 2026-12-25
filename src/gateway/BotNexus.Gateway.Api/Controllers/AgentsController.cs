using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Cron;
using BotNexus.Domain.World;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Api.Models;
using BotNexus.Gateway.Api.Services;
using BotNexus.Gateway.Contracts.Agents;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Extensions;
using BotNexus.Gateway.Abstractions.Extensions;
using BotNexus.Gateway.Webhooks;
using BotNexus.Domain.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Api.Controllers;

/// <summary>
/// REST API for agent registration and lifecycle management.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public sealed class AgentsController : ControllerBase
{
    private readonly ISessionCompactionDiagnostics? _compactionDiagnostics;
    private readonly ISessionStore? _sessions;
    private readonly IConversationStore? _conversations;
    private readonly IAgentRegistry _registry;
    private readonly IAgentSupervisor _supervisor;
    private readonly IAgentConfigurationWriter _configurationWriter;
    private readonly IReadOnlyList<IAgentChangeNotifier> _agentChangeNotifiers;
    private readonly IHeartbeatProvisioner? _heartbeatProvisioner;
    private readonly ISkillReviewProvisioner? _skillReviewProvisioner;
    private readonly IAgentWebhookProvisioner? _webhookProvisioner;
    private readonly ILogger<AgentsController> _logger;
    private readonly AgentLifecycleService _lifecycle;
    private readonly ModelRegistry? _modelRegistry;

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentsController"/> class.
    /// </summary>
    public AgentsController(
        IAgentRegistry registry,
        IAgentSupervisor supervisor,
        IAgentConfigurationWriter configurationWriter,
        IEnumerable<IAgentChangeNotifier>? agentChangeNotifiers = null,
        IHeartbeatProvisioner? heartbeatProvisioner = null,
        ISkillReviewProvisioner? skillReviewProvisioner = null,
        ModelRegistry? modelRegistry = null,
        ILogger<AgentsController>? logger = null,
        IAgentWebhookProvisioner? webhookProvisioner = null,
        IExtensionLoader? extensionLoader = null,
        ISessionStore? sessions = null,
        IConversationStore? conversations = null,
        ISessionCompactionDiagnostics? compactionDiagnostics = null,
        IOptionsMonitor<PlatformConfig>? platformConfig = null)
    {
        _modelRegistry = modelRegistry;
        _compactionDiagnostics = compactionDiagnostics;
        _sessions = sessions;
        _conversations = conversations;
        _registry = registry;
        _supervisor = supervisor;
        _configurationWriter = configurationWriter;
        _agentChangeNotifiers = agentChangeNotifiers?.ToArray() ?? [];
        _heartbeatProvisioner = heartbeatProvisioner;
        _skillReviewProvisioner = skillReviewProvisioner;
        _webhookProvisioner = webhookProvisioner;
        _logger = logger ?? NullLogger<AgentsController>.Instance;
        _lifecycle = new AgentLifecycleService(registry, configurationWriter, _agentChangeNotifiers, heartbeatProvisioner, skillReviewProvisioner, webhookProvisioner, NullLogger<AgentLifecycleService>.Instance, modelRegistry, extensionLoader, platformConfig);
    }

    /// <summary>
    /// Lists registered agents. By default returns only first-class, user-facing agents:
    /// runtime-spawned sub-agents (<see cref="AgentKind.SubAgent"/>) and built-in platform
    /// archetype agents (<c>metadata.builtin == true</c>) are excluded so the portal agent
    /// picker is not cluttered with infrastructure descriptors.
    /// </summary>
    /// <param name="includeSubAgents">
    /// When <c>true</c>, include runtime-spawned sub-agent descriptors (e.g. "Farnsworth (coder)").
    /// These are ephemeral children created via <c>spawn_subagent</c> and are hidden by default.
    /// Useful for diagnostics / observability of what sub-agents exist.
    /// </param>
    /// <param name="includeBuiltin">
    /// When <c>true</c>, include built-in platform archetype agents (researcher, coder, planner,
    /// reviewer, writer, analyst). These are spawn/converse targets rather than top-level
    /// user-created agents and are hidden by default.
    /// </param>
    /// <param name="includeDisabled">Include disabled registrations for management, not runtime picking.</param>
    /// <remarks>
    /// #2755: this endpoint returns the lean <see cref="AgentListItem"/> projection, not the full
    /// <see cref="AgentDescriptor"/>. The domain model was previously serialised directly, putting 36
    /// properties per agent on the portal's cold-boot path where consumers read at most seven, and
    /// broadcasting <c>systemContext</c>/<c>fileAccess</c>/<c>toolPolicy</c>/<c>extensionConfig</c> on a
    /// call that is unauthenticated by default (#506). Clients needing the full shape use
    /// <c>GET /api/agents/{agentId}</c>.
    /// </remarks>
    [HttpGet]
    public ActionResult<IReadOnlyList<AgentListItem>> List(
        [FromQuery] bool includeSubAgents = false,
        [FromQuery] bool includeBuiltin = false,
        [FromQuery] bool includeDisabled = false)
    {
        var agents = _registry.GetAll(includeDisabled)
            .Where(a => includeSubAgents || a.Kind != AgentKind.SubAgent)
            .Where(a => includeBuiltin || !a.IsBuiltIn)
            .Select(AgentListItem.FromDescriptor)
            .ToList();
        return Ok(agents);
    }

    /// <summary>Gets a specific agent by ID.</summary>
    [HttpGet("{agentId}")]
    public ActionResult<AgentDescriptor> Get(string agentId)
    {
        if (!TryParseAgentId(agentId, out var typedAgentId, out var error))
            return BadRequest(new { error });
        var descriptor = _registry.Get(typedAgentId!.Value, includeDisabled: true);
        return descriptor is not null ? Ok(descriptor) : NotFound();
    }

    /// <summary>
    /// Parses a route-supplied agent id, turning a blank-after-normalization or over-long value
    /// into a 400 rather than the 500 that <see cref="AgentId.From(string)"/> would produce.
    /// </summary>
    /// <remarks>
    /// <see cref="AgentId"/> trims its input and rejects whitespace, so a route segment of
    /// <c>"%20"</c> is non-empty on the wire but blank after normalization. Left unguarded that
    /// throws out of the action and surfaces as an unhandled 500 - a validation failure reported
    /// as a server fault. Length is bounded here for the same reason
    /// <c>AgentDescriptorValidator</c> bounds it on the body: the id becomes a URL path segment
    /// and a downstream key.
    /// </remarks>
    private static bool TryParseAgentId(string? agentId, out AgentId? typedAgentId, out string? error)
    {
        typedAgentId = null;

        if (string.IsNullOrWhiteSpace(agentId))
        {
            error = "Agent id is required and must not be blank after trimming.";
            return false;
        }

        if (agentId.Trim().Length > BotNexus.Gateway.Agents.AgentDescriptorValidator.MaxAgentIdLength)
        {
            error = $"Agent id must be {BotNexus.Gateway.Agents.AgentDescriptorValidator.MaxAgentIdLength} characters or fewer.";
            return false;
        }

        typedAgentId = AgentId.From(agentId);
        error = null;
        return true;
    }

    /// <summary>
    /// Registers a new agent.
    /// </summary>
    /// <remarks>
    /// #2065: the create path is failure-atomic. The candidate descriptor is fully validated,
    /// then persisted to <c>config.json</c> <b>before</b> the in-memory registry is mutated, so a
    /// disk failure leaves no runtime/config divergence. If heartbeat or skill provisioning fails
    /// after the registry commit, the registry entry and the freshly-written config are rolled
    /// back (compensation) so the partial lifecycle effect is undone.
    /// </remarks>
    [HttpPost]
    public async Task<ActionResult> Register([FromBody] AgentDescriptor descriptor, CancellationToken cancellationToken)
    {
        try
        {
            var applied = await _lifecycle.ApplyAsync(AgentProposalKind.Create, descriptor, cancellationToken);
            return CreatedAtAction(nameof(Get), new { agentId = applied.AgentId }, applied);
        }
        catch (AgentLifecycleException ex) { return LifecycleError(ex); }
    }

    /// <summary>
    /// Grants or configures one extension for an agent without requiring clients to round-trip the
    /// complete descriptor. The extension object is replaced atomically; every unrelated agent
    /// property and extension entry is copied from the currently registered descriptor.
    /// </summary>
    [HttpPut("{agentId}/extensions/{extensionId}")]
    [ProducesResponseType(typeof(AgentDescriptor), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AgentDescriptor>> PutExtensionConfig(
        string agentId,
        string extensionId,
        [FromBody] System.Text.Json.JsonElement config,
        CancellationToken cancellationToken)
    {
        if (!TryParseAgentId(agentId, out var typedAgentId, out var routeError))
            return BadRequest(new { error = routeError });
        if (string.IsNullOrWhiteSpace(extensionId) || extensionId.Length > 128)
            return BadRequest(new { error = "Extension ID must be between 1 and 128 characters." });
        if (config.ValueKind != System.Text.Json.JsonValueKind.Object)
            return BadRequest(new { error = "Extension configuration must be a JSON object." });

        var previous = _registry.Get(typedAgentId!.Value, includeDisabled: true);
        if (previous is null)
            return NotFound();

        var extensions = new Dictionary<string, System.Text.Json.JsonElement>(
            previous.ExtensionConfig,
            StringComparer.OrdinalIgnoreCase)
        {
            [extensionId] = config.Clone()
        };
        return await Update(
            agentId,
            previous with { ExtensionConfig = extensions },
            cancellationToken);
    }

    /// <summary>
    /// Revokes one extension grant without changing any unrelated agent property or extension.
    /// </summary>
    [HttpDelete("{agentId}/extensions/{extensionId}")]
    [ProducesResponseType(typeof(AgentDescriptor), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AgentDescriptor>> DeleteExtensionConfig(
        string agentId,
        string extensionId,
        CancellationToken cancellationToken)
    {
        if (!TryParseAgentId(agentId, out var typedAgentId, out var routeError))
            return BadRequest(new { error = routeError });
        if (string.IsNullOrWhiteSpace(extensionId) || extensionId.Length > 128)
            return BadRequest(new { error = "Extension ID must be between 1 and 128 characters." });

        var previous = _registry.Get(typedAgentId!.Value, includeDisabled: true);
        if (previous is null)
            return NotFound();

        var extensions = new Dictionary<string, System.Text.Json.JsonElement>(
            previous.ExtensionConfig,
            StringComparer.OrdinalIgnoreCase);
        extensions.Remove(extensionId);
        return await Update(
            agentId,
            previous with { ExtensionConfig = extensions },
            cancellationToken);
    }

    /// <summary>
    /// Updates an existing agent descriptor.
    /// </summary>
    /// <remarks>
    /// #2065: the update path is failure-atomic. The candidate descriptor is validated, then
    /// persisted before the registry is mutated. If persistence fails the registry keeps the
    /// previous descriptor; if provisioning fails after the registry commit both the registry and
    /// the config are restored to the previous descriptor.
    /// </remarks>
    [HttpPut("{agentId}")]
    [ProducesResponseType(typeof(AgentDescriptor), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AgentDescriptor>> Update(string agentId, [FromBody] AgentDescriptor descriptor, CancellationToken cancellationToken)
    {
        if (!TryParseAgentId(agentId, out _, out var routeError)) return BadRequest(new { error = routeError });
        if (!string.Equals(agentId, descriptor.AgentId.Value, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = $"Route agentId '{agentId}' does not match payload agentId '{descriptor.AgentId}'." });
        try { return Ok(await _lifecycle.ApplyAsync(AgentProposalKind.Update, descriptor, cancellationToken)); }
        catch (AgentLifecycleException ex) { return LifecycleError(ex); }
    }

    /// <summary>Reads authored operator configuration from the canonical store, not the runtime descriptor.</summary>
    [HttpGet("{agentId}/configuration")]
    public async Task<IActionResult> GetConfiguration(string agentId, [FromServices] PlatformConfigWriter writer, CancellationToken cancellationToken)
    {
        if (!TryParseAgentId(agentId, out var parsed, out var error)) return BadRequest(new { error });
        var key = parsed.GetValueOrDefault().Value;
        var (document, revision) = await writer.ReadDocumentWithRevisionAsync(cancellationToken);
        var storedKey = document.FindEntryKey("agents", key);
        if (storedKey is null || storedKey.Equals("defaults", StringComparison.OrdinalIgnoreCase)) return NotFound();
        var root = new System.Text.Json.Nodes.JsonObject
        {
            ["agents"] = new System.Text.Json.Nodes.JsonObject
            {
                [storedKey] = System.Text.Json.Nodes.JsonNode.Parse(document.DescribeEntry("agents", storedKey) ?? "{}")
            }
        };
        Response.Headers["X-BotNexus-Config-Revision"] = revision;
        Response.Headers.CacheControl = "no-store";
        return Content(root.ReadEditableConfiguration(AgentId.From(storedKey)).ToJsonString(), "application/json");
    }

    /// <summary>Atomically edits only explicitly supplied operator fields.</summary>
    [HttpPatch("{agentId}/configuration")]
    public async Task<IActionResult> PatchConfiguration(string agentId, [FromBody] AgentConfigurationPatch patch, [FromServices] PlatformConfigWriter writer, CancellationToken cancellationToken)
    {
        if (!TryParseAgentId(agentId, out var parsed, out var error)) return BadRequest(new { error });
        var key = parsed.GetValueOrDefault().Value;
        if (key.Equals("defaults", StringComparison.OrdinalIgnoreCase)) return NotFound();
        string? expectedRevision = null;
        if (Request.Headers.TryGetValue("X-BotNexus-Config-Revision", out var revisions))
        {
            if (revisions.Count != 1 || string.IsNullOrWhiteSpace(revisions[0]))
                return BadRequest(new { error = "Supply exactly one nonblank configuration revision." });
            // Tokens are opaque: do not trim, parse, or disclose them in error responses.
            expectedRevision = revisions[0];
        }
        try
        {
            var result = await AgentConfigurationEditor.ApplyWithResultAsync(writer, parsed.GetValueOrDefault(), patch,
                cancellationToken, _modelRegistry, expectedRevision);
            var errors = result.Errors;
            if (errors.Contains("Agent not found.")) return NotFound();
            if (errors.Length > 0) return BadRequest(new { errors });
            return Ok(new { saved = true, warnings = result.Warnings });
        }
        catch (PlatformConfigConcurrencyException)
        {
            return Conflict(new { error = "Configuration has changed. Reload it before saving again." });
        }
    }

    private ActionResult LifecycleError(AgentLifecycleException ex) => ex.Kind switch
    {
        AgentLifecycleFailureKind.Validation => BadRequest(new { error = ex.Message }),
        AgentLifecycleFailureKind.Conflict => Conflict(new { error = ex.Message }),
        AgentLifecycleFailureKind.NotFound => NotFound(),
        _ => Problem(detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError),
    };

    /// <summary>
    /// Unregisters an agent.
    /// </summary>
    /// <remarks>
    /// #2065: the delete path removes the persisted config <b>before</b> dropping the registry
    /// entry, so a disk failure leaves the agent both registered and persisted (consistent) rather
    /// than live-in-registry-only.
    /// </remarks>
    [HttpDelete("{agentId}")]
    public async Task<ActionResult> Unregister(string agentId, CancellationToken cancellationToken)
    {
        if (!TryParseAgentId(agentId, out var parsedAgentId, out var routeError))
            return BadRequest(new { error = routeError });

        var typedAgentId = parsedAgentId!.Value;
        var existingDescriptor = _registry.Get(typedAgentId, includeDisabled: true);

        // 1) Delete config first. If this fails the registry still holds the agent (no divergence).
        try
        {
            await _configurationWriter.DeleteAsync(typedAgentId, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete config for agent {AgentId}; registry unchanged.", agentId);
            return Problem(
                detail: $"Failed to delete agent configuration: {ex.Message}",
                statusCode: StatusCodes.Status500InternalServerError);
        }

        // 2) Drop the registry entry.
        _registry.Unregister(typedAgentId);

        // 3) #3524: reclaim the system cron jobs the platform provisioned for this agent. Best-effort
        // and AFTER the registry commit: the agent is already gone, so a cron-store failure must not
        // turn a successful delete into a 500 and leave the caller believing the agent survived. The
        // worst case of a swallowed failure is the orphaned job we had before this fix, logged loudly.
        await DeprovisionBestEffortAsync(typedAgentId, cancellationToken);

        if (existingDescriptor is not null)
            await NotifyAgentsChangedBestEffortAsync("removed", agentId, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Removes platform-provisioned per-agent cron jobs, never failing the delete.
    /// </summary>
    private async Task DeprovisionBestEffortAsync(AgentId agentId, CancellationToken cancellationToken)
    {
        if (_heartbeatProvisioner is not null)
        {
            try
            {
                await _heartbeatProvisioner.DeprovisionAsync(agentId, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Failed to deprovision heartbeat cron job for deleted agent {AgentId}; the job may be orphaned.",
                    agentId);
            }
        }

        if (_skillReviewProvisioner is not null)
        {
            try
            {
                await _skillReviewProvisioner.DeprovisionAsync(agentId, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Failed to deprovision skill-review cron job for deleted agent {AgentId}; the job may be orphaned.",
                    agentId);
            }
        }

        // #3523: deliberately weaker than the create path. A downstream outage must never block
        // deleting an agent, so the registration removal and the target notification are
        // best-effort; the next startup reconciliation is the recovery path.
        if (_webhookProvisioner is not null)
        {
            try
            {
                await _webhookProvisioner.DeprovisionAsync(agentId, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Failed to deprovision outbound webhook registration for deleted agent {AgentId}.",
                    agentId);
            }
        }
    }

    /// <summary>Gets the status of a running agent instance.</summary>
    [HttpGet("{agentId}/sessions/{sessionId}/status")]
    public ActionResult<AgentInstance> GetInstanceStatus(string agentId, string sessionId)
    {
        var typedAgentId = AgentId.From(agentId);
        var typedSessionId = SessionId.From(sessionId);
        var instance = _supervisor.GetInstance(typedAgentId, typedSessionId);
        return instance is not null ? Ok(instance) : NotFound();
    }

    /// <summary>Lists all active agent instances.</summary>
    [HttpGet("instances")]
    public ActionResult<IReadOnlyList<AgentInstance>> ListInstances() => Ok(_supervisor.GetAllInstances());

    /// <summary>Gets runtime health for active instances of an agent.</summary>
    [HttpGet("{agentId}/health")]
    public async Task<ActionResult<AgentHealthResponse>> GetHealth(string agentId, CancellationToken cancellationToken)
    {
        var typedAgentId = AgentId.From(agentId);
        if (_registry.Get(typedAgentId, includeDisabled: true) is null)
            return NotFound();
        var instances = (_supervisor.GetAllInstances() ?? [])
            .Where(instance => string.Equals(instance.AgentId.Value, agentId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (instances.Count == 0)
            return Ok(new AgentHealthResponse("unknown", typedAgentId, 0));
        if (_supervisor is not IAgentHandleInspector inspector)
            return Ok(new AgentHealthResponse("unknown", typedAgentId, instances.Count));
        var evaluatedCount = 0;
        foreach (var instance in instances)
        {
            var handle = inspector.GetHandle(instance.AgentId, instance.SessionId);
            if (handle is not IHealthCheckable healthCheckable)
                continue;
            evaluatedCount++;
            if (!await healthCheckable.PingAsync(cancellationToken))
                return Ok(new AgentHealthResponse("unhealthy", typedAgentId, instances.Count));
        }
        var status = evaluatedCount > 0 ? "healthy" : "unknown";
        return Ok(new AgentHealthResponse(status, typedAgentId, instances.Count));
    }

    /// <summary>Stops a specific agent instance.</summary>
    [HttpPost("{agentId}/sessions/{sessionId}/stop")]
    public async Task<ActionResult> StopInstance(string agentId, string sessionId, CancellationToken cancellationToken)
    {
        if (_sessions is null)
            return NotFound();
        var clientWriteFailure = await ClientConversationWriteGuard.CheckSessionAsync(this, _conversations,
            await _sessions.GetAsync(SessionId.From(sessionId), cancellationToken), AgentId.From(agentId), cancellationToken);
        if (clientWriteFailure is not null)
            return clientWriteFailure;

        var typedAgentId = AgentId.From(agentId);
        var typedSessionId = SessionId.From(sessionId);
        await _supervisor.StopAsync(typedAgentId, typedSessionId, cancellationToken);
        return NoContent();
    }

    /// <summary>Context summary for a running agent session.</summary>
    /// <remarks>
    /// #3609 (AC4): a <c>404 "No active handle."</c> for a session the store reports as
    /// <c>Active</c> is an <b>expected transient</b>, not an inconsistency. The distinguishing
    /// condition is that the agent handle is an in-memory cache owned by
    /// <c>DefaultAgentSupervisor._instances</c>, whereas <c>sessions.status</c> and
    /// <c>conversations.active_session_id</c> are durable store state. The two are intentionally
    /// decoupled: <c>SessionCompactionCoordinator.CompactAsync</c> evicts the handle via
    /// <c>IAgentSupervisor.StopAsync</c> after every applied compaction (and a gateway restart
    /// clears every handle) without touching the store, because the ordinary inbound path
    /// rebuilds the handle from persisted history on the next message through
    /// <c>IAgentSupervisor.GetOrCreateAsync</c>. So the durable state is authoritative and it is
    /// what DRIVES rehydration - clearing it on eviction would destroy the very state the rebuild
    /// reads.
    /// <para>
    /// Read the 404 as "no agent is resident for this session <i>right now</i>", i.e. diagnostics
    /// are unavailable until the next turn. It is NOT evidence that the session is dead, and it
    /// must not be surfaced to a user as an error. This endpoint deliberately does not create a
    /// handle: minting one to answer a read-only diagnostics call would spawn an agent process as
    /// a side effect of inspecting it.
    /// </para>
    /// </remarks>
    [HttpGet("{agentId}/sessions/{sessionId}/context")]
    public async Task<ActionResult> GetContextAsync(string agentId, string sessionId, CancellationToken cancellationToken = default)
    {
        var handle = GetAgentHandle(agentId, sessionId);
        if (handle is null) return NotFound(NoActiveHandleMessage);
        var inspector = handle as IAgentHandleInspector;
        var diag = inspector?.GetContextDiagnostics();
        if (diag is null) return NotFound("Handle does not support diagnostics.");
        var policy = _compactionDiagnostics is null ? null
            : await _compactionDiagnostics.ResolveAsync(AgentId.From(agentId), SessionId.From(sessionId), cancellationToken);
        return Ok(BuildContextResponse(agentId, sessionId, diag, inspector?.GetContextWindowTokens(),
            inspector?.GetContextBudgetDiagnostics(), policy));
    }

    /// <summary>Legacy synchronous helper for direct callers; HTTP uses fresh asynchronous policy resolution.</summary>
    [NonAction]
    public ActionResult GetContext(string agentId, string sessionId)
    {
        var handle = GetAgentHandle(agentId, sessionId);
        if (handle is null) return NotFound(NoActiveHandleMessage);
        var diag = (handle as IAgentHandleInspector)?.GetContextDiagnostics();
        if (diag is null) return NotFound("Handle does not support diagnostics.");
        var window = (handle as IAgentHandleInspector)?.GetContextWindowTokens();
        var budget = (handle as IAgentHandleInspector)?.GetContextBudgetDiagnostics();
        return Ok(BuildContextResponse(agentId, sessionId, diag, window, budget));
    }

    /// <summary>
    /// #3609 (AC4): the body returned when no agent handle is resident for a session. It states
    /// the condition is transient rather than leaving the caller to infer a dead session from a
    /// bare "No active handle.", which is what made the observed incident look like corruption.
    /// </summary>
    /// <remarks>
    /// Exposed as a <c>public const</c> so a test can assert the shipped body without duplicating
    /// the literal. Do not shorten it back to a bare phrase: the wording IS the AC4 deliverable.
    /// </remarks>
    public const string NoActiveHandleMessage =
        "No active handle. This is an expected transient, not an inconsistency: the agent handle is "
        + "an in-memory cache that is evicted after context compaction or a gateway restart, while "
        + "the session row stays Active because that durable state is what rebuilds the handle on the "
        + "next inbound message via IAgentSupervisor.GetOrCreateAsync. Context diagnostics become "
        + "available again once the session takes another turn.";

    /// <summary>
    /// Builds the body of <see cref="GetContext"/>. Extracted from the action (#2795) so a test can
    /// serialize the <b>actual</b> response shape and assert the Blazor portal's
    /// <c>ContextInfoDto</c> binds to it.
    /// </summary>
    /// <remarks>
    /// The response is an anonymous type, so there is no shared contract type the WASM portal client
    /// could reference (and it could not reference one in <c>BotNexus.Domain</c> anyway - see
    /// <c>AgentConfigContracts.cs</c>). The portal therefore mirrors this shape in a private DTO, and
    /// <c>AgentConfigContractTests</c> pins the two together by calling this method. Note the token
    /// counts are <b>nested</b> under <c>sections.systemContext.tokens</c>: the portal originally
    /// declared a flat <c>SystemContextTokens</c>, which silently never bound and rendered an em-dash.
    /// If you flatten or rename anything here, that test reddens - fix the portal DTO, do not relax it.
    /// <para>
    /// This is <c>public</c> rather than <c>internal</c>+<c>InternalsVisibleTo</c> on purpose (#2795):
    /// naming the SignalR BlazorClient test assembly in this csproj put a
    /// <c>BotNexus.Extensions.Channels.*</c> string inside generic gateway orchestration, which is
    /// exactly what the #2086 R1 channel-knowledge fence forbids
    /// (<c>ChannelKnowledgeFenceArchitectureTests.Rule1_GenericProjects_DoNotReferenceConcreteChannelExtensions</c>).
    /// The fence is right and must not be widened, so the helper is exposed instead.
    /// </para>
    /// <para>
    /// #3091: <paramref name="contextWindowTokens"/> is supplied by the caller from the resolved
    /// model - there is deliberately no default literal here. When it is <see langword="null"/> the
    /// window is genuinely unknown, and both it and the derived <c>usagePercent</c> are emitted as
    /// JSON <c>null</c> rather than as a plausible-looking constant, because a consumer can detect an
    /// absent number and cannot detect a wrong one.
    /// </para>
    /// <para>
    /// Only counts are exposed, never prompt, schema, tool description or history content.
    /// <c>userAssistant</c> and <c>toolResult</c> subdivide <c>conversationHistory</c>; they must not
    /// be added to that parent. Independent integer truncation can leave a 0–2 token gap between
    /// the three top-level sections and total, or 0–1 between history and its two children
    /// (below integer saturation). Embedded skills remain in their enclosing category, not a
    /// separately inferred skills charge.
    /// </para>
    /// </remarks>
    /// <param name="agentId">The agent the session belongs to.</param>
    /// <param name="sessionId">The session being reported on.</param>
    /// <param name="diag">The handle's context diagnostics.</param>
    /// <param name="contextWindowTokens">
    /// The resolved context window in tokens, or <see langword="null"/> when unresolvable.
    /// </param>
    /// <param name="compactionPolicy">Fresh token trigger policy; null when unavailable.</param>
    /// <param name="contextBudget">
    /// The handle's source-backed binding snapshot, when available. Its working budget is the
    /// denominator; the legacy window remains supported for inspectors without provenance.
    /// </param>
    public static object BuildContextResponse(
        string agentId,
        string sessionId,
        ContextDiagnostics diag,
        int? contextWindowTokens = null,
        ContextBudgetDiagnostics? contextBudget = null,
        CompactionPolicyDiagnostics? compactionPolicy = null)
    {
        if (contextBudget is not null)
            contextWindowTokens = contextBudget.EffectiveWorkingBudgetTokens;
        return new
        {
            agentId,
            sessionId,
            totalEstimatedTokens = diag.TotalEstimatedTokens,
            contextWindowTokens,
            contextBudget,
            compactionPolicy,
            usagePercent = contextWindowTokens is > 0
                ? Math.Round((double)diag.TotalEstimatedTokens / contextWindowTokens.Value * 100, 1)
                : (double?)null,
            sections = new
            {
                systemPrompt = new { tokens = diag.SystemContextTokens, chars = diag.SystemContextChars },
                systemContext = new { tokens = diag.SystemContextTokens, chars = diag.SystemContextChars },
                toolDefinitions = new { tokens = diag.ToolDefinitionTokens, toolCount = diag.ToolCount },
                conversationHistory = new { tokens = diag.HistoryTokens, entryCount = diag.HistoryEntryCount },
                // These are children of conversationHistory, not additional top-level consumption.
                userAssistant = new { tokens = diag.UserAssistantTokens, chars = diag.UserAssistantChars },
                toolResult = new { tokens = diag.ToolResultTokens, chars = diag.ToolResultChars }
            }
        };
    }

    /// <summary>Full system prompt for a running agent session.</summary>
    [HttpGet("{agentId}/sessions/{sessionId}/context/system-prompt")]
    [HttpGet("{agentId}/sessions/{sessionId}/context/system-context")]
    public ActionResult GetSystemContext(string agentId, string sessionId)
    {
        var handle = GetAgentHandle(agentId, sessionId);
        if (handle is null) return NotFound("No active handle.");
        var diag = (handle as IAgentHandleInspector)?.GetContextDiagnostics();
        if (diag is null) return NotFound("Handle does not support diagnostics.");
        return Ok(new
        {
            systemPrompt = diag.SystemContext,
            systemContext = diag.SystemContext,
            chars = diag.SystemContextChars,
            estimatedTokens = diag.SystemContextTokens
        });
    }

    /// <summary>Tool definitions for a running agent session.</summary>
    [HttpGet("{agentId}/sessions/{sessionId}/context/tools")]
    public ActionResult GetTools(string agentId, string sessionId)
    {
        var handle = GetAgentHandle(agentId, sessionId);
        if (handle is null) return NotFound("No active handle.");
        var diag = (handle as IAgentHandleInspector)?.GetContextDiagnostics();
        if (diag is null) return NotFound("Handle does not support diagnostics.");
        return Ok(new { toolCount = diag.ToolCount, tools = diag.Tools });
    }

    /// <summary>Export full context to logs directory.</summary>
    [HttpPost("{agentId}/sessions/{sessionId}/context/export")]
    public ActionResult ExportContext(string agentId, string sessionId)
    {
        var handle = GetAgentHandle(agentId, sessionId);
        if (handle is null) return NotFound("No active handle.");
        var diag = (handle as IAgentHandleInspector)?.GetContextDiagnostics();
        if (diag is null) return NotFound("Handle does not support diagnostics.");
        var logDir = Path.Combine(BotNexusHome.ResolveHomePath(), "logs");
        var exportIdentifier = $"context-export-{Guid.NewGuid():N}.json";
        var filePath = BuildContextExportPath(logDir, exportIdentifier);
        Directory.CreateDirectory(logDir);
        System.IO.File.WriteAllText(
            filePath,
            System.Text.Json.JsonSerializer.Serialize(diag, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        return Ok(new { exported = exportIdentifier });
    }

    /// <summary>
    /// Resolves a host-generated context-export identifier beneath the configured logs directory.
    /// </summary>
    public static string BuildContextExportPath(string logDirectory, string exportIdentifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(exportIdentifier);

        if (exportIdentifier.IndexOfAny(['/', '\\']) >= 0
            || !string.Equals(Path.GetFileName(exportIdentifier), exportIdentifier, StringComparison.Ordinal))
        {
            throw new ArgumentException("Context export identifier must be a safe file name.", nameof(exportIdentifier));
        }

        var fullLogDirectory = Path.GetFullPath(logDirectory);
        var directoryPrefix = Path.EndsInDirectorySeparator(fullLogDirectory)
            ? fullLogDirectory
            : fullLogDirectory + Path.DirectorySeparatorChar;
        var fullExportPath = Path.GetFullPath(Path.Combine(fullLogDirectory, exportIdentifier));
        if (!fullExportPath.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Context export path must remain inside the logs directory.", nameof(exportIdentifier));
        }

        return fullExportPath;
    }

    private IAgentHandle? GetAgentHandle(string agentId, string sessionId)
    {
        var typedAgentId = AgentId.From(agentId);
        var typedSessionId = SessionId.From(sessionId);
        var supervisorImpl = _supervisor as BotNexus.Gateway.Agents.DefaultAgentSupervisor;
        return supervisorImpl?.GetHandle(typedAgentId, typedSessionId);
    }

    private async Task NotifyAgentsChangedBestEffortAsync(string changeType, string? agentId, CancellationToken cancellationToken)
    {
        if (_agentChangeNotifiers.Count == 0)
            return;
        foreach (var notifier in _agentChangeNotifiers)
        {
            try
            {
                await notifier.NotifyAgentsChangedAsync(changeType, agentId, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to publish agents change notification ({ChangeType}) for agent {AgentId} via notifier {NotifierType}.",
                    changeType,
                    agentId,
                    notifier.GetType().FullName);
            }
        }
    }
}
