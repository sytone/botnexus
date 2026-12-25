// @ts-check
/**
 * Unit tests for the CodeQL language planner.
 * Run with:  node --test .github/scripts/codeql-languages.test.mjs
 *
 * The planner decides whether security scans run, so the path matching, the event
 * handling and the fail-safe on git errors are covered explicitly.
 */

import { test } from "node:test";
import assert from "node:assert/strict";
import {
  LANGUAGES,
  changedPathsSince,
  isCSharpInput,
  main,
  parseNulPaths,
  planLanguages,
} from "./codeql-languages.mjs";

const WITHOUT_CSHARP = ["actions", "javascript-typescript", "python"];

test("C#/MSBuild inputs are recognised", () => {
  for (const p of [
    "src/gateway/Foo.cs",
    "src/gateway/BotNexus.Gateway.csproj",
    "Directory.Build.props",
    "tests/Directory.Build.targets",
    "BotNexus.slnx",
    "src/portal/Pages/Index.razor",
    "src/web/Views/Home.cshtml",
    "nuget.config",
    "global.json",
    "src/x/packages.lock.json",
    "dirs.proj",
    "SRC/UPPER.CS",
    "src/Café/Résumé.cs",
    ".github/workflows/security-codeql.yml",
    ".github/scripts/codeql-languages.mjs",
    ".github/scripts/codeql-languages.test.mjs",
  ]) {
    assert.ok(isCSharpInput(p), p);
  }
});

test("non-C# files are not C# inputs", () => {
  for (const p of [
    "docs/index.md",
    "src/web/app.js",
    "scripts/tool.py",
    "src/x/appsettings.json",
    "README.cs.md",
    "Foo.cs.txt",
    ".github/workflows/ci-build-test.yml",
    "global.json.bak",
  ]) {
    assert.ok(!isCSharpInput(p), p);
  }
});

test("NUL-delimited diff output is split verbatim", () => {
  assert.deepEqual(parseNulPaths("a.cs\0src/Café.cs\0with space.md\0"), ["a.cs", "src/Café.cs", "with space.md"]);
  assert.deepEqual(parseNulPaths(""), []);
});

test("push, schedule and dispatch always analyze every language", () => {
  for (const eventName of ["push", "schedule", "workflow_dispatch"]) {
    const plan = planLanguages({ eventName, changedPaths: [] });
    assert.equal(plan.scan, true);
    assert.deepEqual(plan.languages, LANGUAGES);
  }
});

test("draft pull requests are not scanned", () => {
  const plan = planLanguages({ eventName: "pull_request", draft: true, changedPaths: ["src/Foo.cs"] });
  assert.equal(plan.scan, false);
  assert.deepEqual(plan.languages, []);
});

test("ready pull requests scan csharp only when C# inputs changed", () => {
  assert.deepEqual(
    planLanguages({ eventName: "pull_request", changedPaths: ["docs/a.md", "src/web/app.js"] }).languages,
    WITHOUT_CSHARP,
  );
  assert.deepEqual(planLanguages({ eventName: "pull_request", changedPaths: [] }).languages, WITHOUT_CSHARP);
  assert.deepEqual(
    planLanguages({ eventName: "pull_request", changedPaths: ["docs/a.md", "Directory.Build.props"] }).languages,
    LANGUAGES,
  );
});

test("unknown changed files keep csharp", () => {
  assert.deepEqual(planLanguages({ eventName: "pull_request", changedPaths: null }).languages, LANGUAGES);
});

test("git diff is requested without rename detection and NUL-delimited", () => {
  /** @type {string[][]} */
  const calls = [];
  const paths = changedPathsSince("abc123", (args) => {
    calls.push(args);
    return args[0] === "diff" ? "src/Foo.cs\0src/Foo.txt\0" : "";
  });
  assert.deepEqual(paths, ["src/Foo.cs", "src/Foo.txt"]);
  const diff = calls.find((c) => c[0] === "diff");
  assert.ok(diff?.includes("--no-renames"));
  assert.ok(diff?.includes("-z"));
  assert.deepEqual(diff?.slice(-2), ["abc123", "HEAD"]);
});

test("a git failure yields unknown paths", () => {
  const paths = changedPathsSince("abc123", () => {
    throw new Error("fatal: couldn't find remote ref");
  });
  assert.equal(paths, null);
});

/** @param {string} eventName @param {any} event @param {(args: string[]) => string} git */
function runMain(eventName, event, git) {
  /** @type {string[]} */
  const out = [];
  main({
    env: { GITHUB_EVENT_NAME: eventName, GITHUB_EVENT_PATH: "/event.json" },
    readEvent: () => event,
    git,
    write: (l) => out.push(l),
    log: () => {},
  });
  const get = (k) => out.find((l) => l.startsWith(`${k}=`))?.slice(k.length + 1);
  return { scan: get("scan"), matrix: JSON.parse(get("matrix") ?? "null") };
}

const noGit = () => {
  throw new Error("git must not be called");
};

test("main: push emits the full matrix without touching git", () => {
  const r = runMain("push", {}, noGit);
  assert.equal(r.scan, "true");
  assert.deepEqual(r.matrix.map((m) => m.language), LANGUAGES);
  assert.ok(r.matrix.every((m) => m["build-mode"] === "none"));
});

test("main: draft emits scan=false and a non-empty placeholder matrix", () => {
  const r = runMain("pull_request", { pull_request: { draft: true, base: { sha: "b" } } }, noGit);
  assert.equal(r.scan, "false");
  assert.ok(r.matrix.length > 0);
});

test("main: renaming a .cs file away keeps csharp", () => {
  const git = (args) => (args[0] === "diff" ? "src/Foo.cs\0src/Foo.txt\0" : "");
  const r = runMain("pull_request", { pull_request: { draft: false, base: { sha: "b" } } }, git);
  assert.deepEqual(r.matrix.map((m) => m.language), LANGUAGES);
});

test("main: docs-only pull request skips csharp", () => {
  const git = (args) => (args[0] === "diff" ? "docs/a.md\0" : "");
  const r = runMain("pull_request", { pull_request: { draft: false, base: { sha: "b" } } }, git);
  assert.equal(r.scan, "true");
  assert.deepEqual(r.matrix.map((m) => m.language), WITHOUT_CSHARP);
});

test("main: diff failure keeps csharp", () => {
  const git = () => {
    throw new Error("boom");
  };
  const r = runMain("pull_request", { pull_request: { draft: false, base: { sha: "b" } } }, git);
  assert.deepEqual(r.matrix.map((m) => m.language), LANGUAGES);
});
