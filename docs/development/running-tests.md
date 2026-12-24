# Running tests

This page is the single source of guidance on which tests to run and where to run them.
Other documents link here instead of restating it. The guidance will be refined over time.

## The rules

- **Build freely.** Run `dotnet build` on the host whenever you need to. Compilation needs no environment isolation.
- **Run tests only through `Invoke-Tests.ps1`.** `scripts/repo/test/Invoke-Tests.ps1` is the only entry point. Do not call `dotnet test` directly or add another wrapper.
- **`local-container` is the default.** When you omit `-Environment`, every run uses `local-container` except the cases allowed on the host: `pester`, `ci-core`, and a `focused` run of a project under `tests/unit/`, which default to `local`.
- **Small unit tests run locally.** While you develop a small, isolated unit test, run it with `focused` and its `tests/unit/` project.
- **Bigger runs use `local-container`.** Anything larger than a focused unit-test loop, or any test that can start a gateway or touch shared services, runs in `local-container`. Do not override it with `-Environment local`.
- **Pull requests are verified by CI.** GitHub Actions runs `-Scope ci-core` and `-Scope pester` on every code PR. A PR is not ready until its required checks pass on the current head.

## Choose a scope and environment

| What you need | Scope | Default environment |
| --- | --- | --- |
| Fast feedback on a small, isolated unit test | `focused` with the `tests/unit/` project and an optional filter | `local` |
| Everything your branch affects | `impacted` | `local-container` |
| A broader run, or tests that can start gateways or use shared services | The narrowest scope below that covers the change | `local-container` |
| The browser (Playwright) suite | `browser` | `local-container` (pass `-Environment remote-container` for the provisioned Azure runner) |
| Repeatable install or Windows UI testing on a clean Windows guest | Any .NET scope | `sandbox`, passed explicitly |
| Script (`*.Tests.ps1`) tests | `pester` | `local` |
| Required PR verification | `ci-core` and `pester` | `local` on the GitHub runner (CI only) |

```powershell
pwsh -NoProfile -File scripts/repo/test/Invoke-Tests.ps1 -Scope focused -Project tests/unit/domain/BotNexus.Domain.Tests/BotNexus.Domain.Tests.csproj -Filter 'FullyQualifiedName~ConversationTitle'
pwsh -NoProfile -File scripts/repo/test/Invoke-Tests.ps1 -Scope impacted -From origin/main
pwsh -NoProfile -File scripts/repo/test/Invoke-Tests.ps1 -Scope core
```

Run from your task worktree, or pass `-WorktreePath` to select another checkout.

## Scopes

| Scope | Selection |
| --- | --- |
| `focused` | A project, a test filter, or both. A filter without a project searches the test traversal. |
| `impacted` | Test projects affected by branch or working-tree changes, plus the architecture and scenario safety nets. |
| `unit` | `tests/unit` |
| `integration` | `tests/integration` |
| `architecture` | `tests/architecture` |
| `e2e` | `tests/e2e`, including the live portal and channel suites. |
| `browser` | `tests/browser`, the isolated Playwright suite. |
| `core` | `unit`, `integration`, `architecture`, and `scenarios`: everything except the quarantined `e2e` and `browser` suites. |
| `ci-core` | The `core` selection under CI's bounds: a deadline, a completion receipt, and a minimum test count. Not a development scope. |
| `pester` | Every `scripts/**/*.Tests.ps1` file, each in its own `pwsh` process: Pester suites through Pester 5, plain scripts by exit code. Runs with `-Environment local` and records one TRX per file. CI runs it on every code PR. |

The shared library in `scripts/repo/test/test-library/` builds the command and forwards the scope to the MSBuild traversal in `tests/dirs.proj`, which selects projects by folder. `focused` uses the requested project, filter, or both.

For `impacted`, the shared library resolves the selection on the host before the adapter starts, so the .NET SDK must be installed even when tests run in a container or Sandbox. Selection diffs from the merge-base of `-From` (default `origin/main`, fetched first) and includes working-tree changes. The adapter receives `projects.txt` in the run directory, one path relative to `tests/` per line. If analysis fails, the command reports the error instead of running a different set.

## Environments

- `local` runs tests directly on the host. It is the default only for `pester`, `ci-core`, and `focused` runs of a `tests/unit/` project. Never use it for tests that launch gateways or touch live services or data.
- `local-container` is the default for every other run. It uses Docker when it is on `PATH`, otherwise Podman, and runs test hosts in an ephemeral container. It copies a snapshot of your tracked and untracked, non-ignored files into the container, so uncommitted edits are tested and no container build output lands in your checkout. Only the results directory and the read-only git metadata are mounted. It does not share the host network or mount live BotNexus configuration or data. The runner image is built from `scripts/repo/test/test-adapters/local-container/Containerfile` (the CI toolchain: .NET, Node and Playwright Chromium) and cached by content hash; NuGet packages persist in the `botnexus-nuget` volume. The selection is built first and then tested with `--no-build`, the same order CI uses.
- `remote-container` runs the unfiltered `browser` scope on the provisioned Azure runner. Its adapter is self-contained in `scripts/repo/test/test-adapters/remote-container/` and reads its settings from `BOTNEXUS_BUILDTEST_*` environment variables.
- `sandbox` runs in a disposable [Windows Sandbox](https://learn.microsoft.com/windows/security/application-security/application-isolation/windows-sandbox/) guest, a clean Windows that is discarded when the run ends, for repeatable install and Windows UI testing without maintaining a VM. It needs the Windows Sandbox optional feature (`Containers-DisposableClientVM`), and only one Sandbox can run at a time. The same worktree snapshot is built inside the guest with the host's .NET SDK and Git, mapped read-only with the git metadata and the host NuGet cache (a read-only fallback folder). Only the run directory is writable. The guest has no Node or Playwright, so use `local-container` for `browser`. The first boot of the day can take several minutes; a focused unit project then takes about a minute.

## Results

Each run writes `result.json`, `test.log`, and TRX files to a new directory under `artifacts/testing/`, or to the empty directory passed with `-OutputPath`. Every scope and environment is judged by the same fail-closed contract in `test-library/RunnerResult.ps1`: a zero exit only passes when the TRX files prove a complete run with no failures, so missing, empty, or contradictory results fail with a `failureReason`. The exit code is the verdict. A missing or unsupported runner reports an error; the entry point never switches environment or silently changes scope.

## Related documentation

- [Test taxonomy](test-taxonomy.md) — which kind of test to write and where it lives
- [Getting started](../getting-started-dev.md) — building and debugging BotNexus