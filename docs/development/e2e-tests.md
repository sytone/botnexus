---
owner: shared
ai-policy: open
---

# End-to-end tests

The `BotNexus.Integration.E2E.Tests` project simulates the **new user
experience** from a clean slate: it packs and installs the in-tree CLI as a
global tool, runs the green-field provisioning flow, starts the gateway, and
then drives the Blazor portal with Playwright.

## What it covers

Per test-run sandbox under `Path.GetTempPath()/botnexus-e2e/<runId>/`:

1. `dotnet pack` the in-tree `BotNexus.Cli` into a per-run `pack/` directory and
   `dotnet tool install` it into a per-run `tool/` directory.

   The pack stamps **`PackageVersion` only** - `99.99.99-e2e-<hash>`, which gives
   `dotnet tool install --version` a unique per-run identity. MSBuild `Version` stays at
   the repo's real assembly version. Setting `Version` to the synthetic stamp as well
   propagates it through every `ProjectReference`, so the CLI is compiled against
   `99.99.99.0` while its dependencies - copied from the shared `src/**/bin/Release` tree
   that the runner and the fixture prebuild both write - carry the repo version. The
   installed tool then dies during `init` with
   `Could not load file or assembly 'BotNexus.Agent.Providers.Core, Version=99.99.99.0'`.
   It also forces a cold rebuild of the whole closure from inside a testhost, which dominates
   fixture-startup cost.

   The pack also runs under the same machine-wide mutex as the solution prebuild, and
   the install layout is verified by name before any CLI verb runs, so a bind fault fails at
   the step that produced it rather than as an opaque `exited 1` later.

   **`BotNexus.Cli.Package.Integration.Tests` is subject to the same rule** (intermittent failures are tracked by #3237). That project's
   `LocalCliInstallFixture` packs through `CliPackIsolation`; stamping the synthetic value as
   *both* `Version` and `PackageVersion` there produces the same intermittent
   `Could not load file or assembly 'BotNexus.Agent.Providers.Core, Version=99.99.99.0'` during
   `init`, reddening unrelated PRs. Two properties are involved and they are not interchangeable:

   | Property | Correct value | Effect if stamped synthetically |
   |---|---|---|
   | `PackageVersion` | `99.99.99-<kind>-<hash>` | none — this is what gives `dotnet tool install --version` a per-run identity |
   | `Version` | the repo assembly version (`Directory.Build.props`) | flows into every `ProjectReference`, recompiles the whole closure at a version nothing else on the machine carries, and the CLI then binds a dependency version the packaged copy may not have |

   **If you add another pack-and-install fixture, stamp `PackageVersion` only.** The install-layout
   guard must also expect the *repo* version rather than the pack stamp — expecting the synthetic
   value leaves the guard silent on a genuinely broken layout.
2. `botnexus init --target <home>` — fresh `BOTNEXUS_HOME`.
3. `botnexus provider add --name integration-mock --api integration-mock
   --default-model integration-mock-echo --base-url <e2e-catalog.json>`.
4. `botnexus agent add <id> --provider integration-mock --model
   integration-mock-echo` × 3 (`alpha`, `bravo`, `charlie`).
5. `botnexus locations add <name> --type filesystem --path <tmp>` × 2.
6. `botnexus config set world.id`, `world.displayName`,
   `extensions.enabled true`, `gateway.defaultAgentId`.
7. `dotnet build dirs.proj -c Release` (warmup so step 8 is fast).
8. `botnexus gateway start --attached --source <repo> --target <home>
   --port <free>` — runs as a child subprocess for the test-suite lifetime.
9. Poll `GET /health` until `200 OK` (max 3 minutes).
10. Playwright opens `http://127.0.0.1:<port>/` and asserts the portal renders.

## Running locally

```pwsh
# One-time: install Chromium for Playwright.
dotnet build dirs.proj -c Release
pwsh tests/browser/BotNexus.Integration.E2E.Tests/bin/Debug/net10.0/playwright.ps1 install chromium

# Run the suite.
pwsh scripts/repo/test/Invoke-Tests.ps1 -Scope browser -Environment local-container
```

The fixture installs Chromium on first run if it is missing, but a manual
install up front makes the first test more predictable.

## Mock catalog

`MockCatalogs/e2e-catalog.json` ships next to the test assembly and is wired
into the integration-mock provider via `provider add --base-url`. Add new keys
here (e.g. `TOOL_CALL_SEQUENCE`, `LONG_RUNNING`) rather than mutating
`DefaultCatalog` in production code so the catalog stays test-only.

Current keys:

- `HELLO_WORLD` — short four-delta response, useful as a liveness probe.
- `MULTI_DELTA` — ~14 deltas with ~80 ms inter-delta delay, used to exercise
  the portal's streaming-assembly path.

## Fixture-success skips are a mass-vacuity generator

An xUnit **collection fixture** is constructed once for an entire collection. When
every test class in that collection opens with `Skip.IfNot(fixture.Succeeded, …)`,
a single provisioning fault flips one boolean and the whole collection converts
itself into skips. The runner then prints `Passed!` and exits `0`.

Any provisioning fault can do this - for example a provisioning step that exits
non-zero because `botnexus init` already seeded the agent it re-adds, or a solution
prebuild racing concurrent test hosts (`CS2012` / `MSB3883`). The whole
`NewUserExperience` collection then goes dark while CI stays green and the E2E run
reports *"No test matches the given testcase filter"*, hiding every genuinely broken
test behind that green.

### The rule

Skipping is legitimate when a suite is genuinely opt-in on external
infrastructure. The rule is that **a skip must never be the only signal**: every
fixture whose success flag gates a collection must also be watched by a test that
*asserts*. Use a plain `[Fact]` — never `[SkippableFact]`, and with no `Skip.`
call in its body — so it fails loudly and by name when provisioning fails.

`BotNexus.Integration.E2E.Tests/FixtureHealthTests.cs` is the reference shape;
`BotNexus.ExtensionBoot.Integration.Tests/ExtensionBootFixtureHealthTests.cs` is
the same pattern applied to the extension-boot gate.

This is enforced by
`BotNexus.Architecture.Tests/FixtureSuccessSkipArchitectureTests.cs`, which sweeps
every tracked test source, finds each `ICollectionFixture<T>` and its boolean
success flags, and fails when a flag gates tests via `Skip` without a
corresponding asserting health test. It resolves one level of indirection, so
hiding the gate behind a `private bool ShouldSkip() => !_fx.Succeeded;` helper
does not evade it.

### Recorded audit findings (AC4)

| Fixture | Project | Status |
|---|---|---|
| `NewUserExperienceFixture` | `Integration.E2E.Tests` | Skip-gated, **watched** by `FixtureHealthTests` |
| `ExtensionBootFixture` | `Integration.ExtensionBoot.Tests` | Skip-gated via `ShouldSkip()` indirection, **watched** by `ExtensionBootFixtureHealthTests` |
| `CliInstallFixture` | `Integration.Cli.Tests` | Not skip-gated; asserts `InstallSucceeded` directly. Compliant. |
| `LocalCliInstallFixture` | `Integration.Cli.Tests` | Not skip-gated; asserts `Succeeded` via `AssertFixture()`. Compliant. |
| `CandidateGatewayFixture` | `Conversation.Tests` | Candidate in-process HTTP/SignalR seam; startup failures fail the collection, with no availability skips |

Issue #4624 replaces the former developer-gateway probe with
`WebApplicationFactory<Program>` and `TestServer`. The conversation project runs
in ordinary CORE, using a disposable home, production in-memory stores and real
HTTP/hub routing. Only out-of-scope agent execution is deterministic. It does not
provide SQLite restart or socket-transport evidence. No connection is made to a
running developer gateway, and no architecture exemption remains.

Inspect the project's TRX: its tests must execute and pass with zero skips. The
runner rejects the former `Dev gateway not running at` reason rather than
certifying dormant conversation coverage. Aggregate CORE counts still distinguish
executed tests from intentional credential/platform skips in other projects.
Browser-emulated E2E quarantine (#3601) is independent of this in-process seam.
