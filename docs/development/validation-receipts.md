# Validation receipts and recovery

For contributors operating the Azure adapter. This page describes exact-candidate
receipt identity, storage and interrupted-run recovery. The candidate workflow and
publishing gate are owned by [Running tests](running-tests.md#final-candidate-and-publishing).

The public facade never skips a requested execution because an old receipt exists.
The [required capability matrix](running-tests.md#required-capability-matrix) rechecks
qualified Azure lane receipts, but no single-run receipt certifies that matrix.
Staged/local receipt caches, their environment selector and commit-time consumers
have been removed. No git hook runs test validation.

## Remote Azure receipts

The default remote path uses a separate receipt at
`<worktree-git-dir>/botnexus-validation/azure-buildtest.json`. The implementation is
[`AzureBuildTestRecovery.psm1`](../../scripts/repo/test-adapters/remote-container/AzureBuildTestRecovery.psm1);
the remote adapter accepts the current execution's receipt and retains it as lane evidence.

An Azure receipt uses outer `version: 2` and records:

- HEAD, base reference/commit, candidate tree and fingerprint, including the raw source digest.
  This covers the actual worktree candidate, not only staged files.
- Requested mode, run/execution identity, completion time and verified version 1 source proof.
- `runnerRelease`: exactly `releaseId`, `image`, `manifestSha256`, `runnerInputDigest`,
  `payloadVersion`, `evidenceVersion` and `mode`.
- `executionConfiguration: image-entrypoint-v1`.

Creation requires successful provider execution, the matching immutable image and execution
configuration, current external qualification, unchanged candidate, verified source proof and
complete numeric test evidence. Diagnostic runs never issue a receipt. Use
`scripts/repo/test.ps1 -Scope core -Target remote-container`. The lower-level
`playwright` mode is browser-only and still needs its fresh Playwright artifact.

Adapter acceptance requires v2 evidence, matching fingerprint/HEAD/base/tree and the requested mode,
valid source proof and a fresh approval comparison selected by the trusted coordinator's
launch-environment `BOTNEXUS_RUNNER_RELEASE_MANIFEST`. This external profile sits outside the
repository under ordinary existing user-profile permissions. Matrix import trusts the previously
validated execution image in local evidence; it does **not** query the provider again. The
coordinator, local shell, scripts, Git metadata and receipts are trusted. Native peer tool
restrictions do not provide OS/shell isolation or operator-only ACL/nonreplacement guarantees. Neither receipt data nor a persisted manifest path is approval
authority. Legacy receipts cannot self-upgrade.

Changing or revoking approval blocks reuse. The launch binding hashes exact manifest bytes,
so even whitespace-only rotation invalidates old evidence. Missing capabilities, unknown
capabilities and changed execution inputs are real blockers, not permission to edit a receipt
or bypass source/completeness checks. A failed evidence check is not permission to
relaunch an uncertain execution. See the [manifest schema, lifecycle and trust limits](runner-release-contract.md).

## Related Documentation

- **[running-tests.md](running-tests.md)** - scope, isolation and capability-matrix acceptance
- **[azure-build-test-runner.md](azure-build-test-runner.md)** - remote Azure validation

## Recover an interrupted Azure receipt wait

For contributors using remote validation, `Invoke-AzureBuildTest.ps1` now prints a
**Recovery context** path before waiting. `-NoWait` also returns it as `ContextPath`.
The v2 context is stored under the worktree's Git directory, not in the temporary
download directory. Keep that file and the candidate unchanged. Recovery also needs the current
operator-selected `BOTNEXUS_RUNNER_RELEASE_MANIFEST`; a context cannot select its own approval.

If the client stops waiting, do not start a second validation run. With PowerShell 7,
Azure CLI, and access to the original job and artifact storage, run this from the
repository root. Replace the two variables with the original context and worktree:

```powershell
scripts/repo/test-adapters/remote-container/Resume-AzureBuildTest.ps1 -ContextPath $contextPath -WorktreePath $worktree
```

This queries the **existing execution** and downloads its original artifact prefix.
It does not upload source, start another execution, or delete remote artifacts.
A running or failed execution is rejected. Try recovery again only after you have
confirmed that the original execution succeeded; recovery does not wait or poll.

Recovery rereads current external qualification before download and again at final certification.
It requires the original provider's successful execution status, matching immutable execution
image, `image-entrypoint-v1` without command/args overrides, matching run/mode environment,
canonical `result.json`, verified source digest, and complete numeric test results. It recomputes HEAD, base commit, prospective tree and source fingerprint.
Changed candidates, missing or malformed evidence, incomplete tests and fixture failures
cannot produce a receipt. The adapter's receipt validator also checks the full candidate
identity, source proof and current qualification when importing recovered evidence.

Identical recovery is safe to repeat and concurrent identical writers converge.
Before execution starts, the launcher persists the current receipt's byte hash (or
explicit absence) with the start fingerprint. Finalization takes a bounded exclusive
worktree lock and replaces the singleton receipt only if that predecessor still matches.
The previous receipt is archived by byte hash in the Git validation directory. Normal
subsequent runs and recovery can therefore replace the expected old receipt without
manual deletion. A distinct intervening writer wins: a late conflicting run fails closed
and cannot overwrite its receipt. Do not delete or edit receipts to bypass that conflict.
Playwright mode checks `playwright.log` in the fresh canonical download before merging local
artifacts, so a stale local copy cannot certify a run.
Older runs without a v2 qualified launch context cannot use this recovery path. Legacy contexts
cannot acquire approval after the fact. Changed manifest bytes, even whitespace-only edits,
invalidate the original binding; do not edit the context to make it match. Recovery
also requires that the original artifacts still exist remotely; normal successful runs
may already have cleaned them up. Use `-KeepRemoteArtifacts` when starting a run whose
remote evidence needs to remain available after success.

### Run the isolated recovery regressions

The `adapter-contracts` CI job runs the synthetic facade, release/sender/receipt,
source-snapshot, ownership and recovery regressions on an isolated Linux runner.
It requires no real container engine connection, Azure approval or credentials.
It is separate from .NET CORE and does not replace capability-matrix validation.

To reproduce the recovery checks in another isolated Linux validation environment,
run these commands from the exact candidate and retain their output alongside CORE evidence:

```powershell
pwsh -NoProfile -File scripts/repo/Test-AzureBuildTestRecovery.ps1
pwsh -NoProfile -File scripts/repo/Test-AzureBuildTestFinalization.ps1
Import-Module Pester -RequiredVersion 5.7.1
Invoke-Pester -Path ./scripts/repo/Test-SourceSnapshot.ps1 -Output Detailed
```

These fixtures use synthetic Git repositories and provider/runner documents, with Azure
commands fenced offline. They do not start Azure executions, gateways or product test
hosts. The source-snapshot fixture includes two case-sensitive filesystem assertions that
require Linux; a Windows result cannot substitute for them. The finalization fixture
also starts two bounded synthetic PowerShell children to test distinct concurrent writers.
