using System.CommandLine;
using BotNexus.Cli.Services;
using BotNexus.Gateway.Configuration;
using Spectre.Console;

namespace BotNexus.Cli.Commands;

/// <summary>
/// Gateway lifecycle management commands: start, stop, status, restart.
/// </summary>
internal sealed class GatewayCommand
{
    private readonly IGatewayProcessManager _processManager;
    private readonly InitCommand _init;
    private readonly CliConfigMutation _configMutation;
    private readonly Func<IOsServiceManager?> _serviceManagerFactory;

    public GatewayCommand(IGatewayProcessManager processManager, InitCommand init, CliConfigMutation configMutation)
        : this(processManager, init, configMutation, OsServiceManagerFactory.Create)
    {
    }

    internal GatewayCommand(
        IGatewayProcessManager processManager,
        InitCommand init,
        CliConfigMutation configMutation,
        Func<IOsServiceManager?> serviceManagerFactory)
    {
        _processManager = processManager;
        _init = init;
        _configMutation = configMutation;
        _serviceManagerFactory = serviceManagerFactory;
    }

    public Command Build(Option<bool> verboseOption, Option<string?> targetOption)
    {
        var command = new Command("gateway", "Manage the BotNexus Gateway lifecycle (start detached, stop, status, restart). For foreground/dev mode use 'serve' or 'serve gateway'");

        // Common options for start/restart
        var portOption = new Option<int>("--port", () => 5005, "Port to listen on.");
        var sourceOption = new Option<string?>("--source", () => null, "Path to the BotNexus repository root. Defaults to ~/botnexus.");

        // Start command
        var attachedOption = new Option<bool>("--attached", "Run in foreground instead of detached mode.");
        var skipBuildOption = new Option<bool>("--skip-build", "Skip the implicit solution rebuild before starting. Use this when you've already built (e.g. CI, tests, or `dotnet build` ran moments ago) — otherwise the rebuild step will fight for file locks if any binary is in use.");
        var startCommand = new Command("start", "Start the gateway process")
        {
            portOption,
            sourceOption,
            attachedOption,
            skipBuildOption
        };
        startCommand.SetHandler(async context =>
        {
            var port = context.ParseResult.GetValueForOption(portOption);
            var source = context.ParseResult.GetValueForOption(sourceOption);
            var target = context.ParseResult.GetValueForOption(targetOption);
            var attached = context.ParseResult.GetValueForOption(attachedOption);
            var skipBuild = context.ParseResult.GetValueForOption(skipBuildOption);
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var repoRoot = CliPaths.ResolveSource(source);
            var home = CliPaths.ResolveTarget(target);
            context.ExitCode = await StartAsync(repoRoot, home, port, attached, verbose, skipBuild, context.GetCancellationToken());
        });

        // Stop command
        var stopCommand = new Command("stop", "Stop the gateway process")
        {
            sourceOption
        };
        stopCommand.SetHandler(async context =>
        {
            var source = context.ParseResult.GetValueForOption(sourceOption);
            var target = context.ParseResult.GetValueForOption(targetOption);
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var repoRoot = CliPaths.ResolveSource(source);
            var home = CliPaths.ResolveTarget(target);
            context.ExitCode = await StopAsync(repoRoot, home, verbose, context.GetCancellationToken());
        });

        // Status command
        var statusCommand = new Command("status", "Check gateway process status");
        statusCommand.SetHandler(async context =>
        {
            var target = context.ParseResult.GetValueForOption(targetOption);
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var home = CliPaths.ResolveTarget(target);
            context.ExitCode = await StatusAsync(home, verbose, context.GetCancellationToken());
        });

        // Restart command
        var restartCommand = new Command("restart", "Restart the gateway process")
        {
            portOption,
            sourceOption
        };
        restartCommand.SetHandler(async context =>
        {
            var port = context.ParseResult.GetValueForOption(portOption);
            var source = context.ParseResult.GetValueForOption(sourceOption);
            var target = context.ParseResult.GetValueForOption(targetOption);
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var repoRoot = CliPaths.ResolveSource(source);
            var home = CliPaths.ResolveTarget(target);
            context.ExitCode = await RestartAsync(repoRoot, home, port, verbose, context.GetCancellationToken());
        });

        command.AddCommand(startCommand);
        command.AddCommand(stopCommand);
        command.AddCommand(statusCommand);
        command.AddCommand(restartCommand);

        // Service install/uninstall commands
        var installCommand = new Command("install", "Install the gateway as an OS service (systemd/Windows Service/launchd)")
        {
            portOption,
            sourceOption
        };
        installCommand.SetHandler(async context =>
        {
            var port = context.ParseResult.GetValueForOption(portOption);
            var source = context.ParseResult.GetValueForOption(sourceOption);
            var target = context.ParseResult.GetValueForOption(targetOption);
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var repoRoot = CliPaths.ResolveSource(source);
            var home = CliPaths.ResolveTarget(target);
            context.ExitCode = await InstallServiceAsync(repoRoot, home, port, verbose, context.GetCancellationToken());
        });

        var uninstallCommand = new Command("uninstall", "Stop and remove the gateway OS service")
        {
            sourceOption
        };
        uninstallCommand.SetHandler(async context =>
        {
            var source = context.ParseResult.GetValueForOption(sourceOption);
            var target = context.ParseResult.GetValueForOption(targetOption);
            var verbose = context.ParseResult.GetValueForOption(verboseOption);
            var repoRoot = CliPaths.ResolveSource(source);
            var home = CliPaths.ResolveTarget(target);
            context.ExitCode = await UninstallServiceAsync(repoRoot, home, verbose, context.GetCancellationToken());
        });

        command.AddCommand(installCommand);
        command.AddCommand(uninstallCommand);

        return command;
    }

