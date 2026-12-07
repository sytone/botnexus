# Running tests

For contributors and coding agents. This is the canonical repository owner of
testing policy and workflows. Other instructions and operator references link here.
Implementation details below remain useful; they do not authorize host test execution.

## Choose scope and target

Build-only checks may run locally, in a local container, in Windows Sandbox or
remotely. Prefer local builds to catch compiler errors efficiently.

Focused execution of tests just added or changed may run locally **only when their
actual source and dependency closure are reviewed as host-safe**. A test name,
project, category, selected filter, custom port or changed environment variable
does not establish safety. Unknown or unsupported selections fail closed.

Full/CORE suites and **every browser or gateway-interacting test**, including a
single selected case, require isolation. Never mount or use the live host's
BotNexus configuration, cron/session stores, home-rooted runtime state or gateway.
Tests must use candidate-owned runtime state and gateways. No adapter may silently
fall back to host execution.

The public entry point is [`test.ps1`](../../scripts/repo/test.ps1):

```powershell
# Cheapest compiler feedback; no test host.
pwsh -File scripts/repo/test.ps1 -Scope core -Target local -BuildOnly

# Complete non-browser suite on a dedicated engine connection/context.
pwsh -File scripts/repo/test.ps1 -Scope core -Target local-container `
  -ContainerEngine podman -ContainerConnection '<dedicated-connection>' `
  -ContainerImage '<toolchain-image>'

# Changed cases; isolation is required even if only one case matches.
pwsh -File scripts/repo/test.ps1 -Scope focused -Target local-container `
  -Project 'tests/domain/BotNexus.Domain.Tests/BotNexus.Domain.Tests.csproj' `
  -Filter 'FullyQualifiedName~ChangedTests' `
  -ContainerConnection '<dedicated-connection>' -ContainerImage '<toolchain-image>'

