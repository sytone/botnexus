// @ts-check
/**
 * Plans which CodeQL languages `security-codeql.yml` analyzes.
 *
 * - push / schedule / workflow_dispatch: every language, always.
 * - pull_request in draft: nothing (scanned once marked ready_for_review).
 * - other pull_request events: every language, except that `csharp` (by far the slowest
 *   leg) only runs when a C#/MSBuild input or this planner/workflow changed. When the
 *   changed files cannot be determined, `csharp` is kept: scan rather than skip.
 *
 * Run in CI as `node .github/scripts/codeql-languages.mjs`; reads GITHUB_EVENT_NAME,
 * GITHUB_EVENT_PATH and writes `scan` and `matrix` to GITHUB_OUTPUT.
 */

import { execFileSync } from "node:child_process";
import { appendFileSync, readFileSync } from "node:fs";
import { pathToFileURL } from "node:url";

export const LANGUAGES = ["actions", "csharp", "javascript-typescript", "python"];

const CSHARP_INPUT =
  /\.(cs|csproj|props|targets|sln|slnx|slnf|razor|cshtml|config)$|(^|\/)(global\.json|packages\.lock\.json|dirs\.proj)$|^\.github\/(workflows\/security-codeql\.yml|scripts\/codeql-languages(\.test)?\.mjs)$/i;

/** @param {string} path repository-relative, forward slashes */
export function isCSharpInput(path) {
  return CSHARP_INPUT.test(path);
}

/**
 * Splits `git diff -z --name-only` output. NUL-delimited output is never quoted, so
 * non-ASCII and otherwise unusual file names arrive verbatim.
 * @param {string} output
 */
export function parseNulPaths(output) {
  return output.split("\0").filter((p) => p.length > 0);
}

/**
 * @param {{ eventName: string, draft?: boolean, changedPaths?: string[] | null }} input
 *   changedPaths: files changed by the pull request, or null when unknown.
 * @returns {{ scan: boolean, languages: string[], reason: string }}
 */
export function planLanguages({ eventName, draft = false, changedPaths = null }) {
  if (eventName !== "pull_request") {
    return { scan: true, languages: [...LANGUAGES], reason: `${eventName}: all languages` };
  }
  if (draft) {
    return { scan: false, languages: [], reason: "draft pull request: not scanned until ready for review" };
  }
  if (changedPaths === null) {
    return { scan: true, languages: [...LANGUAGES], reason: "changed files unknown: all languages" };
  }
  if (changedPaths.some(isCSharpInput)) {
    return { scan: true, languages: [...LANGUAGES], reason: "C#/MSBuild inputs changed: all languages" };
  }
  return {
    scan: true,
    languages: LANGUAGES.filter((l) => l !== "csharp"),
    reason: "no C#/MSBuild inputs changed: csharp skipped",
  };
}

/** @param {string[]} languages */
export function toMatrix(languages) {
  return languages.map((language) => ({ language, "build-mode": "none" }));
}

/**
 * Files changed by the pull request: the checked-out merge commit (HEAD) against the
 * base commit. --no-renames reports both sides of a rename, so renaming Foo.cs away
 * still counts as a C# change. Returns null on any git failure.
 * @param {string} baseSha
 * @param {(args: string[]) => string} git
 */
export function changedPathsSince(baseSha, git) {
  try {
    git(["fetch", "--no-tags", "--depth=1", "origin", baseSha]);
    return parseNulPaths(git(["diff", "--no-renames", "--name-only", "-z", baseSha, "HEAD"]));
  } catch {
    return null;
  }
}

/**
 * @param {{ env: NodeJS.ProcessEnv, readEvent: (path: string) => any,
 *   git: (args: string[]) => string, write: (line: string) => void, log: (line: string) => void }} io
 */
export function main({ env, readEvent, git, write, log }) {
  const eventName = env.GITHUB_EVENT_NAME ?? "";
  const event = env.GITHUB_EVENT_PATH ? readEvent(env.GITHUB_EVENT_PATH) : {};
  const pr = event?.pull_request;
  let changedPaths = null;
  if (eventName === "pull_request" && pr && !pr.draft && pr.base?.sha) {
    changedPaths = changedPathsSince(pr.base.sha, git);
  }
  const plan = planLanguages({ eventName, draft: Boolean(pr?.draft), changedPaths });
  // An empty matrix is invalid even for a skipped job, so always emit a placeholder entry.
  const matrix = toMatrix(plan.languages.length ? plan.languages : ["actions"]);
  write(`scan=${plan.scan}`);
  write(`matrix=${JSON.stringify(matrix)}`);
  log(`${plan.reason}. Languages: ${plan.scan ? plan.languages.join(", ") : "none"}`);
  return plan;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const outputFile = process.env.GITHUB_OUTPUT;
  main({
    env: process.env,
    readEvent: (p) => JSON.parse(readFileSync(p, "utf8")),
    git: (args) => execFileSync("git", args, { encoding: "utf8", stdio: ["ignore", "pipe", "inherit"] }),
    write: (line) => (outputFile ? appendFileSync(outputFile, `${line}\n`) : console.log(line)),
    log: (line) => console.log(line),
  });
}