    private async Task<int> StartAsync(string repoRoot, string home, int port, bool attached, bool verbose, bool skipBuild, CancellationToken cancellationToken)
    {
        if (attached)
        {
            return await StartAttachedAsync(repoRoot, home, port, verbose, skipBuild, cancellationToken);
        }

        if (!skipBuild)
        {
            var buildResult = await BuildCommand.BuildSolutionAsync(repoRoot, verbose, cancellationToken);
            if (buildResult != 0)
                return buildResult;
        }

        var gatewayDll = Path.Combine(repoRoot, "src", "gateway", "BotNexus.Gateway.Api", "bin", "Release", "net10.0", "BotNexus.Gateway.Api.dll");

        if (!File.Exists(gatewayDll))
        {
            AnsiConsole.MarkupLine($"[red]✗[/] Release build not found at: [dim]{CliText.SafeDisplay(gatewayDll)}[/]");
            return 1;
        }

        var configPath = Path.Combine(home, "config.json");
        if (!File.Exists(configPath))
        {
            AnsiConsole.MarkupLine("[blue][[gateway]][/] No configuration found — creating default config...");
            var initResult = await _init.ExecuteAsync(force: false, verbose, cancellationToken);
            if (initResult != 0)
                return initResult;
            AnsiConsole.MarkupLine("[dim]Configure your gateway via the WebUI at the root URL.[/]");
            AnsiConsole.WriteLine();
        }

        await ServeCommand.ReconcileLifecycleAsync(repoRoot, home, _configMutation.ProviderAuth, verbose, cancellationToken, "gateway");

        // The gateway binds gateway.listenUrl when one is configured, overriding the --urls
        // argument below, so probe where it will actually listen rather than where we asked.
        var gatewayUrl = GatewayProbeUrlResolver.ResolveFromHome(port, home);
        var options = new GatewayStartOptions(
            ExecutablePath: gatewayDll,
            Arguments: $"--urls \"{gatewayUrl}\" --environment Development",
            Attached: false,
            HomePath: home,
            HealthUrl: $"{gatewayUrl}/health"
        );

        GatewayStartResult result;
        var interactive = AnsiConsole.Profile.Capabilities.Interactive;

        if (interactive)
        {
            GatewayStartResult capturedResult = default!;
            await AnsiConsole.Status()
                .Spinner(Spinner.Known.Dots)
                .SpinnerStyle(Style.Parse("blue"))
                .StartAsync("Starting gateway...", async ctx =>
                {
                    capturedResult = await _processManager.StartAsync(options, cancellationToken);
                });
            result = capturedResult;
        }
        else
        {
            result = await _processManager.StartAsync(options, cancellationToken);
        }

        if (result.Success && result.Pid.HasValue)
        {
            var logsPath = Path.Combine(home, "logs", "gateway.log");
            AnsiConsole.WriteLine();

            if (interactive)
            {
                var content =
                    $"[green]✓[/] Running  [dim]PID:[/] [yellow]{result.Pid.Value}[/]\n\n" +
                    $"[dim]URL:[/]   [green]{CliText.SafeDisplay(gatewayUrl)}[/]\n" +
                    $"[dim]Logs:[/]  [dim]{CliText.SafeDisplay(logsPath)}[/]\n" +
                    $"[dim]Stop:[/]  [dim]botnexus gateway stop[/]";
                var panel = new Panel(content)
                {
                    Border = BoxBorder.Rounded,
                    Header = new PanelHeader("[bold blue] BotNexus Gateway [/]"),
                    Padding = new Padding(1, 0)
                };
                AnsiConsole.Write(panel);
            }
            else
            {
                AnsiConsole.MarkupLine($"[green]✓[/] Gateway started (PID [yellow]{result.Pid.Value}[/])");
                AnsiConsole.MarkupLine($"  URL:  [green]{CliText.SafeDisplay(gatewayUrl)}[/]");
                AnsiConsole.MarkupLine($"  Logs: [dim]{CliText.SafeDisplay(logsPath)}[/]");
                AnsiConsole.MarkupLine($"  Stop: [dim]botnexus gateway stop[/]");
            }

            AnsiConsole.WriteLine();
            return 0;
        }
        else
        {
            AnsiConsole.MarkupLine($"[red]✗[/] Failed to start gateway: {CliText.SafeDisplay(result.Message ?? "Unknown error")}");
            return 1;
        }
    }

