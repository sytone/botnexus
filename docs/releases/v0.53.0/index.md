---
title: "Release v0.53.0"
description: "Release notes for BotNexus v0.53.0"
date: "2026-12-10"
---

# Release v0.53.0

> **Released:** 2026-12-10
>
> **Full diff:** [v0.52.0...v0.53.0](https://github.com/sytone/botnexus/compare/v0.52.0...v0.53.0)

## [0.53.0] - 2026-12-10

### ✨ Features

- **#5088:** Project live tool execution capacity (#5112)
- **plugins:** Persist marketplace source registrations (#5080)
- **agents:** Persist fenced peer delivery evidence (#5081)
- **satellites:** Add Windows tray client with secure tunnel auth (#4846)
- **skills:** Allow trusted symlinked skill roots (#5158)
- **agents:** Unify versioned prompt sections and safe refresh

### 🐛 Bug Fixes

- **agents:** Run heartbeats independently of active conversations (#5097)
- **#5120:** Synchronize dns resolver task publication (#5122)
- **#5092:** Store tool payloads once and bulk-clean history (#5115)
- **#5104:** Isolate generated guide assets by configuration (#5109)
- **#5094:** Recover interrupted remote validation receipts (#5110)
- **agents:** Recover abandoned provider probes and queued calls (#5105)
- **#4952:** Preserve agent configuration on quick model save (#5102)
- **tools:** Preserve windows runtime environment essentials (#5083)
- **#4827:** Keep polling delays within one deadline sample (#5126)
- **#4566:** Clean linked legacy tool payloads (#5138)
- **#4922:** Report queued processing failures safely (#5136)
- **#4934:** Defer bundled agents until prerequisites exist (#5099)
- **#4193:** Honor foundry-owned provider health (#5106)
- **agents:** Retain interrupted peer exchange evidence (#5078)
- **portal:** Show durable tool-result budget notices (#5084)
- **#4540:** Address nested extension configuration (#5103)
- **#5055:** Verify update identity and expose build failures (#5100)
- **#4117:** Surface and reconcile configuration drift (#5107)
- **#5140:** Separate approved runner releases from candidates (#5149)
- **plugins:** Load skills while keeping unsupported components inactive (#5152)
- **gateway:** Bound compaction tails and restore evicted file reads
- **ci:** Prevent full test watcher exhaustion (#5192)
- **cron:** Bound job session cleanup to owned ids (#5190)
- **gateway:** Clarify provider messaging routing boundaries (#5194)
- **gateway:** Await durable results before compaction (#5199)
- **prompts:** Expose instruction file identity as an extension
- **prompts:** Omit empty snapshots and preserve fresh formatting
- **context:** Reference the existing datetime tool
- **context:** Preserve instruction content and migrate regression fixtures
- **gateway:** Preserve cold-resumed tool evidence (#5201)
- **gateway:** Recover ambiguous retained tool evidence (#5208)
- **gateway:** Remove static model fallbacks and pin validation package (#5218)

### 📖 Documentation

- **prompts:** Add blameless agent session rca template (#5143)
- **tooling:** Commit development candidates before validation (#5157)
- **context:** Explain generation and refresh boundaries (#5214)

### ⚡ Performance

- **portal:** Bound activity to the last 24 hours (#5086)

### 🔨 Refactor

- **gateway:** Remove provider types from gateway contracts (#5082)
- **context:** Discover self-contained system context sections
- **context:** Migrate owned context fields with legacy boundary aliases

### 🧪 Testing

- **gateway:** Cover persisted canvas reconnect hydration (#5031)
- **#2092:** Cover concurrent service bus event projection (#5108)
- **sessions:** Bound candidate query temporary logical footprint (#5119)
- **config:** Supply registry for deferred agent recovery (#5148)

[0.53.0]: https://github.com/sytone/botnexus/compare/v0.52.0...v0.53.0

