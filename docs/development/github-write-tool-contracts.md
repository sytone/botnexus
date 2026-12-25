# Existing GitHub write-tool contracts

The existing `github_issue_comment` tool posts both issue and
pull-request conversation comments through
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
remain unchanged. Tests must run remotely; a local build is compilation only.

## Mutation check

Changing the production comment call's REST path to `graphql`, while keeping its
HTTP verb and payload, must fail both cases of
`CommentWrite_UsesPostRestCommentsEndpoint_NotGraphQL` on the recorded path, along
with `GitHubToolsTests.IssueComment_PostsToTheRestCommentEndpoint_NotGraphQl`. That
is what makes the REST-only claim enforceable for the existing writer. It is not a
live GraphQL or EMU service integration test.

## Scope boundaries

| Contract | Covered | Not covered |
| --- | --- | --- |
| Registered write tools | Existing comment tool only | `github_issue_create`, `github_issue_update`, `github_pr_create`, and `github_labels` do not exist. |
| REST comment request | Named request-seam regression | No claim about absent tools or a live EMU deployment. |
| No caller-selected credential/identity | Existing schema assertions retained; caller override behavior checked | Re-audit new tools when introduced. |
| No credential in results/errors | Existing assertions retained; comment denial cases added | No universal sanitization claim for arbitrary remote text. |
| Repository/identity-bearing access denial | Configured-label diagnostics for the existing comment writer | No verified-login claim; absent tools and unset labels are not covered by a stronger identity guarantee. |
| GraphQL mutation reddens named test | A production-route mutant fails both named REST cases | Absent tools are outside this contract. |
