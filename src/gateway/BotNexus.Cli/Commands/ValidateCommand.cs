using System.CommandLine;
using System.Text.Json;
using BotNexus.Cli.Services;
using BotNexus.Gateway.Configuration;
using Spectre.Console;

namespace BotNexus.Cli.Commands;

internal sealed class ValidateCommand(CliConfigMutation configMutation)
{
    public Command Build(Option<bool> verboseOption, Option<string?> targetOption)
    {
        var remoteOption = new Option<bool>("--remote", "Validate using the running gateway /api/config/validate endpoint.");
        var gatewayUrlOption = new Option<string?>("--gateway-url", "Gateway base URL override for remote validation.");
        // #2747 clause 1: --gateway-url names an operator-supplied host. The local gateway's
        // credential is never sent there, so a non-loopback target must carry its own token or
        // the command refuses rather than probing it unauthenticated.
        var tokenOption = new Option<string?>("--token", "API key for the target gateway. Required when --gateway-url is not loopback.");
        var command = new Command("validate", "Validate BotNexus platform configuration.")
        {
            remoteOption,
            gatewayUrlOption,
            tokenOption
        };

        command.SetHandler(async context =>
        {
            var remote = context.ParseResult.GetValueForOption(remoteOption);
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var gatewayUrlOverride = context.ParseResult.GetValueForOption(gatewayUrlOption);
            var token = context.ParseResult.GetValueForOption(tokenOption);
            var target = context.ParseResult.GetValueForOption(targetOption);
            var home = CliPaths.ResolveTarget(target);
            var configPath = Path.Combine(home, "config.json");
            context.ExitCode = remote
                ? await ExecuteRemoteAsync(gatewayUrlOverride, verbose, CancellationToken.None, token)
                : await ExecuteAsync(configPath, verbose, CancellationToken.None);
        });

        return command;
    }

    public async Task<int> ExecuteAsync(bool verbose, CancellationToken cancellationToken)
        => await ExecuteAsync(PlatformConfigLoader.DefaultConfigPath, verbose, cancellationToken);

