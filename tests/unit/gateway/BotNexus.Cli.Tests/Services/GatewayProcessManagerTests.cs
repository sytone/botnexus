using System.Diagnostics;
using BotNexus.Cli.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace BotNexus.Cli.Tests.Services;

public sealed class GatewayProcessManagerTests : IDisposable
{
    private readonly string _testPidDirectory;
    private readonly GatewayProcessManager _manager;
    private readonly IHealthChecker _healthChecker;

    public GatewayProcessManagerTests()
    {
        _testPidDirectory = Path.Combine(Path.GetTempPath(), $"botnexus-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testPidDirectory);

        _healthChecker = Substitute.For<IHealthChecker>();
        _manager = new GatewayProcessManager(_healthChecker, NullLogger<GatewayProcessManager>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testPidDirectory))
        {
            Directory.Delete(_testPidDirectory, recursive: true);
        }
    }

    [Fact]
    public void ResolveLaunchTarget_PrefersApphostExe_WhenPresentNextToDll()
    {
        // Arrange: a fake published layout with an apphost exe next to the managed DLL.
        var dllPath = Path.Combine(_testPidDirectory, "BotNexus.Gateway.Api.dll");
        File.WriteAllText(dllPath, "managed");
        var apphostName = OperatingSystem.IsWindows() ? "BotNexus.Gateway.Api.exe" : "BotNexus.Gateway.Api";
        var apphostPath = Path.Combine(_testPidDirectory, apphostName);
        File.WriteAllText(apphostPath, "native");
        var options = new GatewayStartOptions(
            ExecutablePath: dllPath,
            Arguments: "--foo bar",
            HomePath: _testPidDirectory,
            HealthUrl: "http://localhost:6123/health");

        // Act
        var (fileName, arguments) = _manager.ResolveLaunchTarget(options);

        // Assert: launch the apphost directly so the process name is NOT "dotnet" (issue #2199).
        Assert.Equal(apphostPath, fileName);
        Assert.DoesNotContain("dotnet", fileName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("--foo bar", arguments);
    }

    [Fact]
    public void ResolveLaunchTarget_FallsBackToDotnetHost_WhenNoApphostPresent()
    {
        // Arrange: only the managed DLL exists (framework-dependent, no native host).
        var dllPath = Path.Combine(_testPidDirectory, "BotNexus.Gateway.Api.dll");
        File.WriteAllText(dllPath, "managed");
        var options = new GatewayStartOptions(
            ExecutablePath: dllPath,
            Arguments: "--foo bar",
            HomePath: _testPidDirectory,
            HealthUrl: "http://localhost:6123/health");

        // Act
        var (fileName, arguments) = _manager.ResolveLaunchTarget(options);

        // Assert
        Assert.Equal("dotnet", fileName);
        Assert.Equal($"\"{dllPath}\" --foo bar", arguments);
    }

    [Fact]
    public async Task StartAsync_UsesSixtySecondDefaultReadinessTimeoutAndEffectiveHealthUrl()
    {
        await using var child = new ControlledReadinessChild();
        ConfigureReadiness(child, healthy: true);
        var options = child.Options(_testPidDirectory, healthUrl: "http://localhost:6123/health");

        var result = await child.StartAsync(_healthChecker, options).WaitAsync(TimeSpan.FromMinutes(2));

        result.Success.ShouldBeTrue();
        result.Pid.ShouldBe(await child.Ready);
        child.HasExited.ShouldBeFalse();
        await _healthChecker.Received(1).WaitForHealthyAsync(
            "http://localhost:6123/health",
            TimeSpan.FromSeconds(60),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StartAsync_WhenProcessExitsDuringReadiness_FailsPromptlyWithExitCode()
    {
        await using var child = new ControlledReadinessChild();
        var healthCheckStarted = ConfigurePendingReadiness(child);
        var startTask = child.StartAsync(_healthChecker, child.Options(_testPidDirectory));
        await healthCheckStarted.WaitAsync(TimeSpan.FromMinutes(2));

        // The real child exits while health remains pending; exit must cancel that operation.
        await child.ExitAsync(37);
        var result = await startTask.WaitAsync(TimeSpan.FromMinutes(2));

        result.Success.ShouldBeFalse();
        result.Pid.ShouldBe(await child.Ready);
        result.Message.ShouldNotBeNull();
        result.Message.ShouldContain("exited");
        result.Message.ShouldContain("exit code 37,");
        child.HasExited.ShouldBeTrue();
    }

    [Fact]
    public async Task StartAsync_WhenProcessAliveButReadinessTimesOut_ReportsAliveAndUnhealthy()
    {
        await using var child = new ControlledReadinessChild();
        ConfigureReadiness(child, healthy: false);
        var options = child.Options(_testPidDirectory, TimeSpan.FromMilliseconds(50));

        var result = await child.StartAsync(_healthChecker, options).WaitAsync(TimeSpan.FromMinutes(2));

        result.Success.ShouldBeFalse();
        result.Pid.ShouldBe(await child.Ready);
        result.Message.ShouldNotBeNull();
        result.Message.ShouldContain("alive");
        result.Message.ShouldContain("not healthy");
        child.HasExited.ShouldBeFalse();
    }

    [Fact]
    public async Task StartAsync_WhenReadinessIsCancelled_PropagatesCancellation()
    {
        await using var child = new ControlledReadinessChild();
        var healthCheckStarted = ConfigurePendingReadiness(child);
        using var cancellation = new CancellationTokenSource();
        var startTask = child.StartAsync(_healthChecker, child.Options(_testPidDirectory), cancellation.Token);
        await healthCheckStarted.WaitAsync(TimeSpan.FromMinutes(2));
        child.HasExited.ShouldBeFalse();
        await cancellation.CancelAsync();

        var exception = await Should.ThrowAsync<OperationCanceledException>(
            () => startTask.WaitAsync(TimeSpan.FromMinutes(2)));
        exception.CancellationToken.IsCancellationRequested.ShouldBeTrue();
        child.HasExited.ShouldBeFalse();
    }

    private void ConfigureReadiness(ControlledReadinessChild child, bool healthy)
    {
        _healthChecker.WaitForHealthyAsync(
            Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                _ = await child.Ready.WaitAsync(TimeSpan.FromMinutes(2), call.Arg<CancellationToken>());
                return healthy;
            });
    }

    private Task ConfigurePendingReadiness(ControlledReadinessChild child)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _healthChecker.WaitForHealthyAsync(
            Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                _ = await child.Ready.WaitAsync(TimeSpan.FromMinutes(2), call.Arg<CancellationToken>());
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                return false;
            });
        return started.Task;
    }

