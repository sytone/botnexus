# Running tests

## Select a scope and environment

Build on the host as needed with `dotnet build`; compilation does not need environment isolation.
Run tests through `Invoke-Tests.ps1` from your task worktree, or pass `-WorktreePath` to select another checkout.

| What you need | Scope | Environment |
| --- | --- | --- |
| Fast feedback while developing a small, isolated unit test | `focused` with the unit-test project and an optional filter | `local` |
| A larger run, or a test that can start gateways or use shared services | The narrowest relevant scope below | `local-container` |
| A provisioned remote browser run | `browser` | `remote-container` |
| An explicitly configured Windows Sandbox run | A scope supported by the launcher | `sandbox` |
| Required GitHub CORE verification | `ci-core` (includes scenario tests and preserves CI exclusions and evidence) | `local` on the dedicated CI runner |

```powershell
pwsh -NoProfile -File scripts/repo/test/Invoke-Tests.ps1 -Scope core -Environment local-container
pwsh -NoProfile -File scripts/repo/test/Invoke-Tests.ps1 -Scope focused -Environment local-container -Project tests/unit/domain/BotNexus.Domain.Tests/BotNexus.Domain.Tests.csproj
pwsh -NoProfile -File scripts/repo/test/Invoke-Tests.ps1 -Scope impacted -Environment local-container -From origin/main
```

| Scope | Selection |
| --- | --- |
| `focused` | A project, a test filter, or both. A filter without a project searches the test traversal. |
| `impacted` | Test projects affected by branch or working-tree changes, plus architecture and scenario safety nets. |
| `unit` | `tests/unit` |
| `integration` | `tests/integration` |
| `architecture` | `tests/architecture` |
| `e2e` | `tests/e2e`, including the live portal and channel suites. |
| `browser` | `tests/browser`, the isolated Playwright suite. |
| `core` | `unit`, `integration`, and `architecture`. Use `focused` to select a scenario project. |
| `ci-core` | Bounded GitHub test execution with the established non-browser filter, completion receipt, and result contract. Not a development scope. |

The shared PowerShell library builds the command and forwards the scope to the MSBuild traversal in `tests/dirs.proj`, which selects projects by folder. `focused` instead uses the requested project and/or test filter.

For `impacted`, the shared library resolves the selection in the chosen worktree before the adapter starts. This requires the .NET SDK on the host, even when execution happens in a container or Sandbox. Selection compares branch changes from the merge-base of `-From` (default `origin/main`) and includes working-tree changes. The adapter receives `projects.txt` in the run directory, with one project path relative to `tests/` per line. If analysis fails, the command reports the error instead of running a different set.

The entry point writes `result.json`, logs, and available TRX files to a new run directory under `artifacts/testing/` (or the empty directory passed to `-OutputPath`). A missing or unsupported runner reports an error instead of switching environments or silently changing the scope.

- `local` runs tests directly on the host. Use it for small, self-contained unit tests; do not use it for development tests that launch gateways or touch live services or data.
- `local-container` is the option for development feedback on a shared machine. It uses Docker when it is on `PATH`, otherwise Podman, and runs test hosts in an ephemeral container. Mount only the checkout and results directory. Do not share the host network or mount live BotNexus configuration or data. Browser and live-channel fixtures still need their own prerequisites; selecting a scope does not provision them.
- `remote-container` maps unfiltered `browser` to the qualified Azure runner. Other facade scopes are not available on that runner.
- `sandbox` requires a Windows Sandbox launcher script configured via `BOTNEXUS_SANDBOX_TEST_COMMAND`. The launcher receives the scope and worktree, runs the selection in the guest, and must return the exit code and write TRX under the supplied output path. For `impacted`, it must map the `-ProjectsFile` path into the guest and run that list, not recompute it.

