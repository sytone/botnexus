using System.IO.Abstractions;

namespace BotNexus.Gateway.Configuration;

public sealed class ExtensionProjectBuildService(
    IExtensionProjectBuildRunner runner,
    Func<string> userProfileProvider,
    Action<string> report,
    IFileSystem? fileSystem = null)
{
    private readonly IFileSystem _fileSystem = fileSystem ?? new FileSystem();

    public async Task<ExtensionProjectBuildResult> BuildAfterMainAsync(
        Func<CancellationToken, Task<int>> buildMainAsync,
        string projectPath,
        string stagingDirectory,
        string? botNexusRepoRoot,
        CancellationToken cancellationToken)
    {
        var mainExitCode = await buildMainAsync(cancellationToken);
        if (mainExitCode != 0)
            return new ExtensionProjectBuildResult(mainExitCode, string.Empty, string.Empty);

        return await BuildAsync(projectPath, stagingDirectory, botNexusRepoRoot, cancellationToken);
    }

    public async Task<ExtensionProjectBuildResult> BuildAsync(
        string projectPath,
        string stagingDirectory,
        string? botNexusRepoRoot,
        CancellationToken cancellationToken)
    {
        var resolvedRoot = ResolveBotNexusRepoRoot(botNexusRepoRoot, userProfileProvider());
        var resolvedProject = _fileSystem.Path.GetFullPath(projectPath);
        var resolvedStaging = _fileSystem.Path.GetFullPath(stagingDirectory);

        if (!_fileSystem.Directory.Exists(resolvedRoot))
            throw new DirectoryNotFoundException($"BotNexus repository root does not exist: {resolvedRoot}");
        if (!_fileSystem.File.Exists(resolvedProject))
            throw new FileNotFoundException($"Extension project does not exist: {resolvedProject}", resolvedProject);

        report($"BotNexusRepoRoot: {resolvedRoot}");
        var invocation = new ExtensionProjectBuildInvocation(resolvedProject, resolvedRoot, resolvedStaging);
        var exitCode = await runner.RunAsync(invocation, cancellationToken);
        return new ExtensionProjectBuildResult(exitCode, resolvedRoot, resolvedStaging);
    }

    public static string ResolveBotNexusRepoRoot(string? explicitRoot, string userProfile)
        => Path.GetFullPath(explicitRoot ?? Path.Combine(userProfile, "botnexus"));
}

public sealed record ExtensionProjectBuildInvocation(
    string ProjectPath,
    string BotNexusRepoRoot,
    string StagingDirectory);

public sealed record ExtensionProjectBuildResult(
    int ExitCode,
    string BotNexusRepoRoot,
    string StagingDirectory);

public interface IExtensionProjectBuildRunner
{
    Task<int> RunAsync(ExtensionProjectBuildInvocation invocation, CancellationToken cancellationToken);
}

/// <summary>
/// Builds an out-of-tree extension project with the real <c>dotnet build</c>. Build servers are
/// disabled and the whole run, including draining the inherited output pipes, is bounded by
/// <paramref name="timeout"/> so a lingering MSBuild node or compiler server cannot hold the
/// reconciler (or a test host) open indefinitely.
/// </summary>
public sealed class DotNetExtensionProjectBuildRunner(bool verbose, TimeSpan? timeout = null) : IExtensionProjectBuildRunner
{
    /// <summary>
    /// Deadline for one extension build. Generous enough for a cold restore and compile on a
    /// contended host; it exists to turn a wedged build into a failure rather than a hang.
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Runs the build and returns its exit code. Throws <see cref="TimeoutException"/> after the
    /// process tree is killed when the deadline elapses before the build exits and closes its output.
    /// </summary>
    public async Task<int> RunAsync(ExtensionProjectBuildInvocation invocation, CancellationToken cancellationToken)
    {
        var deadline = timeout ?? DefaultTimeout;
        var startInfo = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            WorkingDirectory = invocation.BotNexusRepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in new[]
        {
            "build", invocation.ProjectPath, "-c", "Release", "--nologo", "--tl:off", "--disable-build-servers",
            $"/p:BotNexusRepoRoot={invocation.BotNexusRepoRoot}",
            $"/p:OutputPath={invocation.StagingDirectory}{Path.DirectorySeparatorChar}",
            "/p:AppendTargetFrameworkToOutputPath=false",
            "/p:AppendRuntimeIdentifierToOutputPath=false"
        }) startInfo.ArgumentList.Add(argument);

        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start extension build process.");
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(deadline);
        var output = process.StandardOutput.ReadToEndAsync(bounded.Token);
        var error = process.StandardError.ReadToEndAsync(bounded.Token);
        try
        {
            // Root exit alone is not completion: a descendant can still hold the inherited pipes.
            await Task.WhenAll(process.WaitForExitAsync(bounded.Token), output, error)
                .WaitAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested)
        {
            // Once the root has exited, Kill(entireProcessTree) can no longer reach a reparented
            // descendant that still holds the pipes, so do not claim cleanup in that case.
            var rootExited = process.HasExited;
            if (!rootExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { rootExited = true; } // Exited after the check.
            }
            if (cancellationToken.IsCancellationRequested)
                throw;
            throw new TimeoutException(rootExited
                ? $"Extension build of '{invocation.ProjectPath}' exited but its output did not close within {deadline}; a descendant process may still be running."
                : $"Extension build of '{invocation.ProjectPath}' did not complete within {deadline}; its process tree was killed.");
        }
        var text = (await output.ConfigureAwait(false)) + (await error.ConfigureAwait(false));
        if (verbose || process.ExitCode != 0) Console.Write(text);
        return process.ExitCode;
    }
}
