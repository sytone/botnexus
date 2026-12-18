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

# Intended isolated CORE invocation; currently blocked pending mount proof.
pwsh -File scripts/repo/test.ps1 -Scope core -Target local-container `
  -ContainerEngine podman -ContainerConnection '<dedicated-connection>' `
  -ContainerImage '<toolchain-image>'

# Intended isolated focused invocation; currently blocked pending mount proof.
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
| `unit` | All test projects except those under `tests/integration`, `tests/e2e`, and the browser quarantine |
| `core` | Existing complete non-browser traversal, including unit, integration, architecture, persistence, and scenario projects, with the existing 12,000-test minimum |
| `e2e` | CORE plus non-browser projects under `tests/e2e` |
| `browser` | The three quarantined SignalR and Portal browser projects, independently of other scopes |
| `full` | Explicit diagnostics including quarantined browser projects; not ordinary validation |

These selections are based on project location, not proof that every case is a
unit test or is safe to run on the host. Project-local suites can contain real
I/O and gateway tests. The scope does not relax the target isolation requirements.
Focused worker builds restore and build the selected project and its dependencies;
they do not restore unrelated repository tools or prebuild all production projects.
Tests that need additional builds remain responsible for their own fixtures.
CORE still runs the existing namespace-filtered traversal. Its expected-project
attribution uses the shared selector; an E2E project whose name does not match the
existing CORE filter convention is rejected rather than silently omitted.

| Target | Adapter and current support |
| --- | --- |
| `local` | Build-only or the hash-qualified `UnifiedTesting.Tests.ps1` and `RunnerTimeout.Tests.ps1` script fixtures; arbitrary .NET tests are not yet qualified |
| `local-container` | Blocked: Docker/Podman inspection alone does not prove actual mount provenance |
| `sandbox` | Windows Sandbox on Windows with an explicit offline toolchain; only run-owned input/evidence mappings, networking and clipboard disabled; missing qualification/dependencies block execution |
| `remote-container` | Azure runner modes require a separately qualified deployed runner image; focused filters and build-only contracts are unsupported and blocked |

### SDK selection for diagnostic builds

A newer SDK can build an older target framework: SDK 11 can build `net10.0`
projects. SDK selection is separate, however. If `global.json` uses
`latestMinor` for SDK 10, the normal `dotnet` command will not select SDK 11.
Use `dotnet --list-sdks` to locate the installed SDK; do not change the tracked
pin merely to work around a local installation.

On Linux, for build-only feedback, a session-owned executable named `dotnet`
can select the newer SDK explicitly. Replace both paths with those on the host:

```sh
#!/bin/sh
exec /path/to/real/dotnet exec /path/to/sdk/11.0.101/dotnet.dll "$@"
```

Put its directory first on `PATH`, then use `test.ps1 -BuildOnly` as usual.
Keep this shim outside the checkout and remove it when finished. The build may
need to restore the older framework's targeting packs. This is diagnostic
feedback, not evidence that the pinned-SDK gate passed. Running `net10.0`
tests also needs a compatible runtime and still follows the isolation rules above.

### Test categories and current gates

Scopes are project selections, not guarantees of test categories. Categories
describe the evidence a test provides; they do not reliably correspond to one project
or a name pattern. See the [test taxonomy](test-taxonomy.md) for placement rules and
examples. The table below describes the current test layout and gates, not new
category-specific CI jobs:

| Evidence category | Existing homes and purpose | Current selection and gate |
| --- | --- | --- |
| Unit/component | Project-local suites under `tests/agent`, `domain`, `extensions` and `gateway`; tests isolate a production component from dependencies. | `unit` includes these suites; `focused` selects a project and filter. The PR CORE traversal also includes these suites. |
| Architecture and runner contracts | `tests/architecture`, plus offline runner/adapter contract tests under `scripts/repo` and `infra/buildtest`. | Architecture tests are in `unit` and CORE. The PR `adapter-contracts` job runs the selected offline runner regressions separately. |
| Integration and persistence seams | `tests/integration` and `tests/persistence`; exercise the real boundary being asserted, such as a disk writer, database store or request pipeline. | Persistence projects are in `unit`; integration projects are not. Most are in CORE. `focused` selects a project/filter, not a named subsystem; PR CORE runs the complete non-browser set rather than inferring affected areas from a diff. |
| Deterministic scenarios | `tests/scenarios`; exercise channel-independent user/conversation/session flows through the scenario harness. | Included in `unit` and CORE; an individual project can be selected with `focused`. |
| External-provider integration | Provider tests that call real configured services. | May be present but deliberately skipped in ordinary CORE without the required capability. The separate same-candidate `provider` lane must pass those cases for matrix readiness. |
| Browser or concrete-channel E2E | Playwright/UI and concrete transport end-to-end flows under `tests/e2e` and the quarantined integration E2E projects. | Excluded from CORE. `full` is diagnostic and does not by itself establish browser acceptance or ordinary readiness. Follow the quarantine and evidence rules below. |

`full` is not a synonym for the main-branch `full-tests` workflow job: that job
currently uses the non-browser CORE filter. The labels describe different things,
not an additional category of tests. Renaming scopes or CI check identities would
require a separate policy change, including review of branch-protection check names.

