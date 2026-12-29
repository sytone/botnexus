# Agent Guidelines — Architecture Tests

These tests are fitness functions over the whole repository. Many are ratchets: a shrink-only
baseline freezes the existing violations, a new violation fails, and a fix must lower the baseline
in the same change.

## Quality ratchets for recurring review defects

The ratchets in `BotNexus.Architecture.Tests/QualityRatchets/` enforce the
[Correctness and Security Rules](../../AGENTS.md#correctness-and-security-rules) that code review
otherwise catches by hand. Run them before you push a change to production C# under `src/`:

| Ratchet | Rule | Baseline |
| --- | --- | --- |
| `SecretPrintingRatchetArchitectureTests` | A record with a secret-named `string` member must not use the compiler-generated `ToString`; a JSON-serialised type must mark such a member `[JsonIgnore]`. | `SecretPrintingBaseline.baseline`, `SecretSerialisationBaseline.baseline` (each entry states its reason) |
| `FailOpenValidatorRatchetArchitectureTests` | A public or internal method or constructor must not take a `*Validator`, `*Policy`, `*Guard` or `IValidateOptions<T>` as an optional `= null` parameter. Tuning policies (`*RetryPolicy`, `*CompletionPolicy`, `*DecayPolicy` and similar) are exempt. | `FailOpenOptionalValidatorBaseline.baseline` |
| `SwallowedExceptionRatchetArchitectureTests` | No `catch { }`, `catch (Exception) { }`, or catch-all whose only statement returns a default, continues or breaks. | `SwallowedExceptionBaseline.baseline` |

Check one ratchet locally:

```shell
dotnet test tests/architecture/BotNexus.Architecture.Tests --filter "FullyQualifiedName~<ClassName>"
```

This is a quick local check. Validation for a pull request still follows
[Running tests](../../docs/development/running-tests.md).

Every failure message states the rule, why it matters and how to fix it. Fix the code rather than
editing a baseline upward. When your change removes a violation, lower or delete its baseline
entry in the same change, or the stale-entry test fails.
