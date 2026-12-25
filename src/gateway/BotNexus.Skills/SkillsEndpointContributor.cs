using System.IO.Abstractions;
using System.Text;
using BotNexus.Skills.Security;
using BotNexus.Skills.Telemetry;
using BotNexus.Gateway.Abstractions.Extensions;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace BotNexus.Skills;

/// <summary>
/// Registers the Skills file-browser API endpoints (<c>/api/skills</c>) as minimal API routes.
/// Replaces the former SkillsController that lived in Gateway.Api.
/// </summary>
public sealed class SkillsEndpointContributor(
    BotNexusHome? home = null,
    IOptionsMonitor<PlatformConfig>? platformConfig = null) : IEndpointContributor
{
    private const int DefaultTreeDepthLimit = 2;
    private const int MaximumTreeDepthLimit = 5;
    private const int MaximumFileReadBytes = 512 * 1024;
    private const int MaximumAcknowledgementReasonLength = 1000;
    internal const int MaximumSecurityFindings = 100;
    internal const int MaximumScannedSkills = 100;
    internal const int MaximumScannedFiles = 2_000;
    private const string CallerIdentityItemKey = "BotNexus.Gateway.CallerIdentity";

    internal bool ProtectionsEnabled
        => SkillsConfigResolver.Bind(platformConfig?.CurrentValue.AgentDefaults?.Skills)?.ProtectionsEnabled ?? false;

    /// <inheritdoc />
    public void MapEndpoints(WebApplication app)
    {
        var group = app.MapGroup("/api/skills");
        var skillsRoot = GetSkillsRootPath(home);

        group.MapGet("/", (IFileSystem fs, int depth = DefaultTreeDepthLimit) => GetSkillsRoot(fs, skillsRoot, depth, ProtectionsEnabled));
        // Usage telemetry read surface (#1833). Registered before the catch-all `/{**path}` route so
        // "telemetry" is matched as a literal segment rather than a skills-relative file path.
        group.MapGet("/telemetry", (ISkillUsageTelemetry? telemetry) => GetTelemetry(telemetry));
        group.MapGet("/telemetry/{skillName}", (string skillName, ISkillUsageTelemetry? telemetry) => GetTelemetryForSkill(skillName, telemetry));
        group.MapGet("/security-findings", (HttpContext context, IFileSystem fs, PlatformConfigWriter writer) =>
            GetSecurityFindings(context, fs, writer));
        group.MapPost("/security-acknowledgements", (SkillSecurityAcknowledgementRequest request, HttpContext context,
            IFileSystem fs, PlatformConfigWriter writer, ISecurityEventSink securityEvents) =>
            AcknowledgeSecurityFinding(request, context, fs, writer, securityEvents, skillsRoot));
        group.MapGet("/{**path}", (string path, IFileSystem fs) => GetSkillsPath(path, fs, skillsRoot, ProtectionsEnabled));
        group.MapPut("/{**path}", (string path, IFileSystem fs, HttpRequest req) => WriteSkillsPath(path, fs, req, skillsRoot, ProtectionsEnabled));
        group.MapDelete("/{**path}", (string path, IFileSystem fs, bool force = false) => DeleteSkillsPath(path, fs, skillsRoot, force, ProtectionsEnabled));
    }

    /// <summary>Returns a bounded, source-free snapshot of unresolved shared-skill critical findings.</summary>
    internal static Task<IResult> GetSecurityFindings(HttpContext context, IFileSystem fileSystem, PlatformConfigWriter writer)
        => GetSecurityFindings(context, fileSystem, writer, GetSkillsRootPath());

    internal static async Task<IResult> GetSecurityFindings(
        HttpContext context, IFileSystem fileSystem, PlatformConfigWriter writer, string skillsRoot)
    {
        if (!TryGetAdmin(context, out _))
            return Results.Forbid();

        var document = await writer.ReadDocumentAsync(context.RequestAborted);
        var acknowledgements = ReadDefaultAcknowledgements(document.ToJsonString());
        var findings = new List<SkillSecurityFindingEvidence>();
        var truncated = false;
        var normalizedRoot = NormalizePath(fileSystem, skillsRoot);
        if (fileSystem.Directory.Exists(normalizedRoot))
        {
            var scannedSkills = 0;
            var scannedFiles = 0;
            foreach (var skillDir in fileSystem.Directory.EnumerateDirectories(normalizedRoot)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                if (scannedSkills == MaximumScannedSkills || scannedFiles == MaximumScannedFiles)
                {
                    truncated = true;
                    break;
                }

                var skillName = fileSystem.Path.GetFileName(skillDir);
                if (!SkillParser.IsValidName(skillName))
                    continue;

                scannedSkills++;
                var remainingFiles = MaximumScannedFiles - scannedFiles;
                var scan = SkillSecurityScanner.ScanDirectory(
                    skillDir, maxFiles: remainingFiles, fileSystem: fileSystem);
                scannedFiles += scan.ScannedFiles;
                foreach (var finding in SkillDiscovery.FindUnacknowledgedCriticalFindings(
                    scan, skillName, skillDir, SkillSource.Global, fileSystem, acknowledgements))
                {
                    if (findings.Count == MaximumSecurityFindings)
                    {
                        truncated = true;
                        break;
                    }
                    findings.Add(finding);
                }
                if (truncated)
                    break;
            }
        }

        return Results.Ok(new SkillSecurityFindingsResponse { Findings = findings, IsTruncated = truncated });
    }

    private static IReadOnlyList<SkillSecurityAcknowledgement> ReadDefaultAcknowledgements(string json)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var node = document.RootElement;
            foreach (var name in new[] { "agents", "defaults", "extensions", SkillsExtensionJson.ExtensionId, "securityAcknowledgements" })
            {
                if (node.ValueKind != System.Text.Json.JsonValueKind.Object)
                    return [];
                var found = false;
                foreach (var property in node.EnumerateObject())
                {
                    if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                        continue;
                    node = property.Value;
                    found = true;
                    break;
                }
                if (!found)
                    return [];
            }
            return System.Text.Json.JsonSerializer.Deserialize<List<SkillSecurityAcknowledgement>>(
                node.GetRawText(), SkillsExtensionJson.Options) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Commits an administrator's acknowledgement only after re-reading and rescanning the exact
    /// current shared-skill file inside the canonical configuration-writer mutation.
    /// </summary>
    internal static Task<IResult> AcknowledgeSecurityFinding(
        SkillSecurityAcknowledgementRequest request,
        HttpContext context,
        IFileSystem fileSystem,
        PlatformConfigWriter writer,
        ISecurityEventSink securityEvents)
        => AcknowledgeSecurityFinding(request, context, fileSystem, writer, securityEvents, GetSkillsRootPath());

    internal static async Task<IResult> AcknowledgeSecurityFinding(
        SkillSecurityAcknowledgementRequest request,
        HttpContext context,
        IFileSystem fileSystem,
        PlatformConfigWriter writer,
        ISecurityEventSink securityEvents,
        string skillsRoot)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!TryGetAdmin(context, out var caller))
            return Results.Forbid();

        var validationError = ValidateAcknowledgementRequest(request, out var severity, out var expectedHash);
        if (validationError is not null)
            return Results.BadRequest(new { error = validationError });

        var normalizedRoot = NormalizePath(fileSystem, skillsRoot);
        var skillRoot = fileSystem.Path.GetFullPath(fileSystem.Path.Combine(normalizedRoot, request.Skill.Trim()));
        var absoluteFile = fileSystem.Path.GetFullPath(
            fileSystem.Path.Combine(skillRoot, NormalizeRelativePath(fileSystem, request.File)));

        if (!ValidateContainment(fileSystem, skillRoot, normalizedRoot)
            || !ValidateContainment(fileSystem, absoluteFile, skillRoot)
            || !SkillPathValidator.TryValidate(
                absoluteFile, SkillPath.CreateRoot(normalizedRoot, fileSystem), fileSystem, out var validated, out _))
        {
            return Results.BadRequest(new { error = "Skill and file must identify a file under the shared skills root." });
        }

        var normalizedRelativeFile = ToRelativePath(fileSystem, skillRoot, validated.Value);
        var operatorPseudonym = ActorPseudonym.For(caller.CallerId);
        var acknowledgedAtUtc = DateTimeOffset.UtcNow;
        var persisted = new SkillSecurityAcknowledgement
        {
            Skill = request.Skill.Trim(),
            RuleId = request.RuleId.Trim(),
            File = normalizedRelativeFile,
            Severity = severity,
            FindingId = request.FindingId.Trim().ToLowerInvariant(),
            Sha256 = expectedHash,
            Reason = request.Reason.Trim(),
            OperatorPseudonym = operatorPseudonym,
            AcknowledgedAtUtc = acknowledgedAtUtc
        };

        bool added = false;
        string? rejection = null;
        try
        {
            await writer.MutateDocumentAsync(document =>
            {
                rejection = ValidateCurrentFinding(
                    fileSystem, validated.Value, persisted.RuleId, severity, persisted.FindingId, expectedHash);
                if (rejection is not null)
                    return;

                if (!document.TryAppendUniqueFrom(
                    ["agents", "defaults", "skills", "securityAcknowledgements"],
                    persisted,
                    existing => IsSameAcknowledgement(existing, persisted),
                    out added,
                    out var error))
                {
                    rejection = error;
                }
            }, "before-skill-security-acknowledgement", context.RequestAborted);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return Results.Conflict(new { error = "The current skill evidence could not be committed." });
        }

        if (rejection is not null)
            return Results.Conflict(new { error = rejection });

        var response = new
        {
            persisted.Skill,
            persisted.RuleId,
            persisted.File,
            Severity = severity.ToString(),
            persisted.FindingId,
            persisted.Sha256,
            persisted.OperatorPseudonym,
            persisted.AcknowledgedAtUtc
        };

        if (!added)
            return Results.Ok(response);

        securityEvents.Record(new SecurityEvent(
            SecurityEventCategory.Config,
            "skill.security-finding.acknowledged",
            SecurityEventOutcome.Success,
            SecurityEventSeverity.High,
            Actor: new SecurityEventActor(SecurityActorKind.Operator, operatorPseudonym),
            Target: new SecurityEventTarget(SecurityTargetKind.Config, expectedHash),
            Policy: SecurityPolicyDecision.Allow,
            Control: SecurityControlFamily.SupplyChain));

        return Results.Created($"/api/skills/security-acknowledgements/{expectedHash}", response);
    }

    private static bool IsSameAcknowledgement(
        SkillSecurityAcknowledgement existing,
        SkillSecurityAcknowledgement submitted)
        => string.Equals(existing.Skill, submitted.Skill, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.RuleId, submitted.RuleId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.File.Replace('\\', '/'), submitted.File.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)
            && existing.Severity == submitted.Severity
            && string.Equals(existing.FindingId, submitted.FindingId, StringComparison.Ordinal)
            && string.Equals(existing.Sha256, submitted.Sha256, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.Reason, submitted.Reason, StringComparison.Ordinal)
            && string.Equals(existing.OperatorPseudonym, submitted.OperatorPseudonym, StringComparison.Ordinal);

    private static string? ValidateAcknowledgementRequest(
        SkillSecurityAcknowledgementRequest request,
        out ScanSeverity severity,
        out string expectedHash)
    {
        severity = default;
        expectedHash = request.Sha256?.Trim().ToLowerInvariant() ?? string.Empty;

        if (!request.Confirmed)
            return "confirmed must be true for this security acknowledgement.";
        if (string.IsNullOrWhiteSpace(request.Skill) || string.IsNullOrWhiteSpace(request.RuleId)
            || string.IsNullOrWhiteSpace(request.File) || string.IsNullOrWhiteSpace(request.Severity)
            || string.IsNullOrWhiteSpace(request.Sha256) || string.IsNullOrWhiteSpace(request.FindingId))
            return "skill, ruleId, file, severity, findingId, and sha256 are required.";
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > MaximumAcknowledgementReasonLength)
            return $"reason must be nonblank and at most {MaximumAcknowledgementReasonLength} characters.";
        if (!SkillParser.IsValidName(request.Skill.Trim()))
            return "skill must be a valid lowercase skill name.";
        if (IsAbsolutePath(request.File) || request.File.Contains('\0'))
            return "file must be a valid skill-relative path.";
        if (!Enum.TryParse(request.Severity.Trim(), ignoreCase: true, out severity)
            || !Enum.IsDefined(severity))
            return "severity is not a recognized scanner severity.";
        if (!SkillSecurityAcknowledgements.IsValidSha256(expectedHash))
            return "sha256 must be exactly 64 hexadecimal characters.";
        if (!SkillSecurityAcknowledgements.IsValidSha256(request.FindingId.Trim()))
            return "findingId must be exactly 64 hexadecimal characters.";

        return null;
    }

    private static string? ValidateCurrentFinding(
        IFileSystem fileSystem,
        string absoluteFile,
        string ruleId,
        ScanSeverity severity,
        string findingId,
        string expectedHash)
    {
        if (!fileSystem.File.Exists(absoluteFile))
            return "The reviewed skill file no longer exists.";

        var beforeHash = SkillSecurityAcknowledgements.ComputeSha256(fileSystem, absoluteFile);
        if (!string.Equals(beforeHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            return "The reviewed skill file hash changed before commit.";

        string source;
        try
        {
            source = fileSystem.File.ReadAllText(absoluteFile);
        }
        catch
        {
            return "The reviewed skill file could not be read at commit.";
        }

        var findingExists = SkillSecurityScanner.ScanSource(source, absoluteFile)
            .Any(f => string.Equals(f.RuleId, ruleId, StringComparison.OrdinalIgnoreCase)
                && f.Severity == severity
                && string.Equals(SkillSecurityScanner.ComputeFindingId(f), findingId, StringComparison.OrdinalIgnoreCase));
        if (!findingExists)
            return "The submitted rule, severity, or finding identity is not present in the current scanner result.";

        var afterHash = SkillSecurityAcknowledgements.ComputeSha256(fileSystem, absoluteFile);
        return string.Equals(afterHash, expectedHash, StringComparison.OrdinalIgnoreCase)
            ? null
            : "The reviewed skill file changed while scanner evidence was being checked.";
    }

    private static bool TryGetAdmin(HttpContext context, out GatewayCallerIdentity caller)
    {
        if (context.Items.TryGetValue(CallerIdentityItemKey, out var value)
            && value is GatewayCallerIdentity { IsAdmin: true } identity)
        {
            caller = identity;
            return true;
        }

        caller = null!;
        return false;
    }

    /// <summary>
    /// Returns all skill usage telemetry rows (#1833). Returns an empty collection when no telemetry
    /// sink is configured so the endpoint is always well-formed for admin/UI consumers.
    /// </summary>
    internal static async Task<IResult> GetTelemetry(ISkillUsageTelemetry? telemetry)
    {
        if (telemetry is null)
            return Results.Ok(new SkillUsageTelemetryResponse { Skills = [] });

        var records = await telemetry.GetAllAsync();
        return Results.Ok(new SkillUsageTelemetryResponse
        {
            Skills = records.Select(ToDto).ToList()
        });
    }

    /// <summary>
    /// Returns the telemetry row for a single skill (#1833), or 404 when the skill has no recorded
    /// activity or no telemetry sink is configured.
    /// </summary>
    internal static async Task<IResult> GetTelemetryForSkill(string skillName, ISkillUsageTelemetry? telemetry)
    {
        if (string.IsNullOrWhiteSpace(skillName))
            return Results.BadRequest(new { error = "skillName is required." });

        if (telemetry is null)
            return Results.NotFound();

        var record = await telemetry.GetAsync(skillName);
        return record is null ? Results.NotFound() : Results.Ok(ToDto(record));
    }

    private static SkillUsageDto ToDto(SkillUsageRecord record) => new()
    {
        SkillName = record.SkillName,
        ViewCount = record.ViewCount,
        UseCount = record.UseCount,
        SuppressedLoadCount = record.SuppressedLoadCount,
        ContextReloadCount = record.ContextReloadCount,
        PatchCount = record.PatchCount,
        LastUsedAt = record.LastUsedAt,
        CreatedBy = record.CreatedBy,
        Pinned = record.Pinned
    };

    internal static IResult GetSkillsRoot(IFileSystem fileSystem, int depth = DefaultTreeDepthLimit)
        => GetSkillsRoot(fileSystem, GetSkillsRootPath(), depth);

    internal static IResult GetSkillsRoot(
        IFileSystem fileSystem, string skillsRoot, int depth = DefaultTreeDepthLimit, bool protectionsEnabled = false)
    {
        if (depth is < 0 or > MaximumTreeDepthLimit)
            return Results.BadRequest(new { error = $"depth must be between 0 and {MaximumTreeDepthLimit}." });
        var normalizedRoot = NormalizePath(fileSystem, skillsRoot);

        if (!fileSystem.Directory.Exists(normalizedRoot))
        {
            return Results.Ok(new SkillsDirectoryResponse
            {
                Path = string.Empty,
                DepthLimit = depth,
                Entries = []
            });
        }

        var entries = BuildTreeEntries(fileSystem, normalizedRoot, normalizedRoot, depth, 0, protectionsEnabled);
        return Results.Ok(new SkillsDirectoryResponse
        {
            Path = string.Empty,
            DepthLimit = depth,
            Entries = entries
        });
    }

    internal static IResult GetSkillsPath(string path, IFileSystem fileSystem)
        => GetSkillsPath(path, fileSystem, GetSkillsRootPath());

    internal static IResult GetSkillsPath(string path, IFileSystem fileSystem, string skillsRoot, bool protectionsEnabled = false)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Results.BadRequest(new { error = "path is required." });

        if (protectionsEnabled && IsAbsolutePath(path))
            return Results.BadRequest(new { error = "path must be skills-relative." });

        if (path.Contains('\0'))
            return Results.BadRequest(new { error = "path contains invalid characters." });
        var normalizedRoot = NormalizePath(fileSystem, skillsRoot);
        var combinedPath = fileSystem.Path.GetFullPath(
            fileSystem.Path.Combine(normalizedRoot, NormalizeRelativePath(fileSystem, path)));

        if (protectionsEnabled && !ValidateContainment(fileSystem, combinedPath, normalizedRoot))
            return Results.Forbid();

        var resolvedPath = combinedPath;
        if (protectionsEnabled)
        {
            if (!SkillPathValidator.TryValidate(combinedPath, SkillPath.CreateRoot(normalizedRoot, fileSystem), fileSystem, out var validated, out _))
                return Results.Forbid();
            resolvedPath = validated.Value;
        }
        else
        {
            resolvedPath = SkillPathValidator.ResolvePath(combinedPath, fileSystem);
        }
        var displayPath = protectionsEnabled ? resolvedPath : combinedPath;

        if (fileSystem.Directory.Exists(resolvedPath))
        {
            return Results.Ok(new SkillsDirectoryResponse
            {
                Type = "directory",
                Path = ToRelativePath(fileSystem, normalizedRoot, displayPath),
                DepthLimit = 0,
                Entries = BuildTreeEntries(fileSystem, normalizedRoot, displayPath, depthLimit: 0, currentDepth: 0, protectionsEnabled)
            });
        }

        if (!fileSystem.File.Exists(resolvedPath))
            return Results.NotFound();

        var relativePath = ToRelativePath(fileSystem, normalizedRoot, displayPath);
        var fileInfo = fileSystem.FileInfo.New(resolvedPath);
        var fileSize = fileInfo.Length;
        var bytesToRead = (int)Math.Min(fileSize, MaximumFileReadBytes);
        var buffer = new byte[bytesToRead];
        using var stream = fileSystem.File.OpenRead(resolvedPath);
        var bytesRead = stream.Read(buffer, 0, bytesToRead);
        var truncated = fileSize > MaximumFileReadBytes;

        if (IsBinary(buffer, bytesRead))
        {
            return Results.Ok(new SkillsFileResponse
            {
                Path = relativePath,
                Type = "binary",
                Size = fileSize,
                IsTruncated = truncated
            });
        }

        return Results.Ok(new SkillsFileResponse
        {
            Path = relativePath,
            Type = "text",
            Size = fileSize,
            Encoding = "utf-8",
            Content = Encoding.UTF8.GetString(buffer, 0, bytesRead),
            IsTruncated = truncated
        });
    }

    internal static async Task<IResult> WriteSkillsPath(string path, IFileSystem fileSystem, HttpRequest request)
        => await WriteSkillsPath(path, fileSystem, request, GetSkillsRootPath());

    internal static async Task<IResult> WriteSkillsPath(
        string path, IFileSystem fileSystem, HttpRequest request, string skillsRoot, bool protectionsEnabled = false)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Results.BadRequest(new { error = "path is required." });

        if (protectionsEnabled && IsAbsolutePath(path))
            return Results.BadRequest(new { error = "path must be skills-relative." });

        if (path.Contains('\0'))
            return Results.BadRequest(new { error = "path contains invalid characters." });

        var normalizedRoot = NormalizePath(fileSystem, skillsRoot);
        var combinedPath = fileSystem.Path.GetFullPath(
            fileSystem.Path.Combine(normalizedRoot, NormalizeRelativePath(fileSystem, path)));

        if (protectionsEnabled && !ValidateContainment(fileSystem, combinedPath, normalizedRoot))
            return Results.Forbid();

        var resolvedPath = combinedPath;
        if (protectionsEnabled)
        {
            if (!SkillPathValidator.TryValidate(combinedPath, SkillPath.CreateRoot(normalizedRoot, fileSystem), fileSystem, out var validated, out _))
                return Results.Forbid();
            resolvedPath = validated.Value;
        }
        else
        {
            resolvedPath = SkillPathValidator.ResolvePath(combinedPath, fileSystem);
        }

        if (fileSystem.Directory.Exists(resolvedPath))
            return Results.BadRequest(new { error = "Path refers to a directory, not a file." });

        var parentDir = fileSystem.Path.GetDirectoryName(resolvedPath);
        if (!string.IsNullOrEmpty(parentDir) && !fileSystem.Directory.Exists(parentDir))
            return Results.BadRequest(new { error = "Parent directory does not exist." });

        var body = await System.Text.Json.JsonSerializer.DeserializeAsync<SkillsWriteRequest>(
            request.Body, SkillsJson.Options, request.HttpContext.RequestAborted);

        if (body is null)
            return Results.BadRequest(new { error = "Request body is required." });

        fileSystem.File.WriteAllText(resolvedPath, body.Content, Encoding.UTF8);
        return Results.NoContent();
    }

    internal static IResult DeleteSkillsPath(string path, IFileSystem fileSystem, bool force = false)
        => DeleteSkillsPath(path, fileSystem, GetSkillsRootPath(), force);

    internal static IResult DeleteSkillsPath(
        string path, IFileSystem fileSystem, string skillsRoot, bool force = false, bool protectionsEnabled = false)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Results.BadRequest(new { error = "path is required." });

        if (protectionsEnabled && IsAbsolutePath(path))
            return Results.BadRequest(new { error = "path must be skills-relative." });

        if (path.Contains('\0'))
            return Results.BadRequest(new { error = "path contains invalid characters." });
        var normalizedRoot = NormalizePath(fileSystem, skillsRoot);
        var combinedPath = fileSystem.Path.GetFullPath(
            fileSystem.Path.Combine(normalizedRoot, NormalizeRelativePath(fileSystem, path)));

        if (protectionsEnabled && !ValidateContainment(fileSystem, combinedPath, normalizedRoot))
            return Results.Forbid();

        var resolvedPath = combinedPath;
        if (protectionsEnabled)
        {
            if (!SkillPathValidator.TryValidate(combinedPath, SkillPath.CreateRoot(normalizedRoot, fileSystem), fileSystem, out var validated, out _))
                return Results.Forbid();
            resolvedPath = validated.Value;
        }
        else
        {
            resolvedPath = SkillPathValidator.ResolvePath(combinedPath, fileSystem);
        }

        if (fileSystem.Directory.Exists(resolvedPath))
        {
            var isEmpty = !fileSystem.Directory.EnumerateFileSystemEntries(resolvedPath).Any();
            if (!isEmpty && !force)
                return Results.Conflict(new { error = "Directory is not empty. Use force=true to delete recursively." });
            fileSystem.Directory.Delete(resolvedPath, recursive: true);
            return Results.NoContent();
        }

        if (!fileSystem.File.Exists(resolvedPath))
            return Results.NotFound();

        fileSystem.File.Delete(resolvedPath);
        return Results.NoContent();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    internal static string GetSkillsRootPath(BotNexusHome? home = null)
    {
        var platformHome = home ?? new BotNexusHome();
        return Path.Combine(platformHome.RootPath, "skills");
    }

    private static bool IsAbsolutePath(string path) =>
        Path.IsPathRooted(path)
        || (path.Length >= 3 && path[1] == ':' && (path[2] == '/' || path[2] == '\\'))
        || path.StartsWith('/')
        || path.StartsWith('\\');

    private static string NormalizePath(IFileSystem fileSystem, string path)
    {
        var fullPath = fileSystem.Path.GetFullPath(path);
        return fullPath.TrimEnd(fileSystem.Path.DirectorySeparatorChar, fileSystem.Path.AltDirectorySeparatorChar);
    }

    private static string NormalizeRelativePath(IFileSystem fileSystem, string path)
    {
        return path.Trim()
            .Replace('/', fileSystem.Path.DirectorySeparatorChar)
            .Replace('\\', fileSystem.Path.DirectorySeparatorChar);
    }

    private static bool ValidateContainment(IFileSystem fileSystem, string candidatePath, string rootPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var normalizedCandidate = NormalizePath(fileSystem, candidatePath);
        var normalizedRoot = NormalizePath(fileSystem, rootPath);

        if (string.Equals(normalizedCandidate, normalizedRoot, comparison))
            return true;

        var sep = fileSystem.Path.DirectorySeparatorChar.ToString();
        return normalizedCandidate.StartsWith(normalizedRoot + sep, comparison);
    }

    private static string ToRelativePath(IFileSystem fileSystem, string root, string absolutePath)
    {
        var relativePath = fileSystem.Path.GetRelativePath(root, absolutePath);
        return relativePath.Replace(fileSystem.Path.DirectorySeparatorChar, '/');
    }

    private static IReadOnlyList<SkillsEntryDto> BuildTreeEntries(
        IFileSystem fileSystem,
        string root,
        string currentDirectory,
        int depthLimit,
        int currentDepth,
        bool protectionsEnabled)
    {
        var entries = new List<SkillsEntryDto>();
        var enumerationDirectory = protectionsEnabled
            ? currentDirectory
            : SkillPathValidator.ResolvePath(currentDirectory, fileSystem);
        var items = fileSystem.Directory
            .EnumerateFileSystemEntries(enumerationDirectory)
            .OrderBy(p => fileSystem.Directory.Exists(p) ? 0 : 1)
            .ThenBy(p => fileSystem.Path.GetFileName(p), StringComparer.OrdinalIgnoreCase);

        foreach (var itemPath in items)
        {
            if (protectionsEnabled && !SkillPathValidator.TryValidate(itemPath, SkillPath.CreateRoot(root, fileSystem), fileSystem, out _, out _))
                continue;

            var isDir = fileSystem.Directory.Exists(itemPath);
            var displayPath = fileSystem.Path.Combine(currentDirectory, fileSystem.Path.GetFileName(itemPath));
            var relativePath = ToRelativePath(fileSystem, root, displayPath);
            if (isDir)
            {
                var children = currentDepth < depthLimit
                    ? BuildTreeEntries(fileSystem, root, displayPath, depthLimit, currentDepth + 1, protectionsEnabled)
                    : [];
                entries.Add(new SkillsEntryDto
                {
                    Name = fileSystem.Path.GetFileName(itemPath),
                    Path = relativePath,
                    Type = "directory",
                    Children = children
                });
                continue;
            }

            var info = fileSystem.FileInfo.New(itemPath);
            entries.Add(new SkillsEntryDto
            {
                Name = fileSystem.Path.GetFileName(itemPath),
                Path = relativePath,
                Type = "file",
                Size = info.Length
            });
        }

        return entries;
    }

    private static bool IsBinary(byte[] buffer, int length)
    {
        for (var i = 0; i < length; i++)
        {
            if (buffer[i] == 0)
                return true;
        }
        return false;
    }
}
