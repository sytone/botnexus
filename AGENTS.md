# Agent Guidelines for BotNexus

## Platform / Runtime

BotNexus runs on **Windows and Linux**. All code, tests, scripts, and documentation must be portable across both platforms. Do not assume a single OS — CI runs on both, and developer machines vary.

## Validation

[Running tests](docs/development/running-tests.md) is the only guide to which tests to run and
where to run them, and `scripts/repo/test/Invoke-Tests.ps1` is the only test entry point. Do not
restate that guidance elsewhere; link to it.

Required validation is the PR's GitHub Actions run. Commit on the feature branch, push to start or
retry CI, then use `gh pr checks <number> --watch`. Work is not ready, merged or complete until the
current head's required checks pass; record run links and numeric results. A prior revision's
success, missing checks, cancelled runs or unexpectedly skipped required checks are not passing
evidence. Never weaken workflows, assertions, coverage thresholds or result contracts.

Documentation-only changes (`*.md`, `docs/**`) are validated by the documentation build:

```powershell
npm ci          # first time only
npm run docs:build
```

## Documentation Standards

When writing or reviewing documentation, follow the shared
[Documentation standards](docs/development/documentation-standards.md) for audience, plain language,
evidence, and review boundaries. Use [Documentation grooming](docs/development/documentation-grooming.md)
for the existing checks. Apply the standard incrementally; it does not override document ownership,
repository protections, or merge authorization.

## Durable Knowledge and Context Placement

Maintained files (instructions, skills, docs, code comments) hold guidance that stays true until
the code changes. Point-in-time context goes stale and misleads later readers and agents.

- Put temporary evidence - review findings, CI run links, validation results, rollout status,
  incident timelines, dated measurements and investigation history - in the issue or PR, not in
  maintained files.
- State the durable rule and its reason, not the story of when it was learned. Write "orphaned test
  gateways can claim the live gateway's jobs", not "on 2026-08-06 three orphans starved the gateway".
- Do not add "Last Updated" stamps, "as of" dates, "currently" or "recently" qualifiers, or
  "added in #N" provenance. Git history and the linked PR already record that.
- Reference an issue only while it tracks open work the reader must know about (a quarantine,
  a pending cutover, a frozen baseline). Remove the reference when the issue closes.
- Keep durable provenance only when a claim cannot be reassessed without it, such as the source
  commit and method for a measured audit, and keep it beside that claim.
- Illustrative dates in examples, fixtures and sample output are fine.

## Document Ownership

Some docs have a YAML front-matter header indicating ownership:

```yaml
---
owner: human          # human | ai | shared
author: BotNexus Team
ai-policy: minimal    # minimal | collaborative | open
---
```

**Respect these headers:**
- `minimal` — Fix typos and broken links only. No restructuring, no content removal. Substantive changes require explicit human approval.
- `collaborative` — May propose additions but must not remove or rewrite existing content without approval.
- `open` (default if no header) — May freely update, but don't delete useful content.

**If a doc has `owner: human` and `ai-policy: minimal`, do not rewrite or remove it during cleanup tasks.** This convention exists because a previous cleanup accidentally removed a human-authored document.

## Planning

All planning items (features, bugs, improvements, refactors) are tracked as **GitHub Issues** on `sytone/botnexus`.

**Working with issues:**
- `gh issue list` — browse open issues
- `gh issue view <number>` — read a specific issue
- `gh issue create` — file a new issue
- `gh issue edit <number>` — update an existing issue

**Issue title prefixes** (use one to categorise):
`[Portal]`, `[Gateway]`, `[Agents]`, `[CLI]`, `[Docs]`, `[Skills]`, `[Memory]`, `[Channels]`, `[Platform]`, `[Config]`

**Rules:**
- Do **not** create new `docs/planning/` folders or spec files — specs live in issues now
- When work is complete, close the issue with a comment referencing the PR or commit

## Test Enforcement

**All tests must pass before any task is considered complete.** No exceptions.

### Rules

1. **Write tests before implementation (TDD).** When adding new behaviour:
   - Write the test first — it must fail before the implementation exists
   - Implement until the test passes
   - Never write implementation code to make a pre-existing test pass by deleting the test