# Existing Azure adapter; ordinary operator qualification remains required.
pwsh -File scripts/repo/test.ps1 -Scope core -Target remote-container
```

| Scope | Meaning |
| --- | --- |
| `focused` | Explicit project and optional filter; does not replace CORE |
| `core` | Complete non-browser traversal and existing 12,000-test minimum |
| `full` | Explicit diagnostics including quarantined browser projects; not ordinary validation |

| Target | Adapter and current support |
| --- | --- |
| `local` | Build-only or the hash-qualified synthetic `UnifiedTesting.Tests.ps1` fixture; arbitrary .NET tests are not yet qualified |
| `local-container` | Docker/Podman, explicit dedicated context/connection and toolchain image; source is copied, never mounted |
| `sandbox` | Windows Sandbox on Windows with an explicit offline toolchain; only run-owned input/evidence mappings, networking and clipboard disabled; missing qualification/dependencies block execution |
| `remote-container` | Existing Azure CORE/full protocol; focused filters and build-only contracts are unsupported and blocked |

The local-container adapter builds in a mount-free container with package-network
access, then runs tests in a second container with **network disabled** and zero
mounts. It uses a standalone clone with a real `.git` directory, restores the exact
source snapshot, and retains partial evidence before removing only its own
containers/image. Missing toolchain dependencies or test-required external network
access are failures, not permission to connect a test container to the host.
It never selects an implicit engine connection or provisions infrastructure.

Windows Sandbox is separate from Docker/Podman. Its only mappings are read-only
run-owned inputs and a separate writable evidence directory under the worktree's
`artifacts/testing/`. Reparse points and existing Sandbox clients block a launch.
The guest verifies exact restored source and no active non-loopback network before
building or testing; it uses fresh guest runtime state and shuts down afterward.
No host configuration, home directory or live stores are mapped.

Supply `-SandboxToolchainPath` pointing to a prepared directory under this worktree's
`artifacts/test-toolchains/`. It must contain portable `pwsh/`, `dotnet/`, `git/`
(including `cmd/git.exe`), `node/`, and a `feed/` of all required `.nupkg` archives.
An optional `browsers/` supplies offline Playwright browsers for explicit diagnostics.
Copy only installed tools and package archives into that task-owned directory, never
configuration, credentials or runtime stores. The adapter copies it into the
read-only payload; it never maps installed tool directories directly. NuGet restore
uses an explicit guest-only offline feed. Missing packages/browsers fail, not fall
back to host networking or host tests. A custom Sandbox `OutputPath` must also be
under `artifacts/testing/`.

`LocalTestSafety.psd1` records the reviewed synthetic fixture closure hashes. Changed
bytes invalidate local eligibility. Renew that review only after inspecting the
entire execution closure, not merely updating hashes to make a failing run pass.

## Result and acceptance contract

Every adapter uses version 1 `result.json`: exact candidate HEAD, base, tree,
fingerprint and raw source digest; facade run ID and provider/container identity;
requested scope/project/filter/target; build status; numeric total/executed/passed/
failed/skipped/fixture-failure counts plus independent raw terminal-row counts;
completion, failure, timeout or cancellation;
expected/completed/unfinished projects; expected and completed case counts; skip-policy
judgment; and evidence locations. Unsupported targets return `blocked`, not success.

Focused .NET execution discovers the filtered case count before execution. CORE/full
retain the independently required traversal and minimum: their `expectedCases` is
explicitly `null` (no exact-case charter), not fabricated from completed results.
Exact browser case/screenshot charters remain separate open work in #5111.
Keep TRX raw rows as evidence; aggregate counters alone cannot prove execution.

Reuse [`SourceSnapshot.psm1`](../../scripts/repo/SourceSnapshot.psm1),
[`RunnerResult.ps1`](https://github.com/sytone/botnexus/blob/main/infra/buildtest/runner/RunnerResult.ps1),
[`Invoke-BoundedCoreTests.ps1`](../../scripts/repo/Invoke-BoundedCoreTests.ps1) and
[`Assert-TestResultContract.ps1`](../../scripts/repo/Assert-TestResultContract.ps1).
Each CORE lane still requires terminal results from every expected project, valid
raw-row evidence and at least 12,000 tests. The existing CI/Azure helper recognizes
declared credential/platform skips: its `RequireZeroSkipped` parameter is unused,
and its fixtures explicitly preserve that behavior. Do not infer zero skips from
that parameter or `isComplete=true`. The common facade additionally corroborates
aggregate counts against raw rows.

Standalone focused/full diagnostics require zero skips. Standalone CORE does not
certify capability-matrix readiness. Explicit CORE lanes retain approved deliberate
skips with `validationComplete=false`; missing/malformed results, failed tests,
fixture failures, unknown skips, timeouts and unfinished projects still fail.

### Platform and external-provider prerequisites

CORE currently excludes only the quarantined E2E namespace families. It still
selects Windows-only cases and credential-dependent real-provider cases. A Linux
run cannot execute `ExecToolTests.WindowsCmdResolution`; an uncredentialed run
cannot execute the six `GitHubModelsIntegrationTests` and two
`AutoTitleRealLlmIntegrationTests`. The offline Sandbox and network-disabled
local-container targets cannot complete the real-provider calls even if a token
were present. Report their actual raw `NotExecuted` rows and the rejected verdict;
completed projects and zero failures alone do not qualify CORE.

These are capability prerequisites, not permission to remove cases, add exclusions,
copy host credentials, enable host access or claim a reduced lane is complete CORE.

### Required capability matrix

The required matrix has three independently identified, **unchanged full CORE**
executions on the same HEAD, base, tree, fingerprint and source digest:

| `-CoreLane` | Qualified execution | Required evidence |
| --- | --- | --- |
| `windows` | Offline Windows Sandbox | Guest/source/network proof and passing Windows-specific cases |
| `linux` | Mount-free, network-disabled local container, or existing qualified Azure adapter | Linux/source/isolation proof |
| `provider` | Existing independently qualified Azure adapter | Real provider/auto-title cases must pass in this lane |

No cases are filtered out for a lane. The provider lane uses only already
operator-configured remote capabilities; the facade neither supplies credentials,
provisions infrastructure nor changes egress or approval. Missing prerequisites
leave required coverage unresolved. A degraded API skip is not passing provider
coverage. Current Azure qualification must still be valid during matrix assembly.

```powershell
# Each command creates a noncertifying lane result; capture its reported evidence path.
pwsh -File scripts/repo/test.ps1 -Scope core -Target sandbox -CoreLane windows `
  -SandboxToolchainPath '<worktree>/artifacts/test-toolchains/<prepared-toolchain>'
pwsh -File scripts/repo/test.ps1 -Scope core -Target local-container -CoreLane linux `
  -ContainerConnection '<dedicated-connection>' -ContainerImage '<toolchain-image>'
pwsh -File scripts/repo/test.ps1 -Scope core -Target remote-container -CoreLane provider