    [Fact]
    public async Task StartAsync_ParallelReadinessAttempts_KeepEightChildrenAndPidFilesIsolated()
    {
        var allReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remaining = 8;
        var pids = await Task.WhenAll(Enumerable.Range(0, 8).Select(async index =>
        {
            using var test = new GatewayProcessManagerTests();
            await using var child = new ControlledReadinessChild();
            test._healthChecker.WaitForHealthyAsync(
                Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    _ = await child.Ready.WaitAsync(TimeSpan.FromMinutes(2), call.Arg<CancellationToken>());
                    if (Interlocked.Decrement(ref remaining) == 0)
                        allReady.SetResult();
                    // All eight children must be alive together before any readiness result is released.
                    await allReady.Task.WaitAsync(TimeSpan.FromMinutes(2), call.Arg<CancellationToken>());
                    return index % 2 == 0;
                });
            var result = await child.StartAsync(test._healthChecker, child.Options(test._testPidDirectory))
                .WaitAsync(TimeSpan.FromMinutes(2));
            var pid = await child.Ready;
            result.Pid.ShouldBe(pid);
            result.Success.ShouldBe(index % 2 == 0);
            child.HasExited.ShouldBeFalse();
            var recordText = await File.ReadAllTextAsync(test.GetPidFilePath());
            GatewayPidFile.TryParse(recordText, out var record).ShouldBeTrue();
            record.ShouldNotBeNull();
            record.Pid.ShouldBe(pid);
            if (!result.Success)
            {
                result.Message.ShouldNotBeNull();
                result.Message.ShouldContain("alive");
                result.Message.ShouldContain("not healthy");
            }
            return pid;
        }));
        pids.Distinct().Count().ShouldBe(8);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ControlledReadinessChild_DisposalAfterEachReadinessOutcome_ReapsOwnedProcess(int outcome)
    {
        using var cancellation = new CancellationTokenSource();
        using var process = await ExerciseOutcomeAsync();
        process.HasExited.ShouldBeTrue();

        async Task<Process> ExerciseOutcomeAsync()
        {
            await using var child = new ControlledReadinessChild();
            _healthChecker.WaitForHealthyAsync(
                Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    _ = await child.Ready.WaitAsync(TimeSpan.FromMinutes(2), call.Arg<CancellationToken>());
                    if (outcome == 2)
                        throw new InvalidOperationException("Injected readiness failure.");
                    if (outcome == 3)
                        await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                    return outcome == 0;
                });
            var startTask = child.StartAsync(_healthChecker, child.Options(_testPidDirectory), cancellation.Token);
            var pid = await child.Ready.WaitAsync(TimeSpan.FromMinutes(2));
            var ownedProcess = Process.GetProcessById(pid);
            try
            {
                if (outcome == 2)
                    _ = await Should.ThrowAsync<InvalidOperationException>(() => startTask.WaitAsync(TimeSpan.FromMinutes(2)));
                else if (outcome == 3)
                {
                    await cancellation.CancelAsync();
                    _ = await Should.ThrowAsync<OperationCanceledException>(() => startTask.WaitAsync(TimeSpan.FromMinutes(2)));
                }
                else
                    (await startTask.WaitAsync(TimeSpan.FromMinutes(2))).Success.ShouldBe(outcome == 0);
                ownedProcess.HasExited.ShouldBeFalse();
                return ownedProcess;
            }
            catch
            {
                ownedProcess.Dispose();
                throw;
            }
        }
    }

    [Fact]
    public async Task StartAsync_WhenAlreadyRunning_ReturnsAlreadyRunningResult()
    {
        // Write an identity-bearing PID file for the current process (definitely running).
        var currentProcess = Process.GetCurrentProcess();
        var currentPid = currentProcess.Id;
        await WriteIdentityPidFileAsync(currentProcess);

        var options = new GatewayStartOptions(
            ExecutablePath: Path.Combine(_testPidDirectory, "must-not-launch.dll"),
            Arguments: null,
            HomePath: _testPidDirectory);

        var result = await _manager.StartAsync(options);

        result.Success.ShouldBeFalse();
        result.Pid.ShouldBe(currentPid);
        result.Message.ShouldNotBeNull();
        var message = result.Message ?? throw new InvalidOperationException("Expected status message.");
        message.ShouldContain("already running");
    }

    [Fact]
    public async Task StartAsync_WhenStalePidExists_CleansAndStartsSuccessfully()
    {
        // A legacy bare PID is unverifiable even when it names a live process. Start must
        // replace that stale record without signalling the unrelated process.
        using var unrelatedProcess = Process.GetCurrentProcess();
        await WritePidFileAsync(unrelatedProcess.Id);

        // PID file should be cleaned up before attempting to start
        var pidFilePath = GetPidFilePath();
        File.Exists(pidFilePath).ShouldBeTrue();

        await using var child = new ControlledReadinessChild();
        ConfigureReadiness(child, healthy: true);
        var result = await child.StartAsync(_healthChecker, child.Options(_testPidDirectory))
            .WaitAsync(TimeSpan.FromMinutes(2));

        result.Success.ShouldBeTrue();
        result.Pid.ShouldBe(await child.Ready);
        child.HasExited.ShouldBeFalse();
        var replacementText = await File.ReadAllTextAsync(pidFilePath);
        GatewayPidFile.TryParse(replacementText, out var replacement).ShouldBeTrue();
        replacement.ShouldNotBeNull();
        replacement.Pid.ShouldBe(await child.Ready);
        using var process = Process.GetProcessById(replacement.Pid);
        GatewayPidFile.Verify(replacement, process).ShouldBe(GatewayIdentityMatch.Match);
        unrelatedProcess.HasExited.ShouldBeFalse();
    }

    [Fact]
    public async Task StopAsync_WhenNotRunning_ReturnsNotRunningResult()
    {
        var result = await _manager.StopAsync(_testPidDirectory);

        result.Success.ShouldBeTrue();
        result.Message.ShouldNotBeNull();
        var message = result.Message ?? throw new InvalidOperationException("Expected status message.");
        message.ShouldContain("not running");
    }

    [Fact]
    public async Task StopAsync_WhenPidFileExistsButProcessDead_CleansStalePid()
    {
        // Write a PID file with a definitely-dead PID
        await WritePidFileAsync(99999);

        var result = await _manager.StopAsync(_testPidDirectory);

        result.Success.ShouldBeTrue();
        result.Message.ShouldNotBeNull();
        var message = result.Message ?? throw new InvalidOperationException("Expected status message.");
        message.ShouldContain("stale PID");

        // PID file should be cleaned up
        var pidFilePath = GetPidFilePath();
        File.Exists(pidFilePath).ShouldBeFalse();
    }

    [Fact]
    public async Task StopAsync_WhenRunning_DeletesPidFile()
    {
        // Start a simple long-running process we can kill
        var psi = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            Arguments = OperatingSystem.IsWindows() ? "/c timeout /t 30" : "-c \"sleep 30\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var process = Process.Start(psi);
        process.ShouldNotBeNull();

        try
        {
            // Write the PID file WITH identity so the kill is authorised (issue #2369).
            await WriteIdentityPidFileAsync(process);

            var result = await _manager.StopAsync(_testPidDirectory);

            result.Success.ShouldBeTrue();
            result.Message.ShouldNotBeNull();
            var message = result.Message ?? throw new InvalidOperationException("Expected status message.");
            message.ShouldContain("stopped");

            // PID file should be deleted
            var pidFilePath = GetPidFilePath();
            File.Exists(pidFilePath).ShouldBeFalse();
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(1000);
                }
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    [Fact]
    public async Task GetStatusAsync_WhenNotRunning_ReturnsNotRunningStatus()
    {
        var status = await _manager.GetStatusAsync(_testPidDirectory);

        status.State.ShouldBe(GatewayState.NotRunning);
        status.Pid.ShouldBeNull();
        status.Uptime.ShouldBeNull();
        status.Message.ShouldNotBeNull();
        var message = status.Message ?? throw new InvalidOperationException("Expected status message.");
        message.ShouldContain("No PID file");
    }

    [Fact]
    public async Task GetStatusAsync_WhenStalePidExists_PreservesAndReturnsNotRunning()
    {
        // Write a PID file with a definitely-dead PID
        await WritePidFileAsync(99999);

        var status = await _manager.GetStatusAsync(_testPidDirectory);

        status.State.ShouldBe(GatewayState.NotRunning);
        status.Pid.ShouldBeNull();
        status.Uptime.ShouldBeNull();
        status.Message.ShouldNotBeNull();
        var message = status.Message ?? throw new InvalidOperationException("Expected status message.");
        message.ShouldContain("no longer exists");

        // Status is diagnostic-only; lifecycle commands own cleanup.
        var pidFilePath = GetPidFilePath();
        File.Exists(pidFilePath).ShouldBeTrue();
    }

    [Fact]
    public async Task GetStatusAsync_WhenProcessHasExited_PreservesPidFile()
    {
        // Start a long-running dotnet process (which will pass the name check)
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = "--info",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };

        var process = Process.Start(psi);
        process.ShouldNotBeNull();

        try
        {
            // Drain the redirected stdout while waiting: `dotnet --info` writes more than the
            // 4 KiB Windows anonymous-pipe buffer on hosts with several SDKs, and an undrained pipe
            // blocks the child in its write so WaitForExitAsync never completes.
            var drained = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            _ = await drained;

            await WriteIdentityPidFileAsync(process);

            var status = await _manager.GetStatusAsync(_testPidDirectory);

            status.State.ShouldBe(GatewayState.NotRunning);
            File.Exists(GetPidFilePath()).ShouldBeTrue();
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(1000);
                }
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    [Fact]
    public async Task GetStatusAsync_WhenDotnetProcessRunning_ReturnsRunningWithUptime()
    {
        // dotnet --version exits immediately; use the current test process instead
        // as it is definitely alive and the name check accepts any dotnet process
        var currentProcess = Process.GetCurrentProcess();
        await WriteIdentityPidFileAsync(currentProcess);

        var status = await _manager.GetStatusAsync(_testPidDirectory);

        // Current process is alive and named "dotnet" (test runner)
        status.State.ShouldBe(GatewayState.Running);
        status.Pid.ShouldBe(currentProcess.Id);
        status.Uptime.ShouldNotBeNull();
        status.Message.ShouldNotBeNull();
        var runningMessage = status.Message ?? throw new InvalidOperationException("Expected status message.");
        runningMessage.ShouldContain("Running");
    }

    [Fact]
    public async Task GetStatusAsync_WhenPidRecycled_ReturnsNotRunning()
    {
        // Simulate PID recycling: write a dead PID — state is NotRunning.
        await WritePidFileAsync(99999);

        var status = await _manager.GetStatusAsync(_testPidDirectory);

        status.State.ShouldBe(GatewayState.NotRunning);
        status.Pid.ShouldBeNull();

        // Status preserves stale diagnostic evidence for lifecycle commands.
        var pidFilePath = GetPidFilePath();
        File.Exists(pidFilePath).ShouldBeTrue();
    }

    [Fact]
    public async Task StopAsync_WhenProcessDoesNotExitInTime_ReturnsFailed()
    {
        // The GatewayProcessManager supports an injectable waitForExitOverride for testability.
        // We inject a delegate that always returns false (process never exits) so the !exited
        // path is reliably triggered without relying on OS-level timing.
        // This test FAILS before the fix because StopAsync currently returns Success=true
        // even when !exited.
        var neverExitsManager = new GatewayProcessManager(
            _healthChecker,
            NullLogger<GatewayProcessManager>.Instance,
            waitForExitTimeout: TimeSpan.FromMilliseconds(1),
            waitForExitOverride: (_, _) => false); // always report: process did not exit

        var psi = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sleep",
            Arguments = OperatingSystem.IsWindows() ? "/c timeout /t 30" : "30",
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        var process = Process.Start(psi);
        process.ShouldNotBeNull();

        try
        {
            await WriteIdentityPidFileAsync(process);

            // #2825: wait until the spawned process is genuinely running before stopping it.
            // StopAsync treats an absent process as "nothing to stop" and returns success, so
            // on a loaded container - where Process.Start returns before the OS has scheduled
            // the child - the override path was never reached and the test saw Success=true.
            // That reported a product defect for a scheduling delay. The assertion below is
            // unchanged: the override still must force the !exited path and yield a failure.
            await TestAwait.EventuallyAsync(
                () =>
                {
                    try
                    {
                        return !Process.GetProcessById(process.Id).HasExited;
                    }
                    catch (ArgumentException)
                    {
                        return false;
                    }
                },
                $"spawned process {process.Id} to become visible to the operating system",
                timeout: TimeSpan.FromSeconds(30));

            var result = await neverExitsManager.StopAsync(_testPidDirectory);

            // Process reported as still running (override returned false) — MUST return failure.
            result.Success.ShouldBeFalse();
            result.Message.ShouldNotBeNull();
            var message = result.Message ?? throw new InvalidOperationException("Expected status message.");
            message.ShouldContain("did not exit");
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(); } catch { }
        }
    }

    [Fact]
    public void IsRunning_WhenNoPidFile_ReturnsFalse()
    {
        _manager.IsRunning(_testPidDirectory).ShouldBeFalse();
    }

    [Fact]
    public async Task IsRunning_WhenPidFileAndProcessAlive_ReturnsTrue()
    {
        // Use the current process — always alive
        var currentProcess = Process.GetCurrentProcess();
        await WriteIdentityPidFileAsync(currentProcess);

        _manager.IsRunning(_testPidDirectory).ShouldBeTrue();
    }

    [Fact]
    public async Task IsRunning_WhenStalePid_ReturnsFalse()
    {
        // Write a PID file with a definitely-dead PID
        await WritePidFileAsync(99999);

        _manager.IsRunning(_testPidDirectory).ShouldBeFalse();
    }

    [Fact]
    public async Task GetStatusAsync_ConsecutiveCalls_ConsistentResults()
    {
        var status1 = await _manager.GetStatusAsync(_testPidDirectory);
        var status2 = await _manager.GetStatusAsync(_testPidDirectory);

        status1.State.ShouldBe(status2.State);
        status1.Pid.ShouldBe(status2.Pid);
    }

    [Fact]
    public async Task GatewayStop_WithTarget_UsesCorrectPidFile()
    {
        // Arrange: create a separate target directory to verify target isolation
        var altTarget = Path.Combine(Path.GetTempPath(), $"botnexus-alt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(altTarget);

        try
        {
            // Write PID to alt target
            var altPidPath = Path.Combine(altTarget, "gateway.pid");
            await File.WriteAllTextAsync(altPidPath, "99999");

            // Stop using alt target — should find and clean the stale PID there
            var result = await _manager.StopAsync(altTarget);

            result.Success.ShouldBeTrue();
            result.Message.ShouldNotBeNull();
            var message = result.Message ?? throw new InvalidOperationException("Expected status message.");
            message.ShouldContain("stale PID");
            File.Exists(altPidPath).ShouldBeFalse();

            // Default target should be unaffected
            var defaultPidPath = GetPidFilePath();
            File.Exists(defaultPidPath).ShouldBeFalse();
        }
        finally
        {
            if (Directory.Exists(altTarget))
                Directory.Delete(altTarget, recursive: true);
        }
    }

    [Fact]
    public async Task GatewayStatus_WithTarget_ReadsCorrectPidFile()
    {
        // Arrange: create a separate target directory
        var altTarget = Path.Combine(Path.GetTempPath(), $"botnexus-alt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(altTarget);

        try
        {
            // Write current PID to alt target (process is running)
            var currentProcess = Process.GetCurrentProcess();
            var currentPid = currentProcess.Id;
            var altPidPath = Path.Combine(altTarget, "gateway.pid");
            await File.WriteAllTextAsync(
                altPidPath,
                GatewayPidFile.Serialize(GatewayPidFile.Capture(currentProcess)));

            // Status for alt target should find the process
            var altStatus = await _manager.GetStatusAsync(altTarget);
            altStatus.State.ShouldBe(GatewayState.Running);
            altStatus.Pid.ShouldBe(currentPid);

            // Status for test target (no PID file) should be NotRunning
            var defaultStatus = await _manager.GetStatusAsync(_testPidDirectory);
            defaultStatus.State.ShouldBe(GatewayState.NotRunning);
        }
        finally
        {
            if (Directory.Exists(altTarget))
                Directory.Delete(altTarget, recursive: true);
        }
    }

    private async Task WritePidFileAsync(int pid)
    {
        var pidFilePath = GetPidFilePath();
        var directory = Path.GetDirectoryName(pidFilePath);
        if (directory is not null && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }
        await File.WriteAllTextAsync(pidFilePath, pid.ToString());
    }

    /// <summary>
    /// Writes an identity-bearing PID file (the format produced by StartAsync since issue #2369),
    /// which is what authorises stop/status to act on the PID.
    /// </summary>
    private async Task WriteIdentityPidFileAsync(Process process)
    {
        var pidFilePath = GetPidFilePath();
        var directory = Path.GetDirectoryName(pidFilePath);
        if (directory is not null && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }
        await File.WriteAllTextAsync(
            pidFilePath,
            GatewayPidFile.Serialize(GatewayPidFile.Capture(process)));
    }

    private string GetPidFilePath() => Path.Combine(_testPidDirectory, "gateway.pid");
}
