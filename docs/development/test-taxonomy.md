# Choose the right test category

Use this guide when adding or reviewing BotNexus tests. Choose the smallest test that proves the behavior, and name the boundary it actually exercises. A **seam** is a boundary between components, such as a caller and its database store. A mock at that boundary cannot prove the real components work together.

This page describes the existing layout and contributor routing at repository revision `469cbeb8c2`. It does not add enforcement, move projects, or declare the [test taxonomy epic #1958](https://github.com/sytone/botnexus/issues/1958) complete.

## Choose by the evidence you need

| What you need to prove | Where to put it | What the test must exercise |
| --- | --- | --- |
| One production project's behavior, including isolated unit or component tests | Its exact mirror under `tests/agent`, `tests/domain`, `tests/extensions`, or `tests/gateway` | The production code under test. Test doubles can isolate dependencies; they do not establish integration coverage for those dependencies. |
| A dependency, project-layout, or other structural invariant | `tests/architecture/BotNexus.Architecture.Tests` | The actual assemblies, references, or repository files relevant to the rule. |
| Multiple components work across a real seam | `tests/integration` | The real boundary named by the assertion: for example, a writer and real filesystem. Do not mock the boundary and call the result integration evidence. Unrelated dependencies may still be controlled. |
| A caller/store interaction, durability, or concurrent write invariant | Existing suites in `tests/persistence` | The real store and database behavior, with explicit deterministic ordering where operations interleave. This is an existing specialized home for integration seams, not a demand to move these tests into `integration`. |
| A user flow through an actual browser or concrete channel transport | `tests/e2e` | The real browser/channel path being claimed. A fake provider can make replies deterministic, but a virtual channel cannot prove a concrete transport. A placeholder or skipped stub is not passing coverage. |
| A channel-independent citizen, conversation, or session acceptance flow | `tests/scenarios` | The typed harness domain-specific language (DSL), `VirtualChannelAdapter`, and scripted provider responses. Do not reference concrete channel extensions or reach through the DSL into dependency injection (DI). |

These categories describe evidence, not test-name keywords. Existing integration projects with `E2E` in their names do not all prove browser or channel end-to-end behavior. Provider conformance already has a home at `tests/agent/BotNexus.Providers.Conformance.Tests`; `tests/examples` covers examples, and `tests/tools` covers tooling outside `src/`. Do not create a new root-level or `conformance` category to accommodate them.

### SQLite fixture placement

Use the named shared in-memory database from `tests/BotNexus.Testing/SqliteMemoryDatabase.cs`
for SQLite store behavior, migrations, and cross-connection database semantics when the asserted
contract does not depend on a physical database file. Keep its database owner alive for the full
test so separately opened connections share the same database.

Put tests in `tests/integration/BotNexus.Integration.SqlitePersistence.Tests` when the assertion
requires an OS-backed SQLite file: resolved database paths, file permissions, filesystem locks,
WAL/sidecar files, or creation/deletion behavior. A temporary file is not needed merely because a
test exercises a real SQLite store. If an owning store only accepts a path and has no in-memory
configuration, keep file-specific coverage in the integration project rather than duplicating
database logic there.

### Examples and limits

- **Real disk integration:** [ConfigWriteDurabilityDiskTests](https://github.com/sytone/botnexus/blob/main/tests/integration/BotNexus.Integration.ConfigDiskE2E.Tests/ConfigWriteDurabilityDiskTests.cs) checks physical backups, temporary-file cleanup, and replacement contents. These assertions require the real filesystem, not a mocked writer. This is evidence about the existing disk-writing compatibility path, not a recommendation to introduce a new configuration authority.
- **Real persistence seam:** [SessionLostUpdateSeamTests](https://github.com/sytone/botnexus/blob/main/tests/persistence/BotNexus.Persistence.Seam.Tests/Sessions/SessionLostUpdateSeamTests.cs) uses the real SQLite store and database file to characterize fenced and unfenced writes. A mock store would replace the very guarantee under test. See [Persistence seam testing](persistence-seam-testing.md) for write classification and deterministic interleavings.
- **Deterministic scenario:** [VirtualWorld](https://github.com/sytone/botnexus/blob/main/tests/scenarios/BotNexus.Scenarios.Harness/VirtualWorld.cs) boots a production-shaped in-process gateway graph in an isolated home, with a virtual channel and scripted provider. It proves platform flows without proving Telegram, Service Bus, or browser transport behavior. [ScenarioSuiteArchitectureTests](https://github.com/sytone/botnexus/blob/main/tests/architecture/BotNexus.Architecture.Tests/ScenarioSuiteArchitectureTests.cs) enforces channel independence, DSL use, and a public harness surface that does not expose DI primitives. Use explicit readiness/completion signals and controlled time rather than sleeps.
- **Stub is not E2E evidence:** [ServiceBusLoopbackStubTests](https://github.com/sytone/botnexus/blob/main/tests/e2e/BotNexus.E2E.ServiceBus.Tests/ServiceBusLoopbackStubTests.cs) explicitly skips because its transport loopback is not implemented. A project folder or green aggregate cannot turn that placeholder into exercised coverage. Browser-emulated E2E also remains quarantined from ordinary validation under [#3601](https://github.com/sytone/botnexus/issues/3601).

## Preserve the exact source mirror

For a production project, preserve every relative category/intermediate folder and add `.Tests` to the project directory and project name:

```text
src/gateway/BotNexus.Gateway/BotNexus.Gateway.csproj
  -> tests/gateway/BotNexus.Gateway.Tests/BotNexus.Gateway.Tests.csproj
```

[SrcTestsMirrorArchitectureTests](https://github.com/sytone/botnexus/blob/main/tests/architecture/BotNexus.Architecture.Tests/SrcTestsMirrorArchitectureTests.cs) is the current enforcement source:

- Every recursively discovered `src/**/*.csproj`, outside `bin` and `obj`, needs its exact mirror unless listed in `TestMirrorExemptions` with a justification.
- There are eight explicit source-project exemptions at the revision above. Being an abstraction, adapter, or composition project does not automatically exempt a new project. Add the mirror or make an explicit justified exemption change; stale exemptions fail the fence.
- Projects under `tests/` must use a known first-level category: `architecture`, `agent`, `domain`, `extensions`, `gateway`, `persistence`, `integration`, `e2e`, `scenarios`, `examples`, or `tools`.
- `RootLevelTestExemptions` is empty and closed. Cross-cutting projects must not be added directly under `tests/`.

The `.Tests` suffix rule above is the exact **source-mirror** mapping, not a blanket naming check for everything under `tests/`. The existing `tests/integration/BotNexus.Integration.ProviderTests` name is legacy. `tests/scenarios/BotNexus.Scenarios.Harness` is a reusable class library, not a runnable test project. Neither changes the required naming of a new source mirror. The layout fence does not classify test semantics or prove that every test in a category exercises the boundary described here.

## Build discovery and safe validation

Use [Running tests](running-tests.md) for testing policy, scope/target selection,
host-safety review and candidate validation. See [Developer setup](../getting-started-dev.md)
for tools and the [Azure runner guide](azure-build-test-runner.md) for provider setup.

[Root dirs.proj](https://github.com/sytone/botnexus/blob/main/dirs.proj) composes the production and test traversals plus tooling. [src/dirs.proj](https://github.com/sytone/botnexus/blob/main/src/dirs.proj) and [tests/dirs.proj](https://github.com/sytone/botnexus/blob/main/tests/dirs.proj) discover `.csproj` files recursively and explicitly exclude `bin` and `obj`. A newly placed project is discovered from disk; do not maintain a separate `.slnx` list for this traversal. Discovery also includes support libraries and does not by itself mean every discovered project contains runnable tests.

Project discovery is not evidence that the projects ran. Apply the result acceptance
and browser quarantine rules in [Running tests](running-tests.md#result-and-acceptance-contract);
this taxonomy does not qualify execution targets.
