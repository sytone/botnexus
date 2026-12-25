# Stale-base merges and tree-wide rules

## Why this exists

A pull request can be green against its own base and still turn `main` red once merged. One PR
adds a **tree-wide** rule (for example, the primitive-ID parameter fence, which scans every
non-boundary source file); another PR, branched before the rule existed, adds code that
violates it. Neither branch contains the other's commit, so each PR's `core-tests` result is
**correct for its base**. The first tree that contains both the rule and the violation is
`main` itself. Bursts of merges on mutually stale bases make this likely, not rare.

This is structural, not a one-off. It is available to **any** rule whose verdict depends on the
whole tree rather than on the diff:

| Rule | Where |
| --- | --- |
| `PrimitiveIdParameterFenceArchitectureTests` | `tests/architecture/BotNexus.Architecture.Tests/` |
| `ConfigFieldCoverage` | `tests/architecture/BotNexus.Architecture.Tests/` |
| `CoreTestScopeConsistency` | `tests/architecture/BotNexus.Architecture.Tests/` |

Per-file unit tests are **not** vulnerable in this way, because a file and the test that covers
it move together in the same commit. A tree-wide rule and a violation of it can move separately,
which is precisely the hole.

## The mechanism

`.github/workflows/ci-base-freshness.yml` runs only on pull requests.

### `base-freshness` (pull requests)

1. Checks out the PR head at its exact SHA.
2. Fetches and merges the **current tip of `main`** into it — a test-only merge that is never
   pushed. A conflict fails the job with an explicit "rebase or merge `main`" message, because
   the rules cannot be evaluated on a tree that does not exist.
3. Runs `BotNexus.Architecture.Tests` against that **merged** tree.

The critical difference from `core-tests` in `ci-build-test.yml`: `core-tests` answers *"is this
PR green against the base it was branched from?"*. `base-freshness` answers *"is the tree that
will exist on `main` after this merges green?"*. In that race, `core-tests` is
correctly green for both PRs, while `base-freshness` is red for whichever merges second.

Only the architecture project runs, so the job costs a fraction of a full suite while covering
every rule class that a stale base can defeat.

### Main health is reported by the primary CI workflow

The former `main-health` job subscribed to `CI: Build & Test` completion and ran hourly to
repeat its latest conclusion. It did not run tests or diagnose failures, and its conclusion could disagree with the underlying
run: a cancelled test job surfaced as a duplicated workflow failure rather than proof of a
product-test failure. The extra runs and annotations had no operational consumer.

The `workflow_run`, hourly `schedule`, and manual trigger have therefore been removed from
this workflow. To assess `main`, inspect the newest `CI: Build & Test` run and its jobs directly;
a cancelled or missing test verdict is not green. The PR merge-tree gate and its
inherited/introduced classification remain.

### Inherited vs introduced

When `base-freshness` fails it queries the latest `main` conclusion and writes a **Verdict**
section into the GitHub step summary:

- `main` is `failure` → **INHERITED (probably).** Compare failing test names with the linked
  `main` run before touching any code.
- otherwise → **INTRODUCED.** A tree-wide rule fails on the post-merge tree even though the PR
  may be green against its own base.

The verdict sits at the top of the failing job, so no one has to diff two runs by hand.

## What is still not covered in-repo

A workflow can make a stale-base violation **visible and failing**; it cannot make GitHub refuse
the merge button. That requires repository settings, which are not files in this repository:

> On the `main` branch protection rule (or ruleset), enable
> **"Require branches to be up to date before merging"** and add
> **`base freshness (tree-wide rules on merged tree)`** to the required status checks.

Without that setting, `base-freshness` is advisory: it will be red on the offending PR, but
nothing stops an administrator merging anyway. A GitHub **merge queue** on `main` is the
equivalent alternative — it builds the prospective merged tree before landing it, which is the
same guarantee obtained from GitHub rather than from this workflow.

## Do not "fix" a fence by widening its baseline

Every fence baseline in `BotNexus.Architecture.Tests` is **shrink-only**. When
`base-freshness` reports a tree-wide violation, fix the violating code — convert the primitive
to its typed ID, add the missing config coverage, correct the test scope. Adding the offending
file to a baseline converts a caught regression into a permanent one and defeats the entire
point of the fence.

## Related

- [`running-tests.md`](running-tests.md) — test scopes and what `core` means.
- Provenance: #3173 holds the evidence trail (failing run and commits) for this mechanism.
  `BaseFreshnessGateArchitectureTests` requires this citation.
