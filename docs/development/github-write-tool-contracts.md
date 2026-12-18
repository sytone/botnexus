# Existing GitHub write-tool contracts

The `github_issue_comment` tool posts both issue and pull-request conversation comments through
`POST repos/{repository}/issues/{number}/comments`. It does not use GraphQL.

## Failure diagnostics

Tools using `GitHubToolBase.ErrorResult` return structured failure fields:
`tool`, `repository`, `identity` (when configured), `ok: false`, `status`, and `error`.
The `identity` value comes from `GitHubToolsConfig.Identity`, just as it does in the
existing comment success result. It is a **human-readable configured label**, not a
verified authenticated GitHub login, and can be unset. No identity is inferred from
a token. A 404 can mean a missing repository or inaccessible resource; this
projection preserves the status and does not claim to distinguish those causes.

This additive diagnostic also applies to read tools sharing the common projection.
It does not change credential resolution, schemas, request transport, or the
separate `github_api` escape-hatch result contract. No token, request headers, or
comment request body is added to the failure projection. The API client's existing
message projection remains unchanged; this is not general-purpose redaction of
arbitrary server messages or misconfigured labels.

## Regression coverage

`GitHubWriteToolContractTests` uses the existing `RecordingGitHubApiClient` and
`GitHubFixtures` to exercise the actual comment tool through argument preparation
and execution. `CommentWrite_UsesPostRestCommentsEndpoint_NotGraphQL` pins the HTTP
verb, complete REST path, single request, body shape, default/explicit repository,
and success identity label. Its exact path assertion rejects a `graphql` route.

`CommentWrite_AccessDenied_NamesRepositoryAndConfiguredIdentity_WithoutCredentials`
uses the real `HttpGitHubApiClient`, `CachedGitHubCredentialProvider`, and existing
`CountingTokenSource` with a transport-only handler. It covers 403 and 404, default
and explicit repositories, and distinct configured labels. It verifies credential
attachment actually occurred, exactly one request was made, no success comment is
returned, and neither the synthetic credential nor the private request body is
emitted. A synthetic credential in an unrelated raw response field also must not
be echoed. Caller-supplied identity/token arguments do not select either value.

Existing `GitHubToolSurfaceTests` schema and result/error credential assertions
remain unchanged. Select execution scope and a qualified target using
[Running tests](running-tests.md).

## Coverage boundaries

These regressions cover the existing comment writer, not other write tools or
live GraphQL or Enterprise Managed Users (EMU) service integration. Configured
identity labels do not establish an authenticated login, and the diagnostic
projection does not guarantee sanitization of arbitrary remote text.

Implementation history and validation runs are recorded in
[#2735](https://github.com/Sytone/botnexus/issues/2735).
