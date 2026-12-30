using BotNexus.Gateway.Api.Configuration;
using BotNexus.Gateway.Api.Models;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Abstractions.Extensions;
using BotNexus.Gateway.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace BotNexus.Gateway.Api.Controllers;

/// <summary>
/// REST API for platform configuration diagnostics.
/// </summary>
/// <summary>
/// Represents config controller.
/// </summary>
[ApiController]
[Route("api/config")]
public sealed class ConfigController : ControllerBase
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Get the effective platform configuration with defaults applied (secrets redacted).
    /// </summary>
    [HttpGet]
    public ActionResult<JsonObject> GetConfig(
        [FromServices] IOptionsMonitor<PlatformConfig> configOptions)
    {
        var effectiveConfig = BuildEffectiveConfig(configOptions.CurrentValue);
        var response = SerializeConfig(effectiveConfig);
        RedactSecrets(response);
        return Ok(response);
    }

    /// <summary>
    /// Get the read-only UI schema for the platform configuration tree. Reflects over the annotated
    /// <see cref="PlatformConfig"/> model (labels, descriptions, widgets, groups, ordering, defaults,
    /// validation bounds, secret flags, enum options) so a settings renderer can draw an editor
    /// without hand-written form code. Versioned and stable (config-parity PBI 2/6 of #1579).
    /// </summary>
    /// <returns>The versioned config UI schema document.</returns>
    [HttpGet("schema")]
    public ActionResult<JsonObject> GetSchema()
        => Ok(ConfigSchemaBuilder.Build());

    /// <summary>
    /// Get the raw platform configuration from disk (secrets redacted).
    /// </summary>
    [HttpGet("raw")]
    public async Task<ActionResult<JsonObject>> GetRawConfig(
        [FromServices] PlatformConfigWriter writer,
        CancellationToken ct)
    {
        var config = await writer.ReadAsync(ct);
        RedactSecrets(config);
        return Ok(config);
    }

    /// <summary>
    /// Get the raw platform configuration together with the revision token it was read at
    /// (issue #2059).
    /// </summary>
    /// <remarks>
    /// The settings UI must be able to prove that nothing else committed between the snapshot it
    /// rendered and the save it submits. It therefore loads through this endpoint and returns the
    /// revision with its patch; see <see cref="PatchConfig"/>.
    /// </remarks>
    [HttpGet("snapshot")]
    public async Task<ActionResult<ConfigSnapshotResponse>> GetSnapshot(
        [FromServices] PlatformConfigWriter writer,
        CancellationToken ct)
    {
        var (config, revision) = await writer.ReadWithRevisionAsync(ct);
        RedactSecrets(config);
        return Ok(new ConfigSnapshotResponse(revision, config));
    }

    /// <summary>
    /// Applies a batch of addressed config changes as one atomic, optimistically-concurrent save
    /// (issue #2059).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Replaces the settings UI's previous save shape, which PUT every materialised top-level
    /// section of a snapshot loaded minutes earlier. That reverted concurrent edits to sections the
    /// operator never touched, could not materialise a section absent from the raw document, and
    /// half-committed when a later section failed.
    /// </para>
    /// <para>
    /// A stale <c>expectedRevision</c> returns <c>409 Conflict</c> so the client can reload and
    /// re-apply rather than silently overwriting the other writer. A rejected batch writes nothing.
    /// </para>
    /// </remarks>
    [HttpPatch]
    public async Task<ActionResult<ConfigPatchResponse>> PatchConfig(
        [FromBody] ConfigPatchRequest request,
        [FromServices] PlatformConfigWriter writer,
        [FromServices] IExtensionLoader extensionLoader,
        CancellationToken ct)
    {
        if (request?.Operations is null || request.Operations.Count == 0)
            return BadRequest(new ConfigPatchResponse(false, null, ["A config patch must contain at least one operation."]));

        // agents remain owned by /api/agents; a patch must not become a side door into that tree.
        foreach (var operation in request.Operations)
        {
            var root = ConfigPatchApplier.Tokenize(operation.Path).FirstOrDefault();
            if (string.Equals(root, "agents", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new ConfigPatchResponse(false, null, ["Use /api/agents for agent management."]));
        }

        var operations = request.Operations
            .Select(o => new ConfigPatchOperation(o.Path, o.Value, o.Remove))
            .ToList();

        try
        {
            var result = await writer.ApplyPatchAsync(
                operations,
                "before-config-patch",
                request.ExpectedRevision,
                ct,
                ScopeValidation(extensionLoader));
            if (!result.Success)
                return BadRequest(new ConfigPatchResponse(false, null, result.Errors));

            return Ok(new ConfigPatchResponse(true, result.Revision, []));
        }
        catch (PlatformConfigConcurrencyException ex)
        {
            return Conflict(new ConfigPatchResponse(false, ex.ActualRevision, [ex.Message]));
        }
    }

    /// <summary>
    /// Get a specific config section.
    /// </summary>
    [HttpGet("{section}")]
    public async Task<ActionResult<JsonNode?>> GetSection(
        string section,
        [FromServices] PlatformConfigWriter writer,
        CancellationToken ct)
    {
        var config = await writer.ReadAsync(ct);
        if (!config.ContainsKey(section))
            return NotFound();

        var sectionNode = config[section]?.DeepClone();

        // Route the section through the SAME redaction logic the whole-config path uses,
        // not just the providers special case. A per-section read must never expose secrets
        // the whole-config read (GET /api/config, /api/config/raw) masks -- e.g. the gateway
        // section carries apiKeys / connection strings / cross-world peer keys. Wrap the section
        // back into a { [section]: node } object so RedactSecrets keys on the real section name,
        // redact in place, then unwrap. This covers providers, gateway, and any future
        // secret-bearing section without per-section special casing (#1516).
        if (sectionNode is not null)
        {
            var wrapper = new JsonObject { [section] = sectionNode };
            RedactSecrets(wrapper);
            sectionNode = wrapper[section];
        }

        return Ok(sectionNode);
    }

    /// <summary>
    /// Update a config section.
    /// </summary>
    [HttpPut("{section}")]
    public async Task<ActionResult> UpdateSection(
        string section,
        [FromBody] JsonNode value,
        [FromServices] PlatformConfigWriter writer,
        [FromServices] IExtensionLoader extensionLoader,
        CancellationToken ct)
    {
        // Prevent updating agents via this endpoint (use /api/agents instead)
        if (section.Equals("agents", StringComparison.OrdinalIgnoreCase))
            return BadRequest("Use /api/agents for agent management.");

        try
        {
            await writer.UpdateSectionAsync(section, value, ct, additionalValidation: ScopeValidation(extensionLoader));
            return Ok(new { message = $"Section '{section}' updated. Changes will be applied automatically." });
        }
        catch (PlatformConfigSectionGuardException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// Update a specific entry within a config section (e.g., a single provider).
    /// </summary>
    [HttpPut("{section}/{key}")]
    public async Task<ActionResult> UpdateSectionEntry(
        string section,
        string key,
        [FromBody] JsonNode value,
        [FromServices] PlatformConfigWriter writer,
        [FromServices] IExtensionLoader extensionLoader,
        CancellationToken ct)
    {
        if (section.Equals("agents", StringComparison.OrdinalIgnoreCase))
            return BadRequest("Use /api/agents for agent management.");

        try
        {
            await writer.UpdateSectionEntryAsync(section, key, value, ct, ScopeValidation(extensionLoader));
            return Ok(new { message = $"Entry '{key}' in section '{section}' updated." });
        }
        catch (PlatformConfigSectionGuardException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// Delete an entry from a config section.
    /// </summary>
    [HttpDelete("{section}/{key}")]
    public async Task<ActionResult> DeleteSectionEntry(
        string section,
        string key,
        [FromServices] PlatformConfigWriter writer,
        [FromServices] IExtensionLoader extensionLoader,
        CancellationToken ct)
    {
        if (section.Equals("agents", StringComparison.OrdinalIgnoreCase))
            return BadRequest("Use /api/agents for agent management.");

        var result = await writer.ApplyPatchAsync(
            [new ConfigPatchOperation($"{section}.{key}", Remove: true)],
            $"before-{section}-remove",
            ct: ct,
            additionalValidation: ScopeValidation(extensionLoader));
        if (!result.Success)
            return BadRequest(string.Join("; ", result.Errors));

        return Ok(new { message = $"Entry '{key}' removed from section '{section}'." });
    }

    /// <summary>
    /// Returns the effective (merged) configuration for a specific agent, with provenance per field.
    /// </summary>
    [HttpGet("agents/{agentId}/effective")]
    public async Task<ActionResult<EffectiveAgentConfigResponse>> GetEffectiveAgentConfig(
        string agentId,
        [FromServices] IOptionsMonitor<PlatformConfig> configOptions,
        [FromServices] IConfiguration configuration,
        [FromServices] ProviderAuthConfigurationValidator providerAuth,
        CancellationToken ct)
    {
        var config = configOptions.CurrentValue;

        // Normalise lookup — defaults is a reserved key, never a real agent
        if (string.Equals(agentId, "defaults", StringComparison.OrdinalIgnoreCase))
            return NotFound($"Agent '{agentId}' not found.");

        if (config.Agents is null || !config.Agents.TryGetValue(agentId, out var agentConfig))
        {
            var fallbackPath = ResolveConfiguredPath(configuration);
            // Read-only use, so the backend set does not affect the result - routed through the
            // factory anyway so "never construct PlatformConfigWriter directly" stays a rule with no
            // exceptions to remember (#3527).
            var fallbackConfig = await BotNexus.Gateway.Configuration.Writers.ConfigWriterFactory.Create(
                fallbackPath,
                new System.IO.Abstractions.FileSystem(),
                providerAuth).ReadPlatformConfigAsync(ct);
            if (System.IO.File.Exists(fallbackPath))
            {
                var fallbackConfiguration = new ConfigurationBuilder()
                    .AddJsonFile(fallbackPath, optional: false, reloadOnChange: false)
                    .Build();
                var postConfigure = new PlatformConfigPostConfigure(fallbackConfiguration, fallbackPath);
                postConfigure.PostConfigure(Options.DefaultName, fallbackConfig);
            }
            if (fallbackConfig.Agents is null || !fallbackConfig.Agents.TryGetValue(agentId, out agentConfig))
                return NotFound($"Agent '{agentId}' not found.");

            config = fallbackConfig;
        }

        var defaults = config.AgentDefaults;

        // #3515: no merge. The agent block is reported as authored, so this endpoint stays truthful
        // about what the gateway actually runs - PlatformConfigAgentSource no longer merges either.
        // Reporting a merged view here while the platform used the unmerged one is precisely the
        // split-brain that made the portal show values the gateway was not using.
        var effective = agentConfig;

        var sources = BuildSources(agentConfig);

        return Ok(new EffectiveAgentConfigResponse
        {
            AgentId = agentId,
            // Defaults exist in the document but are not applied while inheritance is being
            // redesigned (#3503), so this reports false rather than implying they took effect.
            DefaultsApplied = false,
            Config = new EffectiveAgentConfigDto
            {
                ToolIds = effective.ToolIds,
                Memory = effective.Memory,
                Heartbeat = effective.Heartbeat,
                FileAccess = effective.FileAccess,
            },
            Sources = sources,
        });
    }

    /// <summary>
    /// Reports which layer supplied each field of the effective config.
    /// </summary>
    /// <remarks>
    /// <para>
    /// #3515: every field now comes from the agent, because nothing merges. This previously resolved
    /// per-field provenance across <c>agents.defaults</c> and the agent block using the raw JSON to
    /// tell "absent" from "explicitly null" - roughly a hundred lines of layer arithmetic whose only
    /// purpose was describing a merge.
    /// </para>
    /// <para>
    /// Kept as a method rather than inlined because the shape of the response is part of the API
    /// contract, and provenance becomes meaningful again when defaults return (#3503). Reporting
    /// "agent" for everything is the honest answer today; reporting a layered view for a merge that
    /// does not happen would be the split-brain this work exists to remove.
    /// </para>
    /// </remarks>
    private static Dictionary<string, string> BuildSources(AgentDefinitionConfig agent)
    {
        ArgumentNullException.ThrowIfNull(agent);

        const string Agent = "agent";

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["toolIds"] = Agent,
            ["memory.enabled"] = Agent,
            ["memory.indexing"] = Agent,
            ["memory.promptInjection"] = Agent,
            ["heartbeat.enabled"] = Agent,
            ["heartbeat.intervalMinutes"] = Agent,
            ["fileAccess.allowedReadPaths"] = Agent,
            ["fileAccess.allowedWritePaths"] = Agent,
            ["fileAccess.deniedPaths"] = Agent,
        };
    }

    private static JsonElement? GetNestedObject(JsonElement? parent, string key)
    {
        if (parent is null) return null;
        if (!parent.Value.TryGetProperty(key, out var prop)) return null;
        return prop.ValueKind == JsonValueKind.Object ? prop : null;
    }

    private static bool HasKey(JsonElement? obj, string key)
        => obj is not null && obj.Value.TryGetProperty(key, out _);

    /// <summary>
    /// Source for a list field (replacement semantics).
    /// </summary>
    private static string ResolveListSource(string key, System.Collections.IEnumerable? defaultVal, System.Collections.IEnumerable? agentVal, JsonElement? agentObj)
    {
        if (HasKey(agentObj, key))
            return "agent";
        if (agentObj is null && agentVal is not null)
            return "agent"; // inferred from value presence without raw JSON
        if (defaultVal is not null)
            return "inherited";
        return "implicit-default";
    }

    private static string ResolveBoolSource(string key, bool? defaultVal, bool? agentVal, JsonElement? agentObj, bool agentSectionAbsent)
    {
        if (!agentSectionAbsent && HasKey(agentObj, key))
            return "agent";
        if (!agentSectionAbsent && agentObj is null && agentVal.HasValue)
            return "agent";
        if (defaultVal.HasValue)
            return "inherited";
        return "implicit-default";
    }

    private static string ResolveStringSource(string key, string? defaultVal, string? agentVal, JsonElement? agentObj, bool agentSectionAbsent)
    {
        if (!agentSectionAbsent && HasKey(agentObj, key))
            return "agent";
        if (!agentSectionAbsent && agentObj is null && agentVal is not null)
            return "agent";
        if (defaultVal is not null)
            return "inherited";
        return "implicit-default";
    }

    private static string ResolveIntSource(string key, int? defaultVal, int? agentVal, JsonElement? agentObj, bool agentSectionAbsent)
    {
        if (!agentSectionAbsent && HasKey(agentObj, key))
            return "agent";
        if (!agentSectionAbsent && agentObj is null && agentVal.HasValue)
            return "agent";
        if (defaultVal.HasValue)
            return "inherited";
        return "implicit-default";
    }

    /// <summary>
    /// Validates the platform configuration file and returns any errors.
    /// </summary>
    /// <param name="path">Optional explicit path to a config file. Defaults to <c>~/.botnexus/config.json</c>.</param>
    /// <param name="configOptions">Current runtime configuration bound through the host options pipeline.</param>
    /// <param name="configuration">Host configuration used to resolve the active config path.</param>
    /// <param name="providerAuth">
    /// The provider-owned rules the gateway enforces, so a binding it refuses (a lookalike authority
    /// host, or a host on a provider that has none) is never reported as valid.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The config validation result.</returns>
    [HttpGet("validate")]
    public async Task<ActionResult<ConfigValidationResponse>> Validate(
        [FromQuery] string? path,
        [FromServices] IOptionsMonitor<PlatformConfig> configOptions,
        [FromServices] IConfiguration configuration,
        [FromServices] ProviderAuthConfigurationValidator providerAuth,
        CancellationToken cancellationToken)
    {
        var resolvedPath = string.IsNullOrWhiteSpace(path)
            ? ResolveConfiguredPath(configuration)
            : Path.GetFullPath(path);

        if (string.IsNullOrWhiteSpace(path))
        {
            if (!System.IO.File.Exists(resolvedPath))
            {
                return Ok(new ConfigValidationResponse(
                    IsValid: false,
                    ConfigPath: resolvedPath,
                    Warnings: [],
                    Errors:
                    [
                        $"Config file not found at '{resolvedPath}'.",
                        "Create ~/.botnexus/config.json (or pass ?path=...) and include gateway/providers/channels/agents sections."
                    ]));
            }

            var current = configOptions.CurrentValue;
            var errors = CollectValidationErrors(current, providerAuth);
            var warnings = PlatformConfigLoader.ValidateWarnings(current);
            return Ok(new ConfigValidationResponse(errors.Length == 0, resolvedPath, warnings, errors));
        }

        if (!System.IO.File.Exists(resolvedPath))
        {
            return Ok(new ConfigValidationResponse(
                IsValid: false,
                ConfigPath: resolvedPath,
                Warnings: [],
                Errors:
                [
                    $"Config file not found at '{resolvedPath}'.",
                    "Create ~/.botnexus/config.json (or pass ?path=...) and include gateway/providers/channels/agents sections."
                ]));
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var config = LoadConfigFromPath(resolvedPath);
            var warnings = PlatformConfigLoader.ValidateWarnings(config);
            var errors = CollectValidationErrors(config, providerAuth);
            return Ok(new ConfigValidationResponse(errors.Length == 0, resolvedPath, warnings, errors));
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException or OptionsValidationException)
        {
            var parseMessage = ex.GetBaseException() is JsonException jsonException
                ? jsonException.Message
                : ex.Message;
            return Ok(new ConfigValidationResponse(false, resolvedPath, [], [$"Invalid JSON in config file: {parseMessage}"]));
        }
    }

    // The provider-neutral rules and the provider-owned binding rules together are what the gateway
    // enforces at load, so validation must report both or it would call a refused config valid.
    private static string[] CollectValidationErrors(PlatformConfig config, ProviderAuthConfigurationValidator providerAuth)
        => PlatformConfigLoader.Validate(config)
            .Concat(providerAuth.CollectErrors(config))
            .Where(error => !string.IsNullOrWhiteSpace(error))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(error => error, StringComparer.Ordinal)
            .ToArray();

    private static string ResolveConfiguredPath(IConfiguration configuration)
    {
        var configuredPath = configuration["BotNexus:ConfigPath"];
        return string.IsNullOrWhiteSpace(configuredPath)
            ? PlatformConfigLoader.DefaultConfigPath
            : Path.GetFullPath(configuredPath);
    }

    private static PlatformConfig LoadConfigFromPath(string path)
    {
        // This endpoint validates the explicitly requested document, not the host's provider graph.
        // Use the exact-document stream provider so objects, arrays, nulls, and legacy root shape
        // survive without introducing a second direct PlatformConfig loader in production code.
        var bytes = System.IO.File.ReadAllBytes(path);
        var configuration = new ConfigurationBuilder()
            .AddAcceptedRawJsonStream(new MemoryStream(bytes))
            .Build();
        var config = new PlatformConfig();
        configuration.Bind(config);
        PlatformConfigPostConfigure.ApplyAuthoritativeRawShape(configuration, config);
        return config;
    }

    private static PlatformConfig BuildEffectiveConfig(PlatformConfig config)
    {
        var clone = JsonSerializer.Deserialize<PlatformConfig>(
            JsonSerializer.Serialize(config, WriteOptions),
            ReadOptions) ?? new PlatformConfig();
        clone.Cron ??= new CronConfig();
        return clone;
    }

    private static JsonObject SerializeConfig(PlatformConfig config)
        => JsonSerializer.SerializeToNode(config, WriteOptions)?.AsObject() ?? new JsonObject();

    private static Func<JsonObject, JsonObject, IReadOnlyList<string>> ScopeValidation(IExtensionLoader extensionLoader)
    {
        ArgumentNullException.ThrowIfNull(extensionLoader);
        var loadedExtensions = extensionLoader.GetLoaded();
        return (before, candidate) =>
        [
            .. ExtensionConfigurationScopeValidator.ValidateChanges(before, candidate, loadedExtensions),
            .. ValidateProviderAssignmentChanges(before, candidate)
        ];
    }

    private static IReadOnlyList<string> ValidateProviderAssignmentChanges(JsonObject before, JsonObject candidate)
    {
        if (TryGetObject(before, "providers") is not { } previousProviders)
            return [];

        var candidateProviders = TryGetObject(candidate, "providers");
        var affectedProviders = previousProviders
            // Removal must also protect legacy assignments to an already-disabled provider.
            .Where(entry => entry.Value is JsonObject)
            .Where(entry =>
                !TryGetProperty(candidateProviders, entry.Key, out var current) ||
                current is not JsonObject currentProvider ||
                (entry.Value is JsonObject previous && IsEnabled(previous) && !IsEnabled(currentProvider)))
            .Select(entry => entry.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (affectedProviders.Count == 0)
            return [];

        var dependencies = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (TryGetObject(candidate, "agents") is { } agents)
        {
            foreach (var (agentId, agentNode) in agents)
            {
                if (agentNode is not JsonObject agent ||
                    !TryGetString(agent, "provider", out var provider))
                {
                    continue;
                }

                var affectedProvider = affectedProviders.FirstOrDefault(candidateProvider =>
                    string.Equals(candidateProvider, provider, StringComparison.OrdinalIgnoreCase));
                if (affectedProvider is null)
                    continue;

                if (!dependencies.TryGetValue(affectedProvider, out var agentIds))
                {
                    agentIds = [];
                    dependencies[affectedProvider] = agentIds;
                }
                agentIds.Add(agentId);
            }
        }

        return dependencies
            .OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
            .Select(entry =>
            {
                entry.Value.Sort(StringComparer.OrdinalIgnoreCase);
                var noun = entry.Value.Count == 1 ? "dependent agent" : "dependent agents";
                return $"Provider '{entry.Key}' cannot be removed or disabled while assigned to {entry.Value.Count} {noun}: " +
                    $"{string.Join(", ", entry.Value)}. Reassign the agents before changing the provider.";
            })
            .ToList();
    }

    private static bool IsEnabled(JsonObject provider) =>
        !TryGetProperty(provider, "enabled", out var enabledNode) ||
        enabledNode is not JsonValue enabledValue ||
        !enabledValue.TryGetValue<bool>(out var enabled) ||
        enabled;

    private static JsonObject? TryGetObject(JsonObject root, string name) =>
        TryGetProperty(root, name, out var node) ? node as JsonObject : null;

    private static bool TryGetString(JsonObject root, string name, out string value)
    {
        value = string.Empty;
        if (!TryGetProperty(root, name, out var node) || node is not JsonValue jsonValue ||
            !jsonValue.TryGetValue<string>(out var resolved) || string.IsNullOrWhiteSpace(resolved))
        {
            return false;
        }

        value = resolved;
        return true;
    }

    private static bool TryGetProperty(JsonObject? root, string name, out JsonNode? value)
    {
        value = null;
        if (root is null)
            return false;

        foreach (var property in root)
        {
            if (!string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
                continue;
            value = property.Value;
            return true;
        }

        return false;
    }

    private static void RedactSecrets(JsonObject config)
        => config.Redact();
}

/// <summary>
/// A raw configuration snapshot plus the revision token it was read at (issue #2059).
/// </summary>
/// <param name="Revision">Compare-and-swap token to send back with a patch.</param>
/// <param name="Config">The raw configuration document, secrets redacted.</param>
public sealed record ConfigSnapshotResponse(string Revision, JsonObject Config);

/// <summary>
/// One addressed change in a config patch request (issue #2059).
/// </summary>
/// <param name="Path">Dotted path with optional <c>[index]</c> segments, e.g. <c>gateway.port</c>.</param>
/// <param name="Value">The value to write; ignored when <paramref name="Remove"/> is true.</param>
/// <param name="Remove">Remove the addressed node instead of setting it.</param>
public sealed record ConfigPatchOperationDto(string Path, JsonNode? Value = null, bool Remove = false);

/// <summary>
/// An atomic batch of config changes with an optional optimistic-concurrency token (issue #2059).
/// </summary>
/// <param name="Operations">The changes to apply, in order. All or nothing.</param>
/// <param name="ExpectedRevision">Revision the client's snapshot was read at, or null to skip the check.</param>
public sealed record ConfigPatchRequest(IReadOnlyList<ConfigPatchOperationDto> Operations, string? ExpectedRevision = null);

/// <summary>
/// Outcome of a config patch (issue #2059).
/// </summary>
/// <param name="Success">Whether the batch committed.</param>
/// <param name="Revision">The revision now on disk: the new one on success, the current one on conflict.</param>
/// <param name="Errors">Rejection messages; empty on success.</param>
public sealed record ConfigPatchResponse(bool Success, string? Revision, IReadOnlyList<string> Errors);

/// <summary>
/// Result of a platform configuration validation check.
/// </summary>
/// <param name="IsValid">Whether the configuration passed all validation rules.</param>
/// <param name="ConfigPath">Resolved path to the configuration file that was validated.</param>
/// <param name="Warnings">Validation warnings that do not block startup.</param>
/// <param name="Errors">Validation errors, empty when <paramref name="IsValid"/> is <see langword="true"/>.</param>
public sealed record ConfigValidationResponse(
    bool IsValid,
    string ConfigPath,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Errors);
