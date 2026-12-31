---
title: "Release v0.54.0"
description: "Release notes for BotNexus v0.54.0"
date: "2026-12-31"
---

# Release v0.54.0

> **Released:** 2026-12-31
>
> **Full diff:** [v0.53.0...v0.54.0](https://github.com/sytone/botnexus/compare/v0.53.0...v0.54.0)

## [0.54.0] - 2026-12-31

### ✨ Features

- **copilot:** Add fusion standard routing and copilot app client identity (#5244)
- **copilot:** Support ghe.com authority for named copilot instances (#5285)

### 🐛 Bug Fixes

- **portal:** Default activity to today (#5221)
- **skills:** Make skill protections opt-in (#5234)
- **copilot:** Restore turns and account model discovery (#5246)
- **tools:** Anchor plugin probe framework roots on both runtime spellings (#5262)
- **ci:** Bound extension builds and prebuild release before core tests (#5272)
- **tests:** Stabilize flaky core-tests blocking the pr queue (#5275)
- **skills:** Prevent catalog scans from stalling tool batches (#5252)
- **tools:** Bound file walks and drain git check-ignore (#5278)
- **provider:** Retry transient preparation failures (#5281)

### 📖 Documentation

- **prompts:** Bundle the agent autonomy audit (#5237)
- **git:** Allow human-directed main work for agents (#5242)
- **agents:** Define durable knowledge placement and scrub point-in-time context (#5255)
- **agents:** Define design quality and solid standards (#5294)
- **agents:** Add correctness rules, self-review and batched test guidance (#5307)

### 🔨 Refactor

- **skills:** Promote skills into core with configuration migration (#5220)
- **scripts:** Make invoke-tests the single test entry point
- **scripts:** Streamline the test entry point and organize scripts (#5258)
- **persistence:** Share sqlite store lifecycle, parallelize and dedup tests (#5264)
- **providers:** Register model catalogues through a provider contract (#5292)
- **providers:** Move runtime provider policies behind provider contracts (#5301)
- **cli:** Compose provider commands from provider-owned contributors (#5296)
- **gateway:** Compose providers and account quota through neutral contracts (#5300)
- **providers:** Move provider auth behind provider-owned contracts (#5299)
- **gateway:** Add per-operation configuration snapshot primitive (#5309)

### 🧪 Testing

- **persistence:** Run sqlite unit tests in memory and move file-backed tests to integration (#5260)
- **architecture:** Ratchet secret printing, fail-open validators and empty catches (#5310)

### 🔧 CI/Build

- Select GitHub-hosted or self-hosted runners via RUNS_ON (#5257)
- **codeql:** Skip tests, drafts and non-C# PRs in CodeQL (#5266)
- **provider:** Retire GitHub Models integration tests (#5284)

[0.54.0]: https://github.com/sytone/botnexus/compare/v0.53.0...v0.54.0