    private async Task<int> StartAttachedAsync(string repoRoot, string home, int port, bool verbose, bool skipBuild, CancellationToken cancellationToken)
    {
        if (!skipBuild)
        {
            var buildResult = await BuildCommand.BuildSolutionAsync(repoRoot, verbose, cancellationToken);
            if (buildResult != 0)
                return buildResult;
        }

        var gatewayDll = Path.Combine(repoRoot, "src", "gateway", "BotNexus.Gateway.Api", "bin", "Release", "net10.0", "BotNexus.Gateway.Api.dll");

        if (!File.Exists(gatewayDll))
        {
            AnsiConsole.MarkupLine($"[red]✗[/] Release build not found at: [dim]{CliText.SafeDisplay(gatewayDll)}[/]");
            return 1;
        }

        var configPath = Path.Combine(home, "config.json");
        if (!File.Exists(configPath))
        {
            AnsiConsole.MarkupLine("[blue][[gateway]][/] No configuration found — creating default config...");
            var initResult = await _init.ExecuteAsync(force: false, verbose, cancellationToken);
            if (initResult != 0)
                return initResult;
            AnsiConsole.MarkupLine("[dim]Configure your gateway via the WebUI at the root URL.[/]");
            AnsiConsole.WriteLine();
        }

        if (!ServeCommand.IsPortAvailable(port))
        {
            AnsiConsole.MarkupLine($"[red]✗[/] Port [yellow]{port}[/] is already in use.");
            return 1;
        }

        await ServeCommand.ReconcileLifecycleAsync(repoRoot, home, _configMutation.ProviderAuth, verbose, cancellationToken, "gateway");

        // The gateway binds gateway.listenUrl when one is configured, overriding the --urls
        // argument below, so probe where it will actually listen rather than where we asked.
        var gatewayUrl = GatewayProbeUrlResolver.ResolveFromHome(port, home);
        var lastExitCode = 0;

        while (true)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.Write(new Rule("[bold blue]BotNexus Gateway[/]") { Justification = Justify.Left });
            AnsiConsole.MarkupLine($"  [dim]URL:[/]         [green]{CliText.SafeDisplay(gatewayUrl)}[/]");
            AnsiConsole.MarkupLine("  [dim]Environment:[/] Development");
            AnsiConsole.MarkupLine("  Press [yellow]Ctrl+C[/] to stop the gateway.");
            AnsiConsole.WriteLine();

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"\"{gatewayDll}\"",
                UseShellExecute = false
            };
            psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            psi.Environment["ASPNETCORE_URLS"] = gatewayUrl;
            psi.Environment["BOTNEXUS_HOME"] = home;
            ServeCommand.ApplyCrashDumpEnvironment(psi, home);

            using var process = System.Diagnostics.Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start Gateway process.");