Docker or Podman runs do not need Azure or the workstation validation script. They provide development feedback, not [required candidate validation](https://github.com/sytone/botnexus/blob/main/AGENTS.md#validation). CI's broader non-browser CORE gate also includes `tests/scenarios` and uses the same result contract as before. The configured workstation gate is separate and defaults to Azure Container Apps.

## Running impacted tests

**Purpose:** How `scripts/repo/test-impacted.ps1` selects and runs tests, and how the
Windows testhost firewall pre-authorization works.

---

## Overview

The facade and `scripts/repo/test-impacted.ps1` share selection through `dotnet-affected`,
including the `*.Architecture.Tests` and `*.Scenarios.Tests` safety-net projects.
The local and Azure validation wrappers still call `test-impacted.ps1` for their
existing execution behavior. Use its selection-only preview on a shared host:

```powershell
scripts/repo/test-impacted.ps1 -DryRun
```

See the script's comment-based help (`Get-Help scripts/repo/test-impacted.ps1 -Detailed`)
for parameters (`-From`, `-Configuration`, `-All`, `-NoBuild`, `-DryRun`).

---

## Freshness guards (#2785)

The gate consumes two **cached** inputs. Both used to be trusted without ever being
checked, so the gate could report a confident verdict about work it had not done.

### Stale test assemblies

`dotnet test --no-build` does **not** fail when the assembly on disk predates the source.
It silently runs whatever `.dll` is already there. Observed on 2026-08-03: a gate run
reported 564 tests / 3 failed from an assembly compiled 15 minutes before the commit under
validation, while a forced-clean run of the same commit reported 591 / 0 - 27 tests did not
exist in the executed assembly. The false-red cost two hours of triage; the same mechanism
produces a **false green** just as easily, which is the severe direction for a pre-push gate.

When `-NoBuild` is passed, `test-impacted.ps1` now compares every selected project's
compiled assembly against the HEAD commit timestamp and **refuses to run** if any is older,
naming the offending project and its timestamp. A project with no assembly at all is
`missing`, never `fresh` - absence fails closed.

### Stale base ref

`-From` defaulted to `origin/main` and nothing fetched it, so the impacted set was derived
from whatever that remote-tracking ref last pointed at in that checkout (observed: 7 commits
stale). `--from <tip>` is also a **two-dot** diff, so every commit that landed on the base
after the branch forked entered the change set - a true 10-file diff was reported as 26
files across projects the branch never touched. The dangerous direction is the opposite one:
a stale base can **omit** projects a change genuinely impacts, and those tests never run.

The base ref is now fetched before use and the impacted set is computed from
`git merge-base <base> HEAD`, which is by construction unaffected by later base commits. A
fetch failure (offline, no auth) is **not** fatal - the gate still runs - but it is reported
rather than silent.

### Configuration unification

`Invoke-LocalValidation.ps1` takes a single `-Configuration` (default `Debug`) and passes it
to the build step *and* every test step. Previously the build passed no `-c` while
`test-impacted.ps1` defaulted independently, so `Debug` and `Release` artifact sets could
diverge with only one of them refreshed.

The guards live in [`ValidationFreshness.psm1`](../../scripts/repo/ValidationFreshness.psm1),
covered by `ValidationFreshness.Tests.ps1` and mutation-checked by
`ValidationFreshness.Mutation.ps1` (each guard must redden its test **by name** when reverted).

---

## Windows testhost firewall pre-authorization

### The problem

The .NET test host (`testhost.exe`) opens a loopback socket to communicate with the
`dotnet test` runner. On Windows, the first time a given `testhost.exe` **path** runs,
Windows Defender Firewall shows an interactive *"Allow app through the firewall"* popup.

Because every git worktree lives at a different absolute path, e.g.

```
Q:\repos\botnexus-wt\<branch>\tests\unit\gateway\BotNexus.Cli.Tests\bin\Debug\net10.0\testhost.exe
```

a **new popup appears for every worktree**. During unattended or agent-driven runs
this blocks the test run entirely. Worse, the popup is not self-limiting: answering it
creates a permanent ungrouped rule, so the rule set grows monotonically with every
worktree ever created. See [Reclaiming orphaned rules](#reclaiming-orphaned-rules-issue-2774).

### The fix

`test-impacted.ps1` calls
[`Ensure-TesthostFirewallRules.ps1`](../../scripts/repo/Ensure-TesthostFirewallRules.ps1)
just before running tests. That helper:

1. Derives the leased program set from each project's **build output** — every
   executable actually present in `<projectDir>/bin/<Configuration>/<tfw>/`, not just
   `testhost.exe`. This matters because fixtures such as `CliTestFixture` and
   `CrossProcessConfigWriteTests` spawn a child process, and the binary they launch
   (`BotNexus.Cli.exe`) sits in that same directory. Leasing only `testhost.exe` left
   the CLI unleased, so it prompted anyway (issue #2774). If the output directory does
   not exist yet — a fresh worktree before any build — the composed `testhost.exe` path
   is used as a floor so a lease still happens.
2. Checks which of those paths do **not** already have a firewall rule.
3. If any are missing, batches them into a **single self-elevated child process** and
   creates inbound + outbound allow-rules (grouped under `BotNexus-Testhost`).

The derivation lives in
[`FirewallLeaseProgram.ps1`](../../scripts/repo/FirewallLeaseProgram.ps1) and is
narrow by construction: only binaries directly inside the project's *own* output
directory are ever leased. Nested `runtimes/` probes, sibling projects, and anything
outside the repository are discarded.

### Behavior notes

- **At most one UAC prompt per run.** All missing rules are created in one elevated
  pass. When rules already exist (the common case after the first run in a worktree),
  there is **no** prompt at all.
- **Best-effort and non-fatal.** The helper is Windows-only and swallows all failures
  with a warning. A declined UAC prompt, group-policy block, or non-Windows host never
  fails the test run — at worst the original testhost popup reappears once.
- **Idempotent.** Re-running is a clean no-op once rules are present.

### Reclaiming orphaned rules (issue #2774)

When someone answers an interactive firewall prompt, Windows creates rules named
`TCP Query User{<GUID>}<program path>` with **no group at all**. A prune that iterates
`Get-NetFirewallRule -Group 'BotNexus-Testhost'` is therefore a structural no-op against
exactly the rule class the prompts generate — which is why 68 such rules accumulated on
one machine, most pointing at long-deleted worktrees, four of them `Block`.

[`Invoke-FirewallRuleReclaim.ps1`](../../scripts/repo/Invoke-FirewallRuleReclaim.ps1)
is the one-shot reclaim. It reports by default and changes nothing without `-Apply`:

```powershell
# Report only — safe to run anywhere, changes nothing.
pwsh -NoProfile -File scripts/repo/Invoke-FirewallRuleReclaim.ps1

# Remove the orphans. Run from an ELEVATED shell.
pwsh -NoProfile -File scripts/repo/Invoke-FirewallRuleReclaim.ps1 -Apply
```

**Narrowness contract.** A rule is removed only when *both* hold: its program path is
under this repository or its worktree container, **and** that program no longer exists
on disk. A `BotNexus-Testhost` lease rule is additionally spared while its owning
process is still alive. Nothing outside those roots is ever touched — an over-broad
firewall prune on a developer machine is worse than the bug it fixes. The guarantee is
pinned by [`FirewallRulePrune.Tests.ps1`](../../scripts/repo/FirewallRulePrune.Tests.ps1),
whose negative assertions fail if the selection ever widens.

### Managing the rules manually

List the rules created by the helper:

```powershell
Get-NetFirewallRule -Group 'BotNexus-Testhost'
```

List the ungrouped rules that interactive prompts created:

```powershell
Get-NetFirewallRule -DisplayName 'testhost' | Where-Object { -not $_.Group }
```

Remove the grouped lease rules (e.g. after deleting old worktrees):

```powershell
Get-NetFirewallRule -Group 'BotNexus-Testhost' | Remove-NetFirewallRule
```

> Prefer `Invoke-FirewallRuleReclaim.ps1` over a hand-rolled `Remove-NetFirewallRule`
> pipeline: it will not remove a rule whose binary still exists or whose lease is held
> by a running test process.

You can also pre-create rules for a specific set of projects without running tests:

```powershell
scripts/repo/Ensure-TesthostFirewallRules.ps1 -ProjectPath (Get-ChildItem -Recurse -Filter *.Tests.csproj).FullName
```

---

## Related Documentation

- **[validation-receipts.md](validation-receipts.md)** - content-addressed receipt reuse in pre-commit
- **[git-worktree-config-hardening.md](git-worktree-config-hardening.md)** - worktree config hygiene
- **[../getting-started-dev.md](../getting-started-dev.md)** — building and debugging BotNexus
