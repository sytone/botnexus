using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace BotNexus.Integration.ExtensionBoot.Tests;

/// <summary>
/// xUnit collection fixture for the extension-boot smoke gate (issue #2220).
///
/// Lifecycle:
///   1. Locate the repo and build the deployment closure (src/dirs.proj) in Release.
///      This also builds the full extension set under src/extensions/*/bin/Release.
///      Scoped to src/ rather than the whole solution by #2910 - see the comment on
///      step 1 for why the SET is narrowed but the Release CONFIGURATION is not.
///   2. Provision a clean temp BOTNEXUS_HOME with a config that enables extension
///      loading and pins a free listen port.
///   3. Boot the gateway through the real CLI `gateway start --attached --skip-build`,
///      which runs the production <c>ServeCommand.DeployExtensions</c> path and then
///      loads every extension through the isolated ExtensionAssemblyLoadContext.
///   4. Wait for GET /health to return 200.
///
/// All initialization failures are captured (not thrown) so the tests can skip
/// gracefully with full diagnostics rather than surfacing opaque collection-fixture
/// exceptions. The whole point of the gate is to exercise the load path that
/// `botnexus validate`, unit tests, and the default/config/wildcard Docker boot
/// check never take.
/// </summary>
public sealed class ExtensionBootFixture : IAsyncLifetime
{
    private static readonly TimeSpan SolutionBuildTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan GatewayReadyTimeout = TimeSpan.FromMinutes(3);
    private const string ReleasePrebuiltVariable = "BOTNEXUS_TEST_RELEASE_PREBUILT";

    public string RepoRoot { get; private set; } = string.Empty;
    public string SandboxRoot { get; private set; } = string.Empty;
    public string Home { get; private set; } = string.Empty;
    public int GatewayPort { get; private set; }
    public string GatewayBaseUrl => $"http://127.0.0.1:{GatewayPort}";

    public bool Succeeded { get; private set; }
    public string? Error { get; private set; }
    public List<string> Log { get; } = new();

    private ProcessRunner.BackgroundProcess? _gateway;