            lastExitCode = await ForegroundGatewayLifecycle.WaitForExitAsync(
                process,
                _processManager,
                home,
                gatewayDll,
                gatewayUrl,
                cancellationToken);

            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine($"[dim]Gateway exited (code [yellow]{lastExitCode}[/]).[/]");

            if (cancellationToken.IsCancellationRequested)
                break;

            if (!await ServeCommand.WaitForRestartOrQuitAsync(5, cancellationToken))
                break;
        }

        return lastExitCode;
    }

    internal static string ResolveGatewayBinaryPath(string repoRoot)
        => Path.Combine(repoRoot, "src", "gateway", "BotNexus.Gateway.Api", "bin", "Release", "net10.0", "BotNexus.Gateway.Api.dll");

    private async Task<int> StopAsync(string repoRoot, string home, bool verbose, CancellationToken cancellationToken)
    {
        var interactive = AnsiConsole.Profile.Capabilities.Interactive;
        var gatewayBinary = ResolveGatewayBinaryPath(repoRoot);
        var gatewayUrl = GatewayProbeUrlResolver.ResolveFromHome(
            fallbackPort: 5005,
            homePath: home);
        GatewayStopResult result;

        if (interactive)
        {
            GatewayStopResult capturedResult = default!;
            await AnsiConsole.Status()
                .Spinner(Spinner.Known.Dots)
                .SpinnerStyle(Style.Parse("blue"))
                .StartAsync("Stopping gateway...", async ctx =>
                {
                    capturedResult = await _processManager.StopAsync(home, gatewayBinary, cancellationToken, gatewayUrl);
                });
            result = capturedResult;
        }
        else
        {
            result = await _processManager.StopAsync(home, gatewayBinary, cancellationToken, gatewayUrl);
        }

        if (result.Outcome == GatewayStopOutcome.Stopped)
        {
            AnsiConsole.MarkupLine($"[green]✓[/] {CliText.SafeDisplay(result.Message ?? "Gateway stopped")}");
            return 0;
        }

        var message = result.Message ?? (result.Outcome == GatewayStopOutcome.NotRunning
            ? "No running gateway could be identified"
            : "Failed to stop gateway");
        AnsiConsole.MarkupLine($"[red]✗[/] {CliText.SafeDisplay(message)}");
        return 1;
    }

    private async Task<int> StatusAsync(string home, bool verbose, CancellationToken cancellationToken)
    {
        var interactive = AnsiConsole.Profile.Capabilities.Interactive;
        var repoRoot = CliPaths.ResolveSource(explicitSource: null);
        var gatewayBinaryPath = ResolveGatewayBinaryPath(repoRoot);
        var healthUrl = GatewayProbeUrlResolver.ResolveFromHome(
            fallbackPort: 5005,
            homePath: home) + "/health";
        GatewayStatus status;

        if (interactive)
        {
            GatewayStatus capturedStatus = default!;
            await AnsiConsole.Status()
                .Spinner(Spinner.Known.Dots)
                .SpinnerStyle(Style.Parse("blue"))
                .StartAsync("Checking gateway status...", async ctx =>
                {
                    capturedStatus = await _processManager.GetStatusAsync(home, gatewayBinaryPath, healthUrl, cancellationToken);
                });
            status = capturedStatus;
        }
        else
        {
            status = await _processManager.GetStatusAsync(home, gatewayBinaryPath, healthUrl, cancellationToken);
        }

        AnsiConsole.WriteLine();
        AnsiConsole.Write(new Rule("[bold blue]Gateway Status[/]") { Justification = Justify.Left });

        switch (status.State)
        {
            case GatewayState.Running when status.Pid.HasValue:
                if (status.ProbeResult == GatewayProbeResult.ReachableNoAuth)
                {
                    // Process is alive but gateway is rejecting requests with 401/403.
                    // Distinguish clearly from healthy -- user needs to fix auth config.
                    if (interactive)
                    {
                        var authContent =
                            $"[yellow]\u25cf Running (auth error)[/]\n\n" +
                            $"[dim]PID:[/]    [yellow]{status.Pid.Value}[/]\n" +
                            (status.Uptime.HasValue ? $"[dim]Uptime:[/] [dim]{FormatUptime(status.Uptime.Value)}[/]\n" : string.Empty) +
                            "[yellow]Warning:[/] Gateway returned HTTP 401/403 -- API token may be missing or invalid.\n" +
                            "[dim]Check your config.json apiKey or set BOTNEXUS_API_KEY if required.[/]";
                        AnsiConsole.Write(new Panel(authContent.TrimEnd())
                        {
                            Border = BoxBorder.Rounded,
                            Padding = new Padding(1, 0)
                        });
                    }
                    else
                    {
                        AnsiConsole.MarkupLine($"[yellow]\u25cf[/] Gateway is running (auth error)");
                        AnsiConsole.MarkupLine($"  PID:    [yellow]{status.Pid.Value}[/]");
                        if (status.Uptime.HasValue)
                            AnsiConsole.MarkupLine($"  Uptime: [dim]{FormatUptime(status.Uptime.Value)}[/]");
                        AnsiConsole.MarkupLine("[yellow]Warning:[/] Gateway returned HTTP 401/403 -- API token may be missing or invalid.");
                    }
                    return 2; // distinct exit code: running but not authenticated
                }

                if (interactive)
                {
                    var content = $"[green]\u25cf Running[/]\n\n" +
                        $"[dim]PID:[/]    [yellow]{status.Pid.Value}[/]\n" +
                        (status.Uptime.HasValue ? $"[dim]Uptime:[/] [dim]{FormatUptime(status.Uptime.Value)}[/]" : string.Empty);
                    AnsiConsole.Write(new Panel(content.TrimEnd())
                    {
                        Border = BoxBorder.Rounded,
                        Padding = new Padding(1, 0)
                    });
                }
                else
                {
                    AnsiConsole.MarkupLine($"[green]\u25cf[/] Gateway is running");
                    AnsiConsole.MarkupLine($"  PID:    [yellow]{status.Pid.Value}[/]");
                    if (status.Uptime.HasValue)
                        AnsiConsole.MarkupLine($"  Uptime: [dim]{FormatUptime(status.Uptime.Value)}[/]");
                }
                return 0;

            case GatewayState.NotRunning:
                if (interactive)
                {
                    AnsiConsole.Write(new Panel("[dim]● Not running[/]")
                    {
                        Border = BoxBorder.Rounded,
                        Padding = new Padding(1, 0)
                    });
                }
                else
                {
                    AnsiConsole.MarkupLine("[dim]● Gateway is not running[/]");
                    if (verbose && !string.IsNullOrWhiteSpace(status.Message))
                        AnsiConsole.MarkupLine($"  [dim]{CliText.SafeDisplay(status.Message)}[/]");
                }
                return 0;

            case GatewayState.Unknown:
            default:
                AnsiConsole.MarkupLine($"[yellow]●[/] Gateway state is unknown");
                if (!string.IsNullOrWhiteSpace(status.Message))
                    AnsiConsole.MarkupLine($"  [dim]{CliText.SafeDisplay(status.Message)}[/]");
                return 1;
        }
    }

    private async Task<int> RestartAsync(string repoRoot, string home, int port, bool verbose, CancellationToken cancellationToken)
    {
        var interactive = AnsiConsole.Profile.Capabilities.Interactive;
        var gatewayBinary = ResolveGatewayBinaryPath(repoRoot);
        var gatewayUrl = GatewayProbeUrlResolver.ResolveFromHome(
            fallbackPort: port,
            homePath: home);

        // Stop
        GatewayStopResult stopResult;
        if (interactive)
        {
            GatewayStopResult capturedStop = default!;
            await AnsiConsole.Status()
                .Spinner(Spinner.Known.Dots)
                .SpinnerStyle(Style.Parse("blue"))
                .StartAsync("Stopping gateway...", async ctx =>
                {
                    capturedStop = await _processManager.StopAsync(home, gatewayBinary, cancellationToken, gatewayUrl);
                });
            stopResult = capturedStop;
        }
        else
        {
            AnsiConsole.MarkupLine("[blue][[gateway]][/] Stopping gateway...");
            stopResult = await _processManager.StopAsync(home, gatewayBinary, cancellationToken, gatewayUrl);
        }

        if (stopResult.Outcome == GatewayStopOutcome.Stopped)
        {
            AnsiConsole.MarkupLine("[green]✓[/] Gateway stopped");
        }
        else if (stopResult.Outcome == GatewayStopOutcome.NotRunning)
        {
            AnsiConsole.MarkupLine("[dim]○ Gateway is not running[/]");
        }
        else
        {
            AnsiConsole.MarkupLine($"[red]✗[/] Stop failed: {CliText.SafeDisplay(stopResult.Message ?? "unknown")}");
            return 1;
        }

        await Task.Delay(1000, cancellationToken);

        // Start
        return await StartAsync(repoRoot, home, port, attached: false, verbose, skipBuild: false, cancellationToken);
    }

    private static string FormatUptime(TimeSpan uptime)
    {
        if (uptime.TotalDays >= 1)
            return $"{(int)uptime.TotalDays}d {uptime.Hours}h {uptime.Minutes}m";
        if (uptime.TotalHours >= 1)
            return $"{(int)uptime.TotalHours}h {uptime.Minutes}m {uptime.Seconds}s";
        if (uptime.TotalMinutes >= 1)
            return $"{(int)uptime.TotalMinutes}m {uptime.Seconds}s";
        return $"{uptime.Seconds}s";
    }

    private static async Task<int> InstallServiceAsync(string repoRoot, string home, int port, bool verbose, CancellationToken cancellationToken)
    {
        var manager = OsServiceManagerFactory.Create();
        if (manager is null)
        {
            AnsiConsole.MarkupLine("[red]\u2717[/] OS service installation is not supported on this platform.");
            return 1;
        }

        AnsiConsole.MarkupLine($"[blue][[gateway]][/] Installing as {manager.ServiceManagerName}...");

        var gatewayDll = Path.Combine(repoRoot, "src", "gateway", "BotNexus.Gateway.Api", "bin", "Release", "net10.0", "BotNexus.Gateway.Api.dll");
        if (!File.Exists(gatewayDll))
        {
            AnsiConsole.MarkupLine($"[red]\u2717[/] Release build not found at: [dim]{CliText.SafeDisplay(gatewayDll)}[/]");
            AnsiConsole.MarkupLine("[dim]Run 'dotnet build -c Release' first.[/]");
            return 1;
        }

        var serviceExecutable = GatewayProcessManager.ResolveApphostPath(gatewayDll) ?? gatewayDll;
        var result = await manager.InstallAsync(serviceExecutable, home, port, cancellationToken);

        if (result.Success)
        {
            AnsiConsole.MarkupLine($"[green]\u2713[/] {CliText.SafeDisplay(result.Message)}");
            if (verbose)
            {
                AnsiConsole.MarkupLine($"  [dim]Manager:[/] {manager.ServiceManagerName}");
                AnsiConsole.MarkupLine($"  [dim]Binary:[/]  {CliText.SafeDisplay(serviceExecutable)}");
                AnsiConsole.MarkupLine($"  [dim]Home:[/]    {CliText.SafeDisplay(home)}");
                AnsiConsole.MarkupLine($"  [dim]Port:[/]    {port}");
            }
            return 0;
        }

        AnsiConsole.MarkupLine($"[red]\u2717[/] {CliText.SafeDisplay(result.Message)}");
        return 1;
    }

    private async Task<int> UninstallServiceAsync(
        string repoRoot,
        string home,
        bool verbose,
        CancellationToken cancellationToken)
    {
        var manager = _serviceManagerFactory();
        if (manager is null)
        {
            AnsiConsole.MarkupLine("[red]\u2717[/] OS service management is not supported on this platform.");
            return 1;
        }

        var gatewayBinary = ResolveGatewayBinaryPath(repoRoot);
        var gatewayUrl = GatewayProbeUrlResolver.ResolveFromHome(
            fallbackPort: GatewayDefaults.ListenPort,
            homePath: home);

        AnsiConsole.MarkupLine($"[blue][[gateway]][/] Stopping gateway before removing {manager.ServiceManagerName} service...");
        var lifecycle = new GatewayServiceLifecycle(_processManager);
        var result = await lifecycle.StopAndRemoveAsync(
            manager,
            home,
            gatewayBinary,
            gatewayUrl,
            cancellationToken);

        if (result.Success)
        {
            AnsiConsole.MarkupLine($"[green]\u2713[/] {CliText.SafeDisplay(result.Message)}");
            return 0;
        }

        AnsiConsole.MarkupLine($"[red]\u2717[/] {CliText.SafeDisplay(result.Message)}");
        return 1;
    }
}
