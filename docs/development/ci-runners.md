# CI Runners

Where this repository's GitHub Actions jobs run, and how to switch between
GitHub-hosted and self-hosted runners.

## Switching runners

Every Linux job reads its runner from the repository variable `RUNS_ON`:

```yaml
runs-on: ${{ vars.RUNS_ON || 'ubuntu-latest' }}
```

| `RUNS_ON` value | Jobs run on |
|---|---|
| unset (default) | GitHub-hosted `ubuntu-latest` |
| `ubuntu-latest` | GitHub-hosted `ubuntu-latest` |
| `self-hosted` | the repository's self-hosted Linux runners |

Change it under **Settings → Secrets and variables → Actions → Variables**, or with
the GitHub CLI:

```bash
gh variable set RUNS_ON --body self-hosted --repo sytone/botnexus   # self-hosted
gh variable delete RUNS_ON --repo sytone/botnexus                   # back to GitHub-hosted
```

The change applies to the next queued job; no commit is needed. Deleting the
variable is the safe fallback when the self-hosted runners are offline, because a
job that targets an offline label queues until it times out.

## Jobs that always run GitHub-hosted

These jobs keep a fixed `runs-on` because the self-hosted runners do not provide
what they need:

| Workflow | Job | Reason |
|---|---|---|
| `ci-container-integration.yml` | both jobs | run `docker build` / `docker run` and probe `localhost:5000` |
| `security-secrets-deps.yml` | Secret Scanning (TruffleHog) | the TruffleHog action shells out to `docker run` |
| `security-codeql.yml` | the `swift` matrix leg | needs `macos-latest` |

## Self-hosted runner environment

The self-hosted runners are Ubuntu 24.04 containers on one shared host. Each
provides what these workflows expect from a GitHub-hosted runner: .NET 10 in a
writable `/usr/share/dotnet`, Node 20, PowerShell with Pester 5, `gh`, Python 3 and
passwordless `sudo`. Each job starts from an empty workspace. There is no Docker
daemon.

Because the runners share one host, CodeQL is given explicit `threads: 4` and
`ram: 8192` in `security-codeql.yml`; without them every concurrent matrix leg sizes
itself to the whole machine.

CodeQL is also kept off the critical path where it adds nothing:

- `tests/` is excluded from analysis (`paths-ignore` in the inline `config` of the
  `init` step). Test code is not shipped, and it is over half of the C# sources.
- A `Plan languages` job (`.github/scripts/codeql-languages.mjs`, unit-tested by
  `codeql-languages.test.mjs` in the same job) builds the analysis matrix. Draft pull
  requests are not scanned (marking one ready for review triggers the scan), and on pull
  requests the `csharp` leg only runs when C#/MSBuild inputs (`*.cs`, `*.csproj`,
  `*.props`, `*.targets`, `global.json`, ...) or the CodeQL workflow/planner change.
  Renames count on both sides, and if the changed files cannot be determined `csharp`
  runs anyway. Pushes to `main` and the weekly schedule always analyze every language.

## Security

This is a public repository and `pull_request` jobs run on whichever runner
`RUNS_ON` selects. Keep **Require approval for first-time contributors** enabled
for fork pull requests when `RUNS_ON` is `self-hosted`.