    public async Task InitializeAsync()
    {
        try
        {
            RepoRoot = RepoLocator.FindRepoRoot();

            var runId = Guid.NewGuid().ToString("N");
            var sandboxFamilyRoot = Path.Combine(Path.GetTempPath(), "botnexus-extboot");

            // See NewUserExperienceFixture: reclaim sandboxes left by a run that was killed.
            BotNexus.Integration.Testing.SandboxProcessGuard.ReapStaleSandboxes(sandboxFamilyRoot);

            SandboxRoot = Path.Combine(sandboxFamilyRoot, runId);
            Home = Path.Combine(SandboxRoot, "home");
            BotNexus.Integration.Testing.SandboxProcessGuard.MarkSandboxOwner(SandboxRoot);
            Directory.CreateDirectory(Home);

            // 1 - build the DEPLOYMENT CLOSURE in Release. This produces both the gateway dll
            //     and the extension bin outputs that DeployExtensions copies. We pre-build
            //     (with --skip-build passed to the gateway) so MSBuild never fights the
            //     running testhost for locked, already-loaded dlls. /nodeReuse:false and
            //     UseSharedCompilation=false force MSBuild + Roslyn to exit cleanly so this
            //     subprocess returns control instead of leaving build nodes attached.
            //
            //     SCOPE (#2910): src/dirs.proj, NOT Directory.Packages.props. The solution carries 112
            //     projects, 57 of them under tests/, and this fixture used to build every one
            //     of them in Release *after* the remote runner had already built the tree in
            //     Debug - 319.3s of a 443s test phase (72%) for three tests that execute in
            //     81ms. src/dirs.proj is the deployment closure and provably emits everything
            //     this gate loads: the Gateway.Api dll, the Cli dll, and all 19 extension
            //     bin/Release outputs. No test assembly is deployed or loaded by the gateway,
            //     so building them here bought nothing.
            //
            //     CONFIGURATION IS LOAD-BEARING - do not "optimise" this to Debug to reuse the
            //     runner's output. GatewayCommand.StartAttachedAsync resolves the host from a
            //     hardcoded bin/Release path and exits 1 with "Release build not found"
            //     otherwise, and ServeCommand.ResolveExtensionOutputDirectory prefers Release
            //     over Debug. A Debug prebuild would either fail outright or deploy through a
            //     different resolution path than production takes, which is precisely the path
            //     this gate exists to exercise (#2220). Narrow the SET, never the CONFIGURATION.
            //
            //     CI builds this exact closure in Release before the test phase and then sets
            //     ReleasePrebuiltVariable. Rebuilding here is not a no-op (the SignalR Blazor
            //     publish targets rerun every time), so it would only add CPU contention and
            //     rewrite bin/Release while sibling test assemblies copy from it. The
            //     configuration and set are unchanged; only the duplicate build is skipped.
            if (string.Equals(Environment.GetEnvironmentVariable(ReleasePrebuiltVariable), "true", StringComparison.OrdinalIgnoreCase))
            {
                Log.Add($"[build] skipped: {ReleasePrebuiltVariable}=true (runner prebuilt src/dirs.proj in Release)");
            }
            else
            {
                Log.Add("[build] dotnet build src/dirs.proj -c Release (prebuild, deployment closure)");
                var buildClock = System.Diagnostics.Stopwatch.StartNew();
                var build = await ProcessRunner.RunAsync(
                    "dotnet",
                    "build src/dirs.proj --configuration Release --nologo --tl:off /nodeReuse:false /p:UseSharedCompilation=false",
                    workingDirectory: RepoRoot,
                    environment: new Dictionary<string, string?> { ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0" },
                    timeout: SolutionBuildTimeout);
                Log.Add($"[build] exit {build.ExitCode} after {buildClock.Elapsed.TotalSeconds:F1}s");
                if (build.ExitCode != 0)
                {
                    Error = $"Solution prebuild exit {build.ExitCode}.\n{build.Combined}";
                    return;
                }
            }

            var cliDll = Path.Combine(
                RepoRoot, "src", "gateway", "BotNexus.Cli", "bin", "Release", "net10.0", "BotNexus.Cli.dll");
            if (!File.Exists(cliDll))
            {
                Error = $"CLI dll not found after build at: {cliDll}";
                return;
            }

            // 2 - provision a config that enables extension loading and pins the port.
            //     Extensions default to {home}/extensions, which is exactly where
            //     DeployExtensions writes them. The gateway honours gateway.listenUrl
            //     over ASPNETCORE_URLS / --port, so we set it explicitly.
            GatewayPort = PickFreePort();
            Log.Add($"[gateway] picked port {GatewayPort}");
            WriteConfig(Path.Combine(Home, "config.json"), GatewayPort);

            // 3 - boot the gateway through the real CLI. --skip-build reuses the
            //     prebuild above; the CLI still runs DeployExtensions and the isolated
            //     ExtensionAssemblyLoadContext load path for the full extension set.
            var env = new Dictionary<string, string?> { ["BOTNEXUS_HOME"] = Home };
            _gateway = ProcessRunner.StartBackground(
                "dotnet",
                $"\"{cliDll}\" gateway start --attached --skip-build --source \"{RepoRoot}\" --target \"{Home}\" --port {GatewayPort}",
                environment: env);

            BotNexus.Integration.Testing.SandboxProcessGuard.RecordSandboxGateway(SandboxRoot, _gateway.ProcessId);

            // 4 - wait for /health.
            var readiness = await WaitForGatewayReadyAsync(GatewayBaseUrl, GatewayReadyTimeout, _gateway);
            Log.Add($"[gateway] {readiness.Detail}");
            if (!readiness.Ready)
            {
                Error = $"Gateway did not become ready on {GatewayBaseUrl}: {readiness.Detail}\n" +
                        $"StdOut:\n{_gateway.SnapshotStdOut()}\nStdErr:\n{_gateway.SnapshotStdErr()}\n" +
                        await DescribeFailureStateAsync(_gateway);
                return;
            }

            Succeeded = true;
        }
        catch (Exception ex)
        {
            Error = ex.ToString();
            Succeeded = false;
        }
    }

    public async Task DisposeAsync()
    {
        if (_gateway is not null)
            await _gateway.DisposeAsync();
        try
        {
            if (!string.IsNullOrEmpty(SandboxRoot) && Directory.Exists(SandboxRoot))
                Directory.Delete(SandboxRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup - locked SQLite/extension dlls on Windows are not
            // worth failing the suite for.
        }
    }

    /// <summary>Snapshot of the gateway process output, for diagnostic assertions.</summary>
    public string GatewayOutput() =>
        _gateway is null ? string.Empty : _gateway.SnapshotCombined();

    private static void WriteConfig(string path, int port)
    {
        // Minimal config: enable extension loading (also the default) and pin the
        // listen URL to the chosen test port. No provider/agent is required to boot
        // and load extensions - the gate is about the assembly-load path, not the LLM.
        var json =
            "{\n" +
            "  \"gateway\": {\n" +
            $"    \"listenUrl\": \"http://127.0.0.1:{port}\",\n" +
            "    \"world\": { \"id\": \"extboot-world\", \"name\": \"Extension Boot World\" },\n" +
            "    \"extensions\": { \"enabled\": true }\n" +
            "  }\n" +
            "}\n";
        File.WriteAllText(path, json, Encoding.UTF8);
    }

    private static int PickFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    private readonly record struct Readiness(bool Ready, string Detail);

    private static async Task<Readiness> WaitForGatewayReadyAsync(
        string baseUrl, TimeSpan timeout, ProcessRunner.BackgroundProcess process)
    {
        // TCP and /health share ONE deadline. The launcher deploys the full extension set
        // (hundreds of MB) before it starts the gateway, so most of the budget can go to
        // the TCP phase on a loaded host; splitting it in half silently gave that phase 90s
        // while the failure message claimed the full timeout.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var uri = new Uri(baseUrl);
        // Poll HasExited rather than awaiting exit: the gateway child inherits the launcher's
        // redirected pipes, so an exit wait would also block on output EOF.
        var tcpReady = await TcpReadinessProbe.WaitForTcpReadyAsync(
            uri.Host, uri.Port, timeout, stopWhen: () => process.HasExited);
        if (process.HasExited)
            return new(false, $"launcher exited with code {process.ExitCode} after {clock.Elapsed.TotalSeconds:F1}s");
        if (!tcpReady)
            return new(false, $"port {uri.Port} accepted no TCP connection within {timeout} (launcher still running)");
        var tcpSeconds = clock.Elapsed.TotalSeconds;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        var last = "no response";
        while (clock.Elapsed < timeout)
        {
            if (process.HasExited)
                return new(false, $"launcher exited with code {process.ExitCode} after {clock.Elapsed.TotalSeconds:F1}s");
            try
            {
                var resp = await http.GetAsync($"{baseUrl}/health");
                if (resp.StatusCode == HttpStatusCode.OK)
                    return new(true, $"TCP ready after {tcpSeconds:F1}s, /health 200 after {clock.Elapsed.TotalSeconds:F1}s");
                last = $"HTTP {(int)resp.StatusCode}";
            }
            catch (Exception ex)
            {
                // Gateway not up yet; retry until deadline.
                last = $"{ex.GetType().Name}: {ex.Message}";
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
        return new(false, $"TCP ready after {tcpSeconds:F1}s but /health was not 200 within {timeout} (last: {last})");
    }

    /// <summary>
    /// Captures what the launcher was doing when readiness failed, so a silent stall can be
    /// told apart from a slow extension deploy, a wedged child or a starved host.
    /// </summary>
    private async Task<string> DescribeFailureStateAsync(ProcessRunner.BackgroundProcess process)
    {
        var report = new StringBuilder();
        report.AppendLine($"Launcher PID {process.ProcessId}, exited={process.HasExited}, exit code={process.ExitCode}");

        try
        {
            var extensions = Path.Combine(Home, "extensions");
            if (Directory.Exists(extensions))
            {
                var files = Directory.GetFiles(extensions, "*", SearchOption.AllDirectories);
                var bytes = files.Sum(file => new FileInfo(file).Length);
                var entries = Directory.GetDirectories(extensions).Select(Path.GetFileName);
                report.AppendLine($"Deployed extensions: {files.Length} files, {bytes / (1024 * 1024)} MB; entries: {string.Join(", ", entries)}");
            }
            else
            {
                report.AppendLine($"Deployed extensions: {extensions} does not exist");
            }
            report.AppendLine($"Home contents: {string.Join(", ", Directory.GetFileSystemEntries(Home).Select(Path.GetFileName))}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.AppendLine($"Sandbox listing failed: {ex.Message}");
        }

        if (OperatingSystem.IsLinux())
        {
            foreach (var file in new[] { "/proc/loadavg", "/proc/pressure/cpu", "/proc/pressure/io", "/proc/pressure/memory" })
            {
                try { report.AppendLine($"{file}: {File.ReadAllText(file).Trim().Replace('\n', ' ')}"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            try
            {
                // Full command lines only for the launcher's own tree; other processes on a
                // shared runner are listed by executable name so their arguments (which may
                // carry other jobs' secrets) never reach test results or artifacts.
                var tree = await ProcessRunner.RunAsync(
                    "ps", "-eo pid,ppid,stat,etime,time,pcpu,rss,wchan:32,args",
                    timeout: TimeSpan.FromSeconds(15));
                report.AppendLine("Launcher process tree (pid ppid stat etime time %cpu rss wchan args):");
                report.AppendLine(DescendantRows(tree.StdOut, process.ProcessId));
                var busiest = await ProcessRunner.RunAsync(
                    "ps", "-eo pid,ppid,stat,etime,time,pcpu,rss,wchan:32,comm --sort=-pcpu",
                    timeout: TimeSpan.FromSeconds(15));
                report.AppendLine("Busiest processes on the host:");
                report.AppendLine(string.Join(Environment.NewLine, busiest.StdOut.Split('\n').Take(16)));
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Type only: ProcessRunner's timeout message embeds the partial host-wide args output.
                report.AppendLine($"ps failed: {ex.GetType().Name}");
            }
        }

        return report.ToString();
    }

    private static string DescendantRows(string psOutput, int rootPid)
    {
        var rows = psOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Select(line => (Line: line, Fields: line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries)))
            .Where(row => row.Fields.Length >= 2 && int.TryParse(row.Fields[0], out _) && int.TryParse(row.Fields[1], out _))
            .Select(row => (row.Line, Pid: int.Parse(row.Fields[0]), Parent: int.Parse(row.Fields[1])))
            .ToList();
        var tree = new HashSet<int> { rootPid };
        bool grew;
        do
        {
            grew = false;
            foreach (var row in rows)
                if (tree.Contains(row.Parent) && tree.Add(row.Pid))
                    grew = true;
        } while (grew);
        var matched = rows.Where(row => tree.Contains(row.Pid)).Select(row => row.Line).ToList();
        return matched.Count == 0 ? "(none - launcher not found in ps output)" : string.Join(Environment.NewLine, matched);
    }
}

[CollectionDefinition(ExtensionBootCollection.Name)]
public sealed class ExtensionBootCollection : ICollectionFixture<ExtensionBootFixture>
{
    public const string Name = "Extension boot smoke gate";
}