# PowerShell array invocation; assembly launches no tests and writes a new result.
& ./scripts/repo/test.ps1 -CoreLaneResultPath @(
  '<windows-evidence>/result.json', '<linux-evidence>/result.json', '<provider-evidence>/result.json'
)
```

Assembly rechecks artifact hashes, exact-candidate identity, actual raw case
definitions/outcomes, independent project completion and target proofs. Every case
observed by any lane must pass in a capable lane; the Windows-specific case must
pass in `windows`, and both real-provider classes must pass in `provider`. An actual
failure cannot be excused by another run's pass. Duplicate runs/case identities,
missing lanes, stale evidence and uncovered skips fail closed.

The combined numeric counts retain **all execution rows**, including skipped rows
and repeated passes across lanes. `case-coverage.json` separately records unique
case obligations and the lanes that passed each one. Only successful matrix assembly
sets `validationComplete=true`; a successful lane, ordinary CORE run or legacy
receipt alone does not. This does not invent an independent exact-case discovery
charter: each unchanged CORE traversal retains its existing project/floor contract.
Browser exact-case/evidence work and quarantine remain separate.

A unified result is **not** a validation receipt. The Azure adapter alone retains
the existing independently qualified receipt/recovery mechanism; other adapters do
not fabricate receipts or upgrade old evidence.

## Final candidate and publishing

Write focused failing tests before implementation. Work in a dedicated development
branch/worktree, make small logical commits, and **push each commit promptly** so the
work can be recovered or picked up from the remote. Development commits and pushes
are allowed before validation, with failing tests, and while checks are pending.
Testing gates must not block committing or pushing a development branch.

Open or update a draft PR for unfinished work. Record exact candidate IDs, numeric
results and missing/failed checks honestly; a remote branch or draft PR is not
readiness evidence. The development loop is **stage -> commit -> push -> validate**,
then fix in another small commit and push again. Keep the existing safety hooks;
do not use `--no-verify`, publish secrets, force-push or merge without authorization.

Required checks still gate marking a PR ready, declaring the task complete, and
merging. Confirm source is clean before authoritative validation. Any later source
commit requires validation of the resulting candidate before readiness; retain
earlier evidence with its original candidate identity rather than relabelling it.

### Cloud-session validation

Cloud/remote coding-agent sessions require the current candidate's PR GitHub Actions
and complete required capability-matrix evidence before readiness. Development
pushes may start/retry CI without waiting for local or remote validation;
it is not readiness evidence. Require `CI: Build & Test` CORE and every applicable
required check, with numeric results and run links. Missing Azure tooling is not a
blocker for this route. Do not substitute a local build or host suite.

### Configured developer workstations

The compatibility gate remains `scripts/repo/Invoke-PreCommitValidation.ps1`.
Use `-CoreLaneResultPath @(<windows-result>, <linux-result>, <provider-result>)`
for final matrix assembly, or `-CoreLane windows|linux|provider` to execute one
noncertifying lane. These routes bypass the legacy single-run receipt fast path.
Legacy mode remains remote by default and preserves its old receipt workflow for
compatibility, not proof of the new matrix. Legacy local selection must not
authorize host suites. Push development commits promptly; do not wait for this gate.
The applicable gate must pass before readiness or merge, not before development
publication. Running tests does not authorize merge, deployment or qualification.

For an explicitly selected local workstation route, the gate accepts
`-ValidationMode local -Target sandbox -CoreLane windows -SandboxToolchainPath <prepared-directory>`.
Its default local target remains `local-container`, with an explicit dedicated
engine connection and image supplied through the existing environment settings.
Neither route reuses historical host-suite receipts.

Browser-emulated E2E remains quarantined under #3601/#4178. CORE exclusions are
not passing browser evidence. Preserve all required CI checks and coverage/result
thresholds. Documentation-only changes require `npm run docs:build`, not CORE;
mixed documentation/code changes require CORE. Install dependencies only if missing.

## Existing work and ownership

Shipped: #5157 candidate ordering, #5110 interrupted receipt recovery, #4178 browser
quarantine. #5151 was closed as a duplicate of open #5150, not delivered orchestration.
#1958 owns test taxonomy; #5159 owns the unverified registered-agent pilot; #5111
owns independent exact-browser evidence. #5207 owns this facade/consolidation.
Provider provisioning remains adapter-owned; standalone infrastructure extraction
is separate #5162. Qualification/approval and operator maintenance controls are
unchanged. See [Azure operator reference](azure-build-test-runner.md),
[release qualification](runner-release-contract.md) and
[receipt/recovery implementation](validation-receipts.md).

## Impacted-selection implementation reference

`test-impacted.ps1` selects projects through `dotnet-affected`, plus architecture and
scenario safety nets. It is diagnostic implementation material, **not** an additional
before-every-push requirement. `-DryRun` previews selection without execution.
Any execution must follow the isolation policy above. Its comment-based help lists
`-From`, `-Configuration`, `-All`, `-NoBuild` and `-DryRun`.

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
Q:\repos\botnexus-wt\<branch>\tests\gateway\BotNexus.Cli.Tests\bin\Debug\net10.0\testhost.exe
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