2. **Validate through the route in [Validation](#validation).** Run tests only through `scripts/repo/test/Invoke-Tests.ps1` as described in [Running tests](docs/development/running-tests.md).

3. **Zero failures required before readiness or completion.** Development commits may contain unvalidated work or an intentionally failing tests-first case. Mark that evidence honestly. If validation fails, fix the problem in another commit and validate again. Never weaken or skip assertions to obtain success.

4. **Do not skip or disable tests** to make the suite pass. If a test is failing, the production code or the test itself must be fixed — not removed.

5. **Do not use `--no-verify`** for code changes. There is deliberately no pre-commit hook; `scripts/repo/install-hooks.ps1` activates only the `pre-push` `core.bare` guard, and `--no-verify` skips that guard.

6. **Documentation-only changes** are validated by `npm run docs:build` (see [Validation](#validation)). A change that touches docs **and** code is a code change.

7. **If you introduce new behaviour**, add corresponding tests first (see rule 1).

8. **If you delete a class or service**, you MUST rewrite its tests for the replacement — not delete them.
   - Old class deleted → old test file deleted AND new test file created for the replacement
   - Tests are never net-deleted; they are migrated
   - A refactor that reduces test coverage is a regression

9. **Component tests (bUnit) are mandatory** for all Blazor components. Every `.razor` component must have a corresponding test covering:
   - Rendering in default/empty state
   - Rendering with data
   - User interactions (clicks, input)
   - Edge cases (loading, error, empty lists)

10. **Keep tests fast.** Measure touched projects' per-test TRX durations before and after, and report them in the PR; see [Test time and efficiency](tests/AGENTS.md#test-time-and-efficiency).

### Test Warnings

**Fix all compiler warnings in tests, including nullable and async warnings.** Do not use `#nullable disable`, `#pragma warning disable`, or null-forgiving operators (`!`) to silence warnings — fix the underlying code:
- Nullable warnings: Add proper null checks or use required initializers
- Async warnings: Await all `Task` results or mark unused values with `_ = await`
- Do not use `Task.Run(...).Wait()` or `task.Result` — these hide warnings and can deadlock

All test warnings will be treated as test failures once warnings-as-errors is enabled.

## Git Workflow

**Agents must make repository modifications and commits in a dedicated worktree by default. An agent may work directly on `main` only when a human explicitly directs it for that task.** Keep local `main` clean and aligned to `origin/main` except while carrying out that explicitly authorized work.

### Pre-Push Checklist

Before every `git push` on a PR branch, commit a clean candidate and keep validation pending until
the current head's required PR checks pass (see [Validation](#validation)). Do not use `--no-verify`
on commits containing code changes.

### Worktree Policy

- **Every agent task requires a dedicated worktree unless a human explicitly directs the agent to work on `main` for that task.** Otherwise, create one at the start of work:
  ```bash
  git worktree add ../botnexus-wt-N -b <type>/N-<short-slug>
  cd ../botnexus-wt-N
  ```

- **Local `main` must remain clean except while carrying out a human-authorized main-branch task.** After a worktree is merged and the PR closes,
  remove the worktree through the hardened helper - never with a raw `git worktree remove`:
  ```powershell
  pwsh -NoProfile -File scripts/repo/worktree/Remove-Worktree.ps1 -WorktreePath ../botnexus-wt-N -DeleteBranch
  cd ../botnexus; git checkout main; git pull origin main
  ```
  Use the hardened helper `scripts/repo/worktree/Remove-Worktree.ps1`: it retries boundedly, returns a structured `locked` outcome when Windows file locks hold the directory, and never deletes the branch unless removal succeeded. Never chain `git worktree remove ...` straight into `git branch -d/-D ...` - on a failed removal that orphans the directory and strands the commits.

- **If you find local changes on `main` outside an explicitly authorized main-branch task:** Move them to a worktree immediately before continuing work:
  1. `git worktree add ../botnexus-recover -b <type>/<recovery-slug>`
  2. Cherry-pick or push the changes to the worktree
  3. `git reset --hard origin/main` on the main repo
  4. Continue work in the worktree, then merge via PR

### Branch & PR Conventions

- `../botnexus-wt-N` — dedicated worktree per issue/PR (N = GitHub issue number)
- Branch naming: `<type>/<issue-number>-<short-slug>` (e.g. `fix/64-history-first-load`, `feat/128-gateway-plugins`)
- Ordinary PRs target `main` and never branch from another feature branch.
- **Stacked PR exception:** use GitHub native stacked PRs only when a plan has at least two dependent, independently reviewable layers. The bottom layer targets `main`; each upper layer targets the branch immediately below it. Unrelated or independently mergeable issues remain separate `main`-based PRs.
- Every stack layer keeps its own issue or explicit partial-work reason, worktree, validation evidence, title/body checks, and merge authorization. Merge bottom-up. A lower-layer change requires affected upper layers to be rebased and revalidated.
- Use GitHub CLI 2.90.0+ with the official `github/gh-stack` extension for stack topology and cascading rebases. Do not hand-maintain PR bases when `gh stack` can do so.
- `~/projects/botnexus` — always on `main`, clean and synced to `origin/main`

### PR Titles

**PR titles must follow Conventional Commits format**, exactly as commit messages do:

```
<type>(<scope>): <short summary>
```

This is critical because GitHub uses the PR title as the squash-merge commit message. A non-conforming PR title produces a non-conforming history entry.

**Rules:**
- Use the same types and scopes as commits: `feat`, `fix`, `refactor`, `docs`, `test`, `chore`, `ci`, `perf`, `build`
- Keep the summary lowercase, imperative mood, no trailing period
- Reference the issue number in the PR body, not the title (e.g. `Closes #128`)

**Examples:**
```
feat(agents): add memory consolidation on session close
fix(gateway): handle null provider response on timeout
docs(agents): add conventional commit rules for PRs
chore(deps): bump Microsoft.Extensions.* to 10.0.1
```

## Build

Run `dotnet build` as needed; compilation needs no environment isolation. Test runs follow
[Running tests](docs/development/running-tests.md).

### Build Warnings

**All compiler warnings must be treated as build failures and fixed before a task is complete.** Do not ship code with compiler warnings. This is enforced centrally via `TreatWarningsAsErrors=true` in `Directory.Build.props` once implementation lands. Fix warnings during development rather than ignoring them later.

## MSBuild Conventions

Common properties and package versions are centralized — **do not duplicate them in individual csproj files.**

- **`Directory.Build.props` (root):** Sets `TargetFramework` (`net10.0`), `ImplicitUsings`, `Nullable`, and version metadata. All projects inherit these automatically.
- **`tests/Directory.Build.props`:** Chains to the root props and adds test-specific defaults (`IsPackable`, `RunSettingsFilePath`, Shouldly reference). All test projects under `tests/` inherit both.
- **`Directory.Packages.props` (root):** Central Package Management — all `PackageVersion` entries live here. Individual csproj `PackageReference` elements must **not** include a `Version` attribute.

**When adding a new project:**
1. Do not add `TargetFramework`, `ImplicitUsings`, or `Nullable` — inherited from root.
2. Add any new NuGet packages to `Directory.Packages.props` first, then reference without `Version` in the csproj.
3. Only set properties in the csproj that differ from the defaults (e.g., `OutputType`, `RootNamespace`, `Description`).

## Code Practices

### Design Quality

**Design quality outranks a minimal diff.** Write object-oriented code with clean abstractions, and apply SOLID deliberately rather than by habit:

- **Single responsibility.** A class has one reason to change. Split controllers, managers and `Program.cs` composition that accumulate unrelated concerns, rather than adding one more branch.
- **Open/closed.** Adding a variant - a provider, channel, tool or extension - must not require edits across unrelated files. If a new variant means touching a gateway service, a controller, the CLI and the Portal, the abstraction is missing. Add the contract, do not add the branch.
- **Liskov substitution.** Implementations honour their contract fully. Do not type-check for a concrete implementation, and do not throw `NotSupportedException` for members the contract promises.
- **Interface segregation.** Keep contracts small and role-shaped. Do not add a capability that only one implementation has to a shared interface or context object; give it its own contract.
- **Dependency inversion.** Core and gateway code depend on abstractions resolved from DI, never on a concrete package. Avoid static registries, service locators and hard-coded lists of known implementations.

**Keep variant-specific code in its own package.** Provider-, channel- and extension-specific logic belongs in the package that owns that variant. Gateway, API, controllers, CLI and Portal consume contracts and stay ignorant of which implementations are registered. A `switch` or `if` on a provider id, channel name or concrete type outside its owning package is a design defect. Some existing host-side registration still requires such edits; provider registration in `Program.cs` is tracked by epic #5291. Follow those mechanisms until they are replaced, keep each to a single registration call, and never add new ones.

**No shotgun coding.** When a change needs the same kind of edit in many files, stop and introduce the abstraction that makes it a single edit. Do not repeat the pattern.

**Do not assume existing code is correct.** Existing code contains deviations from these rules, so it is not a template. When code in a change's scope violates them, fix it properly rather than wrapping or copying it. When it is out of scope, file an issue rather than extending the deviation.

**Review for design, not just behaviour.** Green tests do not prove good structure. Reviewers block on missing abstractions, leaked implementation details, god classes, duplicated logic and compatibility shims as readily as on bugs.

### Correctness and Security Rules

These five defect classes produced almost all of the 216 review findings on the provider-neutrality PRs (#5296, #5299, #5300). Get them right while writing, so review confirms the work instead of discovering these problems for the first time. Each rule needs a test that would fail without it.

1. **Secrets never reach output.** Tokens, API keys, refresh tokens and passwords must not appear in `ToString()`, logs, exception messages, CLI output or serialised JSON.
   - A `record` holding a secret overrides `PrintMembers` or `ToString`; the compiler-generated one prints every property.
   - Mark a secret property on any serialisable type `[JsonIgnore]`, unless the type is the persistence DTO for that secret.
   - Redact by key with case-insensitive matching (`apiKey`, `ApiKey` and `APIKEY` are the same key), and redact `auth:` references in verbose output.
2. **Bind credentials and endpoints to their owner.** Before using or overwriting a credential, an endpoint or a host, resolve which provider and instance owns it.
   - Never reuse one owner's credential for another provider, instance, alias or tenant.
   - Compare hosts and authorities exactly after normalisation, never by prefix or suffix.
   - A conflict between claimants fails closed. Never let registration order pick a winner.
3. **One configuration snapshot per operation.** Configuration hot-reloads, so reading `IOptionsMonitor<T>.CurrentValue` twice can return two different configurations.
   - Take one snapshot at the start of the operation and pass it down.
   - Recheck that it is current only at the commit point, with a cheap reference or generation comparison.
   - Never check a condition, release a lock (or await I/O), and then act on that check. Hold the lock across the act, or re-validate after acquiring it.
   - Do not add a per-component staleness mechanism. Use the shared one.
4. **Treat external text as untrusted in output.** Before user-, config- or network-supplied text (names, URLs, paths, device-flow URIs, error bodies) goes into Spectre markup, terminal output, HTML or a copy-paste shell hint:
   - escape it for that sink (`Markup.Escape`), and strip ANSI escape and control characters;
   - quote shell hints literally, because `$` and backticks expand in Bash and PowerShell.
5. **Fail closed and visibly.**
   - Never use an empty `catch`, or a `catch` that returns a default as if nothing failed. A corrupt store must surface as an error, not as "nothing configured".
   - A safety dependency (validator, policy, guard) is a required parameter, never `X? x = null`, so skipping it has to be explicit.
   - A lock timeout, cancellation or partial write is reported as a failure, never as success.
   - Retries are bounded and only retry transient failures; a permissions error is not transient.

**Self-review before the first push.** Before opening or updating a PR, review your own diff against these five rules and the Design Quality rules above, ideally with a code-review agent, and fix what you find. Every review round costs a full CI run, so a finding fixed locally is far cheaper than one fixed after review. The architecture ratchets in `tests/architecture/BotNexus.Architecture.Tests/` enforce parts of these rules mechanically; run them locally before pushing.

**Keep PRs reviewable.** Aim for under about 1,500 changed lines. Split larger work into independently mergeable PRs, or into a stacked PR (see [Branch & PR Conventions](#branch--pr-conventions)). Each pushed fix to a large PR triggers a new review pass over new code, so oversized PRs collect findings round after round instead of converging.

**Batch review fixes and test runs.** Every push triggers a full CI run (about 20 minutes) and a fresh review pass. #5296, #5299 and #5300 took 10, 23 and 16 pushes, about 16 hours of remote CI. On top of that came a local or `local-container` run per round, often of large projects such as `BotNexus.Cli.Tests` (about 2 minutes) or BlazorClient (about 2.5 minutes). Test runs in every environment cost time and money, so treat each one as a deliberate checkpoint, not a reflex after each edit.
- Collect every open finding first: all review threads, failing checks and your own self-review.
- When a fix touches shared code, check the rest of the code for the same defect class in that batch, rather than waiting for the reviewer to find each instance.
- Fix them together, build once, then test once for the batch with the narrowest [scope](docs/development/running-tests.md#choose-a-scope-and-environment) that covers it:
  - `focused` with a filter while iterating on one unit test;
  - `impacted` in `local-container` once before pushing the batch.

  Do not run a large project or a broad scope per commit or per finding, and do not re-run a suite whose inputs have not changed since it last passed.
- Push once per batch. Never push to address a single comment while others are still open, and do not push again while CI is still running unless you are fixing that run's failure. The remote CI run is the gate; a local run before the push is there to avoid a failed CI round trip, not to duplicate CI.

### Strongly Typed IDs and Value Objects

**A domain concept that has rules gets a type, not a `string`.** BotNexus uses [Vogen](https://github.com/SteveDunn/Vogen) source-generated value objects in `BotNexus.Domain.Primitives` for identifiers and constrained values. The canonical set is `AgentId`, `ConversationId`, `SessionId`, `UserId`, `RunId`, `JobId`, `ToolId`, `ToolName`, `WorkingDir`, `ConversationTitle`, and their siblings in that namespace.

**Why.** Two `string` parameters of the same shape are silently interchangeable. `Foo(string agentId, string conversationId)` compiles perfectly when the arguments are swapped, and the failure surfaces much later as missing data rather than as a build error. A value object makes that swap a compile error, and moves validation from "every call site remembers to check" to "impossible to construct an invalid instance".

**Rules:**

- **Declare with the Vogen attribute, never hand-roll.** `[ValueObject<string>(conversions: Conversions.SystemTextJson)]` on a `readonly partial struct`. Vogen generates `From`, equality, `ToString` and the JSON converter. A hand-written `readonly record struct` with its own `Equals` and a bespoke `JsonConverter` is the pattern being retired - it drifts, and the analyser cannot see it.
- **Provide `Validate` and `NormalizeInput`.** `Validate` returns `Validation.Invalid("<Type> cannot be ...")` with a message naming the type; `NormalizeInput` trims (and canonicalises case where the domain is case-insensitive, as `ToolName` and `ChannelKey` do). Normalising is what makes equality meaningful, because Vogen derives equality from the stored primitive.
- **Never expose implicit conversions to or from the primitive.** An implicit operator reintroduces exactly the silent-substitution hole the type exists to close. Callers use `.From(value)` and `.Value` explicitly. This is enforced by `DomainArchitectureTests`.
- **Validate what is structurally true, not what is momentarily true.** `WorkingDir` guarantees path *shape* (non-empty, no invalid characters, within the length ceiling) and deliberately does not promise the directory exists or is absolute - a value object cannot hold an invariant the filesystem can change underneath it. Containment and traversal safety stay with `PathUtils.ResolvePath` and `IPathValidator`.
- **Reject blanks; do not substitute a default.** If a caller omits a title, that is the caller's decision to make explicitly (see `ConversationFactory`). Defaulting inside the value object lets an empty value travel and reappear as a placeholder far from its origin.
- **Own the limit.** A max length belongs on the value object as a `public const`, and validators derive from it (`ConversationInputValidator.MaxTitleLength = ConversationTitle.MaxLength`). Restating the number in a second place is how the REST error message and the domain invariant become merely coincidentally equal.
- **Use them in non-boundary code; convert at the boundary.** Controllers, DTOs, SQLite column reads and channel wire formats legitimately carry primitives - that is what a boundary is. Convert once on the way in, and pass the typed value everywhere below. The wire representation is unchanged either way: a Vogen `string` value object serialises as a bare JSON string.
- **New value objects are pinned by `DomainArchitectureTests`** (`tests/architecture/BotNexus.Architecture.Tests/`). Add the Vogen-attribute and no-implicit-conversion assertions there when introducing one.
- **The convention is ENFORCED, not merely documented.** `PrimitiveIdParameterFenceArchitectureTests` (`tests/architecture/BotNexus.Architecture.Tests/PrimitiveIdParameterFenceArchitectureTests.cs`) fails the validation gate when a new `string agentId`, `string conversationId` or `string sessionId` **parameter** is declared in non-boundary code, and its message names the value object to use instead. That class's doc comment carries the authoritative definition of "boundary" — controllers and their request/response DTOs, SQLite column reads, channel wire formats, CLI argument binding — so read it there rather than inferring it from the exemption list. The pre-existing population is frozen in `PrimitiveIdParameterBaseline.baseline`, which is **shrink-only**: adding a violation fails, and so does leaving a count high after fixing a site. When you convert a site, lower or delete its baseline line in the same change. The residual sweep of the frozen population is tracked by #3147.

```csharp
// GOOD - the swap below is a compile error
public Task ArchiveAsync(AgentId agentId, ConversationId conversationId, CancellationToken ct);

// BAD - compiles when the arguments are transposed, fails at runtime as "conversation not found"
public Task ArchiveAsync(string agentId, string conversationId, CancellationToken ct);
```

### Cross-Platform Path Handling

**All file paths must be constructed using `Path.Combine()` and platform APIs.** BotNexus runs on Windows, Linux, and macOS — hardcoded paths break portability.

The project uses **`System.IO.Abstractions`** (`TestableIO.System.IO.Abstractions`) for filesystem operations. Production code should inject `IFileSystem` and use its path APIs (`fileSystem.Path.Combine()`, `fileSystem.Path.GetTempPath()`, etc.) rather than calling `System.IO.Path` directly. This enables testability via `MockFileSystem` and ensures consistent cross-platform behaviour.

**Rules:**
- Use `IFileSystem.Path.Combine()` in production code (or `Path.Combine()` in tests and static helpers)
- Use `Path.GetTempPath()` for temporary directories — never hardcode `/tmp/` or `C:\Temp\`
- Use `Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)` for the user home directory, with a fallback to `Environment.GetEnvironmentVariable("HOME")` on Linux/macOS
- Use `Path.DirectorySeparatorChar` or `Path.AltDirectorySeparatorChar` when separator-aware logic is needed
- In test assertions, normalise paths before comparing (e.g., `Path.GetFullPath()`) rather than asserting exact separator characters

```csharp
// GOOD — production code with IFileSystem
var configDir = _fileSystem.Path.Combine(_fileSystem.Path.GetTempPath(), "botnexus", "config");

// GOOD — test setup
var configDir = Path.Combine(Path.GetTempPath(), "botnexus-tests", Guid.NewGuid().ToString("N"));
var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
    is { Length: > 0 } home ? home : Environment.GetEnvironmentVariable("HOME") ?? "/tmp";

// BAD — breaks on Linux
var configDir = "C:\\Users\\test\\.botnexus";
var tempDir = "/tmp/botnexus-tests";
var path = workspace + "\\" + filename;
```

### Child Processes and Filesystem Walks

- **Never write a child process's stdin to completion before draining its stdout and stderr.** Start both reads first, then write; a reply that fills the pipe buffer otherwise deadlocks both processes. Bound every process exchange with a deadline plus the caller's `CancellationToken`, and kill the process tree when either fires.
- **Recursive filesystem walks prune during descent and stay lazy.** Use `WorkspaceTreeWalker` (`BotNexus.Tools.Utils`), which skips dot-directories, `node_modules`, `__pycache__` and `__pypackages__` before listing them, honours a max depth, observes cancellation, and lets callers stop at their result cap. Do not enumerate a whole tree and filter or sort it afterwards. Security validation that must see hidden and dependency trees is the deliberate exception.

### Shell Command Tests

When testing shell execution, ensure commands work on both `bash` and `pwsh`:
- Use `RuntimeInformation.IsOSPlatform()` for platform-specific test branches if unavoidable
- Prefer cross-platform commands (pwsh `Write-Output` works everywhere pwsh is installed)
- Never hardcode `cmd.exe` or `/bin/bash` paths in tests — use the ShellTool abstraction

### Value Objects Use Vogen

All domain identifiers and scalar value wrappers are generated by
[Vogen](https://stevedunn.github.io/Vogen/overview.html). New hand-rolled value-object
structs are not added — the migration of the existing primitives is in progress and the
architecture fitness functions in `tests/architecture/BotNexus.Architecture.Tests/`
structurally prevent regressions.

**Rules:**

- Define new identifiers as `[ValueObject<T>]` partial structs in `BotNexus.Domain.Primitives`.
- Provide a `Validate` partial method that returns `Validation.Invalid(...)` for bad input.
- **Do not** add implicit operators to/from the backing primitive. Callers use `.Value` and
  `.From(...)` explicitly so type boundaries stay visible. Silent string ↔ AgentId conversions
  hid real bugs in the hand-rolled era.
- Sum types (e.g. discriminated unions) stay hand-written record structs — Vogen targets
  single-value wrappers — but the inner case types are still Vogen.

See `src/domain/AGENTS.md` for the full convention and a worked example.

### Scenario Test Suite

Channel-agnostic acceptance tests for the citizen → conversation → session model live under
`tests/scenarios/`. The harness (`BotNexus.Scenarios.Harness`) and the spec project
(`BotNexus.Scenarios.Tests`) are governed by `tests/scenarios/AGENTS.md` and four
architecture fitness functions in
`tests/architecture/BotNexus.Architecture.Tests/ScenarioSuiteArchitectureTests.cs`:

- Scenario tests must not reference any `BotNexus.Extensions.Channels.*` assembly.
- The harness must not reference any channel extension either.
- `VirtualChannelAdapter` must implement `IChannelAdapter`.
- Scenario tests must drive the platform through the harness DSL, never through
  `IServiceProvider` directly.

If a future PR adds scenarios or extends the harness, read `tests/scenarios/AGENTS.md`
first — the conventions there are the answer to "how do I add a new scenario without
recreating the slop?"

### Memory Tool Naming

- The agent-facing tool for persisting notes is **`memory_save`**. Do not call it "memory store."
- `memory_save` appends daily notes to `memory/YYYY-MM-DD.md`.
- `MEMORY.md` is **read-only** during normal turns; it is written only by future consolidation/dreaming processes.
- Terms like "memory store", "index", and "SQLite" refer to internal implementation details — do not surface them in agent-facing docs or tool descriptions.

### Never Guess Time

**Never assume or calculate the current time.** Always run `Get-Date` to get the local user time. Do not convert UTC timestamps to local time manually — you will get it wrong.

### No `[Obsolete]` Attributes

**Never mark code as `[Obsolete]`.** This codebase has no external consumers — delete dead code instead of deprecating it. If a method, class, or interface is no longer needed, remove it and update all call sites in the same commit.

### No Dead Code

Remove unused methods, classes, and parameters rather than commenting them out or leaving them for "future use." If something isn't called, it shouldn't exist.

### XML Documentation on Public API

All public methods and properties must have XML doc comments (`<summary>`). Focus on **why** the member exists and the **context** a caller needs — not a restatement of what the code does.

```csharp
// GOOD — explains why and when to use it
/// <summary>
/// Resolves the agent workspace directory, creating it if this is the
/// agent's first activation. Called during session startup to ensure
/// personality files (SOUL.md, IDENTITY.md) are available before the
/// prompt pipeline runs.
/// </summary>
public string EnsureWorkspace(AgentId agentId) { ... }

// BAD — restates the code
/// <summary>
/// Gets the workspace path for the given agent ID.
/// </summary>
public string EnsureWorkspace(AgentId agentId) { ... }
```

**Rules:**
- Describe **intent and context**, not implementation details visible in the signature.
- Mention non-obvious side effects (e.g., creates directories, writes files, triggers events).
- Document when `null` is a valid return and what it means.
- For interfaces, document the **contract** — what implementers must guarantee.

### Comments on Private Members

Private methods and properties don't require XML doc comments, but **add meaningful comments when the intent isn't obvious from the code alone.** Use your judgement — if a future developer or AI agent would need to understand *why* something is done a particular way, leave a comment.

Good candidates for private-member comments:
- Non-obvious business rules or invariants
- Workarounds for platform quirks or upstream bugs
- Coordination between multiple private methods that form a pipeline
- Magic numbers, thresholds, or retry logic with specific reasoning
- Thread-safety considerations or lock ordering

```csharp
// GOOD — explains a non-obvious design choice
// Debounce config reloads to 500ms because FileSystemWatcher fires
// multiple events for a single save on some editors (VS Code, Rider).
private void OnConfigChanged(object sender, FileSystemEventArgs e) { ... }

// UNNECESSARY — the code is self-explanatory
// Increments the counter
private void IncrementCounter() { ... }
```

## Commits

Use [Conventional Commits](https://www.conventionalcommits.org/) for all commit messages.

ALWAYS commit after a related set of changes, do not wait until the end of the session.

### Rules

1. **Format:** `<type>(<scope>): <short summary>`
2. **Types:** `feat`, `fix`, `refactor`, `docs`, `test`, `chore`, `ci`, `perf`, `build`
3. **Scope:** Use the area of the codebase affected (e.g., `cli`, `gateway`, `scripts`, `domain`, `extensions`).
4. **Commit in small batches.** Each commit should be a single logical change — one new feature, one refactor, one bug fix. Do not bundle unrelated changes.
5. **Multi-line body** is encouraged for non-trivial changes. Explain *what* and *why*, not *how*.

### Examples

```
feat(cli): add serve command with gateway and probe subcommands
fix(gateway): prevent duplicate session writes on concurrent requests
refactor(scripts): delegate gateway startup to the CLI
docs(planning): archive completed provider-routing spec
test(domain): add missing edge case for session expiry
```

## Configuration authority review (#4324, #4564, #4567)

The target contract is SQLite-first: `config.sqlite` is the live configuration authority after verified cutover. `config.json` may be a legacy import, explicit export/rollback input, or marked generated projection; a generated projection is never a runtime read source. The cutover is not complete on `main` yet, so distinguish current compatibility behavior from the target contract rather than assuming the latter has shipped.

Before approving configuration-related changes, inspect the actual read/write path in **C#, executable scripts (including shell, PowerShell and Python), tests, and operator documentation**. Require ordinary startup, gateway/CLI commands, REST/Portal, agent tools and helpers to use the central home-rooted provider and canonical writer. Do not introduce a direct `config.json` read, file-existence gate, filename-shaped configuration identity, caller-selected backend switch, or JSON-first instruction merely because current fixtures or a generated projection contain the file. A `config.json` mention is not automatically a defect: migration, explicit import/export/rollback, projection generation, and isolated fixtures are legitimate when bounded and labelled. For a new configuration consumer, test SQLite-only operation with the projection absent, corrupt, and conflicting; ensure scripts and launch helpers receive the same scrutiny as C#.

The first-stage architecture ratchet scans production C# only. It is not evidence that non-C# helpers or documentation follow the authority contract. A helper script that reads the restart address straight from `config.json` is the failure shape to look for. File a concrete issue or blocking PR finding when a new leak is found; do not treat a green C# gate as clearance for other languages.

Use the BotNexus CLI/API to manage live configuration; do not hand-edit a generated JSON projection. For a source checkout the CLI is invoked with:

```shell
dotnet run --project src/gateway/BotNexus.Cli -- <command>
```