| Development stage | Current validation requirement |
| --- | --- |
| Commit or push a development branch | No passing-test gate. Run focused checks for feedback when practical; pending or failing validation does not block development publication. There is deliberately no local pre-commit test gate. |
| Open or update a draft PR | No passing-test gate. Drafts may record unfinished work; applicable CI checks run for code changes. |
| Mark ready, declare complete, or merge | All applicable required checks and the session-appropriate authoritative candidate validation must pass. For cloud sessions this includes PR `CI: Build & Test` CORE and the required same-candidate capability matrix. Browser changes additionally need browser acceptance evidence; CORE is not a substitute. |

The current workflow does not select integration suites by changed subsystem:
its PR gate runs the full non-browser CORE traversal. Area-specific hard gates would
need explicit, maintained test ownership/selection metadata before CI could select
them reliably; project names or diff heuristics alone are not evidence of coverage.

### Adapter implementation

Each target is implemented in `scripts/repo/test-adapters/<target>/Adapter.ps1`.
The folder name is the exact `-Target` value; the facade loads that script and calls
`Invoke-TestAdapter -Request -Result -Root -OutputPath -TimeoutSeconds -Options`.
There is no separate target-to-script switch to maintain.

Each adapter also implements `Get-TestAdapterExecutionId -Request -Files -Root -Tests`.
Matrix assembly calls this contract to verify target-specific execution proof;
the shared matrix code does not import provider implementations.

Keep transport-specific scripts and helpers in their adapter folder. All adapters
import `scripts/repo/test-library/Testing.psm1` for shared source, process and
evidence functions. `test-library/TestScope.ps1` owns project selection and
timeout attribution for both the worker and remote runner. The remote runner loads
it from the verified candidate snapshot; runner image identity and the separately
qualified execution-input digest remain distinct. The shared worker owns application
build/test commands; adapters own isolation, transport and cleanup. Do not add adapter
dependencies on loose scripts in `scripts/repo/` or retain superseded public entry points.

The local-container adapter is blocked before container creation and cannot certify
capability evidence: engine inspection can miss runtime-injected mounts. A future
qualified adapter must prove actual mount provenance for both build and test
containers, keep test networking disabled, and reject host state exposure. Engine
inspection or trust-material names alone do not establish that proof.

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

[`local/Safety.psd1`](../../scripts/repo/test-adapters/local/Safety.psd1) records
the reviewed fixture closure hashes. Changed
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
This contract does not certify exact browser case or screenshot coverage.
Keep TRX raw rows as evidence; aggregate counters alone cannot prove execution.

Reuse [`SourceSnapshot.psm1`](../../scripts/repo/test-library/SourceSnapshot.psm1),
[`RunnerResult.ps1`](https://github.com/sytone/botnexus/blob/main/infra/buildtest/runner/RunnerResult.ps1),
[`Invoke-BoundedCoreTests.ps1`](../../scripts/repo/test-library/Invoke-BoundedCoreTests.ps1) and
[`Assert-TestResultContract.ps1`](../../scripts/repo/test-library/Assert-TestResultContract.ps1).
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
| `linux` | Existing qualified Azure adapter; local-container is currently blocked | Linux/source/isolation proof |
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
# Currently blocked pending local-container mount provenance.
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

Use `scripts/repo/test.ps1` with
`-CoreLaneResultPath @(<windows-result>, <linux-result>, <provider-result>)`
for final matrix assembly, or `-CoreLane windows|linux|provider` to execute one
noncertifying lane. There is no single-run receipt-cache shortcut, legacy mode
resolver or commit-time validation wrapper. Select the execution target explicitly.
Push development commits promptly; do not wait for final candidate validation.
The applicable gate must pass before readiness or merge, not before development
publication. Running tests does not authorize merge, deployment or qualification.

For Windows isolation, use
`-Target sandbox -CoreLane windows -SandboxToolchainPath <prepared-directory>`.
For container execution, use `-Target local-container` with a dedicated
`-ContainerConnection` and `-ContainerImage`. These identify existing operator-prepared
infrastructure; the adapter must not select an arbitrary shared engine or provision it.
Neither route reuses historical host-suite receipts.

Browser-emulated E2E remains quarantined under #3601/#4178. CORE exclusions are
not passing browser evidence. Preserve all required CI checks and coverage/result
thresholds. Documentation-only changes require `npm run docs:build`, not CORE;
mixed documentation/code changes require CORE. Install dependencies only if missing.

## Reclaiming orphaned host firewall rules

The isolated adapters do not create host testhost firewall rules. Rules left by
previous host executions can still require cleanup.

When someone answers an interactive firewall prompt, Windows creates rules named
`TCP Query User{<GUID>}<program path>` with **no group at all**. A prune that iterates
`Get-NetFirewallRule -Group 'BotNexus-Testhost'` does not find these rules, so rules
for deleted worktrees can accumulate.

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

## Related Documentation

- **[Azure operator reference](azure-build-test-runner.md)** - remote runner operation
- **[Release qualification](runner-release-contract.md)** - runner compatibility and approval
- **[validation-receipts.md](validation-receipts.md)** - content-addressed receipt reuse in pre-commit
- **[git-worktree-config-hardening.md](git-worktree-config-hardening.md)** - worktree config hygiene
- **[../getting-started-dev.md](../getting-started-dev.md)** — building and debugging BotNexus