    public async Task<int> ExecuteAsync(string configPath, bool verbose, CancellationToken cancellationToken)
    {
        AnsiConsole.MarkupLine("BotNexus config validation [dim](local)[/]");
        AnsiConsole.MarkupLine($"Config path: [dim]{CliText.SafeDisplay(configPath)}[/]");

        if (!ConfigPresence.Exists(configPath))
        {
            PrintResult(
                valid: false,
                warnings: [],
                errors:
                [
                    $"No configuration found at '{configPath}' or in a SQLite store beside it.",
                    "Create ~/.botnexus/config.json (or set BOTNEXUS_HOME) and retry."
                ]);
            return 1;
        }

        // Parse failures have to be caught here explicitly. The loader deliberately falls back to
        // defaults on unreadable JSON so the gateway stays up, which is right for the gateway - but
        // it means the accessor below hands back a pristine PlatformConfig for a file that is not
        // JSON at all. Validating that reported "VALID" for a config the gateway could not read and
        // was silently ignoring, which is the opposite of what this command exists to tell you.
        string rawJson;
        try
        {
            rawJson = await File.ReadAllTextAsync(configPath, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PrintResult(valid: false, warnings: [], errors: [$"Unable to read config: {ex.Message}"]);
            return 1;
        }

        try
        {
            using var _ = JsonDocument.Parse(rawJson, new JsonDocumentOptions { AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            PrintResult(
                valid: false,
                warnings: [],
                errors:
                [
                    $"Config file is not valid JSON. {ex.Message}",
                    "The gateway ignores an unreadable config and runs on defaults, so this would not "
                    + "have surfaced as a startup failure - fix the JSON and restart to apply the file."
                ]);
            return 1;
        }

        PlatformConfig config;
        try
        {
            config = PlatformConfigAccessor.Shared.Get(configPath);
        }
        catch (Exception ex)
        {
            PrintResult(valid: false, warnings: [], errors: [$"Unable to load config: {ex.Message}"]);
            return 1;
        }

        var errors = PlatformConfigLoader.Validate(config).Concat(configMutation.ProviderAuth.CollectErrors(config)).ToList();
        var warnings = PlatformConfigLoader.ValidateWarnings(config);
        if (verbose)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[dim]Validation trace:[/]");
            AnsiConsole.MarkupLine($"[dim]- Loaded config file: {CliText.SafeDisplay(configPath)}[/]");
            AnsiConsole.MarkupLine($"[dim]- Ran {nameof(PlatformConfigLoader)}.{nameof(PlatformConfigLoader.Validate)}[/]");
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[dim]Config details:[/]");
            AnsiConsole.WriteLine(JsonSerializer.Serialize(config, CreateWriteJsonOptions()));
        }

        PrintResult(valid: errors.Count == 0, warnings, errors);
        return errors.Count == 0 ? 0 : 1;
    }

    public async Task<int> ExecuteRemoteAsync(string? gatewayUrlOverride, bool verbose, CancellationToken cancellationToken, string? token = null)
    {
        var gatewayUrl = ResolveGatewayUrl(gatewayUrlOverride);
        if (!Uri.TryCreate(gatewayUrl, UriKind.Absolute, out var gatewayBaseUri))
        {
            PrintResult(valid: false, warnings: [], errors: [$"Invalid gateway URL '{gatewayUrl}'."]);
            return 1;
        }

        var endpoint = new Uri(gatewayBaseUri, "/api/config/validate");
        AnsiConsole.MarkupLine("BotNexus config validation [dim](remote)[/]");
        AnsiConsole.MarkupLine($"Gateway URL: [dim]{CliText.SafeDisplay(gatewayBaseUri.ToString())}[/]");
        AnsiConsole.MarkupLine($"Endpoint: [dim]{CliText.SafeDisplay(endpoint.ToString())}[/]");

        // #2747 clause 1: routed through the one factory so the credential policy is applied
        // here too - previously this was a bare client that contacted any --gateway-url host
        // unauthenticated, and never presented a credential to a gateway that required one.
        var resolution = GatewayClientFactory.Resolve(
            gatewayBaseUri.ToString(),
            TimeSpan.FromSeconds(30),
            token,
            GatewayClientFactory.DefaultCredentialSource());
        if (resolution.IsRefused)
        {
            PrintResult(valid: false, warnings: [], errors: [resolution.RefusalMessage!]);
            return 1;
        }

        using var httpClient = resolution.Client!;
        HttpResponseMessage response;
        try
        {
            response = await httpClient.GetAsync(endpoint, cancellationToken);
        }
        catch (Exception ex)
        {
            PrintResult(valid: false, warnings: [], errors: [$"Remote validation request failed: {ex.Message}"]);
            return 1;
        }

        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            PrintResult(valid: false, warnings: [], errors: [$"Gateway returned {(int)response.StatusCode} {response.ReasonPhrase}.", payload]);
            return 1;
        }

        ConfigValidationResponse? validation;
        try
        {
            validation = JsonSerializer.Deserialize<ConfigValidationResponse>(payload, CreateReadJsonOptions());
        }
        catch (Exception ex)
        {
            PrintResult(valid: false, warnings: [], errors: [$"Unable to parse gateway response: {ex.Message}", payload]);
            return 1;
        }

        if (validation is null)
        {
            PrintResult(valid: false, warnings: [], errors: ["Gateway response was empty."]);
            return 1;
        }

        if (verbose)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[dim]Validation trace:[/]");
            AnsiConsole.MarkupLine($"[dim]- GET {CliText.SafeDisplay(endpoint.ToString())}[/]");
            AnsiConsole.MarkupLine($"[dim]- HTTP {(int)response.StatusCode} {response.ReasonPhrase}[/]");
            AnsiConsole.MarkupLine($"[dim]- Validated config path: {CliText.SafeDisplay(validation.ConfigPath)}[/]");
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[dim]Response details:[/]");
            AnsiConsole.WriteLine(payload);
        }

        PrintResult(validation.IsValid, validation.Warnings ?? [], validation.Errors ?? []);
        return validation.IsValid ? 0 : 1;
    }

    private static string ResolveGatewayUrl(string? gatewayUrlOverride)
    {
        if (!string.IsNullOrWhiteSpace(gatewayUrlOverride))
            return gatewayUrlOverride;

        try
        {
            // No explicit path: resolve the default the same way the loader did, then read through
            // the provider pipeline like every other call site.
            var config = PlatformConfigAccessor.Shared.Get(
                PlatformConfigLoader.GetDefaultConfigPath(new System.IO.Abstractions.FileSystem()));
            return config.Gateway?.ListenUrl ?? GatewayClientFactory.DefaultUrl;
        }
        catch
        {
            return GatewayClientFactory.DefaultUrl;
        }
    }

    private static void PrintResult(bool valid, IReadOnlyList<string> warnings, IReadOnlyList<string> errors)
    {
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine(valid
            ? "[green]Result: VALID ✓[/]"
            : "[red]Result: INVALID ✗[/]");

        if (warnings.Count > 0)
        {
            AnsiConsole.MarkupLine("\n[yellow]Warnings:[/]");
            foreach (var warning in warnings)
                AnsiConsole.MarkupLine($"  [yellow]•[/] {CliText.SafeDisplay(warning)}");
        }

        if (errors.Count > 0)
        {
            AnsiConsole.MarkupLine("\n[red]Errors:[/]");
            foreach (var error in errors)
                AnsiConsole.MarkupLine($"  [red]•[/] {CliText.SafeDisplay(error)}");
        }

        if (warnings.Count == 0 && errors.Count == 0)
            AnsiConsole.MarkupLine("[dim]No warnings or errors.[/]");
    }

    private static JsonSerializerOptions CreateWriteJsonOptions() => new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static JsonSerializerOptions CreateReadJsonOptions() => new()
    {
        PropertyNameCaseInsensitive = true
    };
}

internal sealed record ConfigValidationResponse(
    bool IsValid,
    string ConfigPath,
    IReadOnlyList<string>? Warnings,
    IReadOnlyList<string>? Errors);

