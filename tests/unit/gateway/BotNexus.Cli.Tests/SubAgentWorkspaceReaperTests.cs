using System.IO.Abstractions.TestingHelpers;
using BotNexus.Cli.Commands;

namespace BotNexus.Cli.Tests;

/// <summary>
/// Tests for the on-demand sub-agent workspace reaper (#1942). Covers the happy path (a terminal
/// sub-agent workspace is listed and pruned), and the safety-critical sad paths (a running
/// sub-agent workspace is NEVER pruned, a non-existent root is handled gracefully, and a dry run
/// lists but deletes nothing).
/// </summary>
public sealed class SubAgentWorkspaceReaperTests
{
    private const string Root = @"C:\temp\botnexus-subagent-workspaces";

    private static MockFileSystem NewFsWithDirs(params string[] agentDirs)
    {
        var fs = new MockFileSystem();
        fs.Directory.CreateDirectory(Root);
        foreach (var dir in agentDirs)
        {
            var workspace = fs.Path.Combine(Root, dir, "workspace");
            fs.Directory.CreateDirectory(workspace);
            // Drop a bulky file inside so a real recursive delete has something to reclaim.
            fs.File.WriteAllText(fs.Path.Combine(workspace, "scratch.txt"), "data");
        }

        return fs;
    }

    [Fact]
    public void BuildPlan_TerminalRecord_IsMarkedPrunable()
    {
        var fs = NewFsWithDirs("agent--subagent--coder--abc");
        var reaper = new SubAgentWorkspaceReaper(fs);

        var plan = reaper.BuildPlan(Root, new Dictionary<string, string>
        {
            ["agent--subagent--coder--abc"] = "Completed"
        });

        var entry = plan.ShouldHaveSingleItem();
        entry.Disposition.ShouldBe(SubAgentWorkspaceDisposition.Terminal);
        entry.IsPrunable.ShouldBeTrue();
    }

    [Theory]
    [InlineData("Completed")]
    [InlineData("Failed")]
    [InlineData("Killed")]
    [InlineData("TimedOut")]
    public void Prune_TerminalWorkspace_IsDeleted(string status)
    {
        var fs = NewFsWithDirs("agent--subagent--coder--abc");
        var reaper = new SubAgentWorkspaceReaper(fs);

        var plan = reaper.BuildPlan(Root, new Dictionary<string, string>
        {
            ["agent--subagent--coder--abc"] = status
        });

        var deleted = reaper.Prune(plan, dryRun: false);

        deleted.ShouldBe(1);
        fs.Directory.Exists(fs.Path.Combine(Root, "agent--subagent--coder--abc")).ShouldBeFalse();
    }

    [Fact]
    public void BuildPlan_RunningRecord_IsNotPrunable()
    {
        var fs = NewFsWithDirs("agent--subagent--coder--live");
        var reaper = new SubAgentWorkspaceReaper(fs);

        var plan = reaper.BuildPlan(Root, new Dictionary<string, string>
        {
            ["agent--subagent--coder--live"] = "Active"
        });

        var entry = plan.ShouldHaveSingleItem();
        entry.Disposition.ShouldBe(SubAgentWorkspaceDisposition.Running);
        entry.IsPrunable.ShouldBeFalse();
    }

    [Fact]
    public void Prune_RunningWorkspace_IsNeverDeleted()
    {
        var fs = NewFsWithDirs("agent--subagent--coder--live", "agent--subagent--coder--done");
        var reaper = new SubAgentWorkspaceReaper(fs);

        var plan = reaper.BuildPlan(Root, new Dictionary<string, string>
        {
            ["agent--subagent--coder--live"] = "Active",
            ["agent--subagent--coder--done"] = "Completed"
        });

        var deleted = reaper.Prune(plan, dryRun: false);

        deleted.ShouldBe(1);
        // The running workspace survives; the terminal one is reclaimed.
        fs.Directory.Exists(fs.Path.Combine(Root, "agent--subagent--coder--live")).ShouldBeTrue();
        fs.Directory.Exists(fs.Path.Combine(Root, "agent--subagent--coder--done")).ShouldBeFalse();
    }

    [Fact]
    public void BuildPlan_NoMatchingRecord_IsOrphanAndPrunable()
    {
        var fs = NewFsWithDirs("agent--subagent--coder--ghost");
        var reaper = new SubAgentWorkspaceReaper(fs);

        var plan = reaper.BuildPlan(Root, new Dictionary<string, string>());

        var entry = plan.ShouldHaveSingleItem();
        entry.Disposition.ShouldBe(SubAgentWorkspaceDisposition.Orphan);
        entry.IsPrunable.ShouldBeTrue();
        entry.Status.ShouldBeNull();
    }

    [Fact]
    public void BuildPlan_NonExistentRoot_ReturnsEmptyPlan()
    {
        var fs = new MockFileSystem();
        var reaper = new SubAgentWorkspaceReaper(fs);

        var plan = reaper.BuildPlan(@"C:\temp\does-not-exist", new Dictionary<string, string>());

        plan.ShouldBeEmpty();
    }

