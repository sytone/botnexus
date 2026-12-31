using System.Diagnostics;
using BotNexus.Tools;
using BotNexus.Tools.Utils;

namespace BotNexus.Tools.Integration.Tests;

/// <summary>
/// Drives the real <c>git check-ignore --stdin</c> exchange against a physical repository. These are
/// integration tests because the behaviour under test is the pipe protocol with a real child process:
/// the deadlock in #5276 only appears once git's reply fills the operating system's pipe buffer.
/// </summary>
public sealed class GitCheckIgnoreExchangeTests : IAsyncLifetime
{
    // Comfortably above PathUtils.GitCheckIgnoreTimeout, so a pass is never the internal deadline
    // returning an empty set, and a regression to the write-everything-first exchange fails here
    // instead of hanging the run.
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(90);

    private readonly string _repository =
        Path.Combine(Path.GetTempPath(), $"botnexus-check-ignore-{Guid.NewGuid():N}");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_repository);
        await RunGitAsync("-c", "init.defaultBranch=main", "init", "--quiet");
        await File.WriteAllTextAsync(Path.Combine(_repository, ".gitignore"), "ignored/\n");
    }

    [Fact]
    public async Task GetGitIgnoredPathsAsync_WhenTheReplyExceedsThePipeBuffer_ReturnsEveryIgnoredPath()
    {
        // 5,000 ignored paths echo back far more than a 4 KB (Windows) or 64 KB (Linux) pipe buffer.
        var paths = Enumerable.Range(0, 5000)
            .Select(index => Path.Combine(_repository, "ignored", $"generated-artifact-with-a-long-name-{index:D5}.txt"))
            .ToList();

        var ignored = await Task.Run(() => PathUtils.GetGitIgnoredPathsAsync(paths, _repository)).WaitAsync(HangGuard);

        ignored.Count.ShouldBe(paths.Count);
        ignored.ShouldContain(paths[^1]);
    }

    [Fact]
    public async Task GetGitIgnoredPathsAsync_WithNonAsciiNames_MatchesGitsUnquotedReply()
    {
        // Without -z git quotes such names ("ignored/caf\303\251.txt"), which never matches the path sent.
        var path = Path.Combine(_repository, "ignored", "café-ünïcode.txt");

        var ignored = await Task.Run(() => PathUtils.GetGitIgnoredPathsAsync([path], _repository)).WaitAsync(HangGuard);

        ignored.ShouldBe([path]);
    }
    [Fact]
    public async Task FilterGitIgnoredAsync_AcrossBatchBoundaries_KeepsInputOrderAndDropsOnlyIgnoredPaths()
    {
        var candidates = Enumerable.Range(0, 300)
            .Select(index => Path.Combine(_repository, index % 2 == 0 ? "ignored" : "kept", $"{index:D3}.txt"))
            .ToList();

        var kept = await Task.Run(async () =>
        {
            var results = new List<string>();
            await foreach (var path in PathUtils.FilterGitIgnoredAsync(candidates, _repository))
            {
                results.Add(path);
            }

            return results;
        }).WaitAsync(HangGuard);

        kept.ShouldBe(candidates.Where((_, index) => index % 2 == 1).ToList());
    }

    [Fact]
    public async Task FilterGitIgnoredAsync_WithAResultBudget_PullsOnlyOneSmallBatchPastIt()
    {
        const int budget = 200;
        var pulled = 0;
        IEnumerable<string> Candidates()
        {
            for (var index = 0; index < 2000; index++)
            {
                pulled++;
                yield return Path.Combine(_repository, "kept", $"{index:D4}.txt");
            }
        }

        var kept = await Task.Run(async () =>
        {
            var results = new List<string>();
            await foreach (var path in PathUtils.FilterGitIgnoredAsync(
                               Candidates(), _repository, remainingResults: () => budget - results.Count))
            {
                results.Add(path);
                if (results.Count == budget)
                {
                    break;
                }
            }

            return results;
        }).WaitAsync(HangGuard);

        kept.Count.ShouldBe(budget);
        // Batches never exceed the remaining budget except up to the 128-path minimum batch, which
        // keeps a run of ignored paths from costing one git process per path.
        pulled.ShouldBeLessThanOrEqualTo(budget + 128);
    }

    [SkippableFact]
    public async Task FilterGitIgnoredAsync_NameContainingABackslash_IsComparedVerbatim()
    {
        // A backslash is an ordinary file-name character only off Windows; there it is the separator.
        Skip.If(OperatingSystem.IsWindows(), "Windows file names cannot contain a backslash.");
        await File.WriteAllTextAsync(Path.Combine(_repository, ".gitignore"), "ignored/\n*.secret\n");
        var backslashed = Path.Combine(_repository, "dir\\name.secret");
        var traversalShaped = Path.Combine(_repository, "..\\escape.secret");
        var kept = Path.Combine(_repository, "dir\\name.txt");

        var results = await Task.Run(async () =>
        {
            var collected = new List<string>();
            await foreach (var path in PathUtils.FilterGitIgnoredAsync([backslashed, traversalShaped, kept], _repository))
            {
                collected.Add(path);
            }

            return collected;
        }).WaitAsync(HangGuard);

        results.ShouldBe([kept]);
    }
    [Fact]
    public async Task GetGitIgnoredPathsAsync_WhenCallerHasCancelled_Throws()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => PathUtils.GetGitIgnoredPathsAsync(
            [Path.Combine(_repository, "ignored", "a.txt")], _repository, cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task GlobTool_InARepository_OmitsGitIgnoredFiles()
    {
        Directory.CreateDirectory(Path.Combine(_repository, "ignored"));
        Directory.CreateDirectory(Path.Combine(_repository, "src"));
        await File.WriteAllTextAsync(Path.Combine(_repository, "ignored", "build.txt"), "x");
        await File.WriteAllTextAsync(Path.Combine(_repository, "src", "kept.txt"), "x");

        var result = await new GlobTool(_repository).ExecuteAsync(
            "call", new Dictionary<string, object?> { ["pattern"] = "**/*.txt" });

        result.Content.ShouldHaveSingleItem().Value.ShouldBe(Path.Combine("src", "kept.txt"));
    }

    public Task DisposeAsync()
    {
        if (!Directory.Exists(_repository))
        {
            return Task.CompletedTask;
        }

        // git marks object files read-only, which Directory.Delete refuses on Windows.
        foreach (var file in Directory.EnumerateFiles(_repository, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_repository, recursive: true);
        return Task.CompletedTask;
    }

    private async Task RunGitAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repository,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("git did not start.");
        using var deadline = new CancellationTokenSource(HangGuard);
        try
        {
            var standardOutput = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var standardError = await process.StandardError.ReadToEndAsync(deadline.Token);
            await standardOutput;
            await process.WaitForExitAsync(deadline.Token);
            process.ExitCode.ShouldBe(0, standardError);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }
}