    [Fact]
    public void Prune_DryRun_DeletesNothingButCountsPrunable()
    {
        var fs = NewFsWithDirs("agent--subagent--coder--done");
        var reaper = new SubAgentWorkspaceReaper(fs);

        var plan = reaper.BuildPlan(Root, new Dictionary<string, string>
        {
            ["agent--subagent--coder--done"] = "Completed"
        });

        var wouldDelete = reaper.Prune(plan, dryRun: true);

        wouldDelete.ShouldBe(1);
        // Dry run must not touch the filesystem.
        fs.Directory.Exists(fs.Path.Combine(Root, "agent--subagent--coder--done")).ShouldBeTrue();
    }

    [Fact]
    public void SanitizeAgentDirectoryName_MatchesGatewayScheme()
    {
        // Child agent ids never contain invalid file name chars in practice, so sanitization is a
        // pass-through of the trimmed id. This guards the CLI reaper stays aligned with the gateway.
        SubAgentWorkspaceReaper.SanitizeAgentDirectoryName(" agent--subagent--coder--abc ")
            .ShouldBe("agent--subagent--coder--abc");
    }

    /// <summary>
    /// #2677 AC3. A sub-agent that ended by exhausting its turn budget (#2656) is dead: its
    /// workspace must be Terminal and prunable exactly like Completed/Failed/Killed/TimedOut.
    /// Before the shared predicate existed, the reaper's own four-element string set omitted
    /// BudgetExhausted, so these workspaces were reported Running and accumulated forever.
    /// </summary>
    [Fact]
    public void BuildPlan_BudgetExhaustedRecord_IsTerminalAndPrunable()
    {
        var fs = NewFsWithDirs("agent--subagent--coder--budget");
        var reaper = new SubAgentWorkspaceReaper(fs);

        var plan = reaper.BuildPlan(Root, new Dictionary<string, string>
        {
            ["agent--subagent--coder--budget"] = "BudgetExhausted"
        });

        var entry = plan.ShouldHaveSingleItem();
        entry.Disposition.ShouldBe(
            SubAgentWorkspaceDisposition.Terminal,
            "A budget-exhausted sub-agent has ended; classifying it Running leaks its workspace "
            + "forever (#2677).");
        entry.IsPrunable.ShouldBeTrue();
    }

    /// <summary>
    /// #2677 AC3, the end-to-end half: the directory is actually reclaimed by a real prune.
    /// </summary>
    [Fact]
    public void Prune_BudgetExhaustedWorkspace_IsDeleted()
    {
        var fs = NewFsWithDirs("agent--subagent--coder--budget");
        var reaper = new SubAgentWorkspaceReaper(fs);

        var plan = reaper.BuildPlan(Root, new Dictionary<string, string>
        {
            ["agent--subagent--coder--budget"] = "BudgetExhausted"
        });

        reaper.Prune(plan, dryRun: false).ShouldBe(1);
        fs.Directory.Exists(fs.Path.Combine(Root, "agent--subagent--coder--budget")).ShouldBeFalse();
    }

    /// <summary>
    /// The persisted status is matched case-insensitively, as the previous string set was, so a
    /// differently-cased writer does not silently become unprunable.
    /// </summary>
    [Theory]
    [InlineData("budgetexhausted")]
    [InlineData("BUDGETEXHAUSTED")]
    [InlineData("completed")]
    public void BuildPlan_TerminalStatus_IsMatchedCaseInsensitively(string status)
    {
        var fs = NewFsWithDirs("agent--subagent--coder--abc");
        var reaper = new SubAgentWorkspaceReaper(fs);

        var plan = reaper.BuildPlan(Root, new Dictionary<string, string>
        {
            ["agent--subagent--coder--abc"] = status
        });

        plan.ShouldHaveSingleItem().Disposition.ShouldBe(SubAgentWorkspaceDisposition.Terminal);
    }

    /// <summary>
    /// #2677 AC4 - fail-safe. A persisted status this binary cannot parse (a future writer, a
    /// corrupted row, an empty string) must stay non-terminal. Deleting a workspace whose state
    /// cannot be established is the one unrecoverable mistake the reaper can make.
    /// </summary>
    [Theory]
    [InlineData("Active")]
    [InlineData("SomeFutureStatus")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("9")]
    [InlineData("Completed,Failed")]
    public void BuildPlan_UnparseableStatus_IsNotTerminalAndNotPruned(string status)
    {
        var fs = NewFsWithDirs("agent--subagent--coder--weird");
        var reaper = new SubAgentWorkspaceReaper(fs);

        var plan = reaper.BuildPlan(Root, new Dictionary<string, string>
        {
            ["agent--subagent--coder--weird"] = status
        });

        var entry = plan.ShouldHaveSingleItem();
        entry.Disposition.ShouldBe(
            SubAgentWorkspaceDisposition.Running,
            $"'{status}' cannot be resolved to a terminal SubAgentStatus, so the workspace must "
            + "be left alone (#2677 AC4).");
        entry.IsPrunable.ShouldBeFalse();

        reaper.Prune(plan, dryRun: false).ShouldBe(0);
        fs.Directory.Exists(fs.Path.Combine(Root, "agent--subagent--coder--weird")).ShouldBeTrue();
    }

}
