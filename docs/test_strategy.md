# Test strategy and release quality gates

## Current measured source coverage

CI instruments the real .NET 11 test processes (`FamilyTree.Tests`,
`FamilyTree.DevCert.Tests`, and `FamilyTree.DevGoogle.Tests`) using
`dotnet-coverage` Cobertura output merged into `coverage.cobertura.xml`.
The root **instrumented** coverage reported by `scripts/report-coverage.py`
reads the Cobertura root percentages (which include test assemblies, where
passing assertion failure branches are never executed) and enforces a hard
**>=95% overall and Domain line coverage** gate. The separately calculated
**source-only** coverage in `scripts/report-component-coverage.py` excludes
test and generated files and enforces **required hard CI gates** (no
`continue-on-error`) of at least **95% measured source lines and 90%
measured source branches overall and for each** of the executable
components: `FamilyTree.Domain`, `FamilyTree.Persistence`, `FamilyTree.Api`,
`FamilyTree.Web`, `FamilyTree.Mcp`, `FamilyTree.ServiceDefaults`,
`FamilyTree.SyntheticDemo`, and `FamilyTree.Recovery`. The recovery gate is
enforced by the reporter even when the workflow command does not repeat it. Missing, malformed, partial, or unmeasured
coverage fails closed rather than counting as covered. A component with no
branches requires an explicit allowlist justification and measured source
lines; it is never counted as 100%.

### Baseline-vs-final source coverage and runtime deltas (`#114`)

The baseline below is preserved from the `#114`/`#115` coverage-reporting
rollout (local .NET 11 `dotnet-coverage` Cobertura observations excluding
test and generated files), compared against the verified `main` CI run
`47603237270` (`e8c7807`) on `ubuntu-latest` once all seven executable
components cleared the M02 95%/90% thresholds:

| Scope | `#114`/`#115` baseline lines | `#114`/`#115` baseline branches | Verified `main` (`e8c7807`) lines | Verified `main` (`e8c7807`) branches | Hard gate (`>=95%` / `>=90%`) |
|---|---:|---:|---:|---:|---|
| Overall source | 96.9% (3,055/3,152) | 81.7% (2,038/2,494) | 98.5% (14,476 lines) | 93.6% (9,196 conditions) | Pass (+1.6pp lines / +11.9pp branches) |
| `FamilyTree.Domain` | 96.3% (1,052/1,092) | 77.3% (1,244/1,609) | 99.4% (4,509 lines) | 93.5% (4,438 conditions) | Pass (+3.1pp / +16.2pp) |
| `FamilyTree.Persistence` | 97.6% (973/997) | 83.8% (258/308) | 98.5% (4,575 lines) | 91.3% (1,554 conditions) | Pass (+0.9pp / +7.5pp) |
| `FamilyTree.Api` | 96.9% (277/286) | 93.7% (148/158) | 95.8% (1,277 lines) | 91.5% (494 conditions) | Pass (-1.1pp / -2.2pp; scope expanded 4.5x) |
| `FamilyTree.Web` | 96.8% (479/495) | 88.6% (242/273) | 97.6% (2,575 lines) | 94.5% (1,749 conditions) | Pass (+0.8pp / +5.9pp) |
| `FamilyTree.Mcp` | 97.7% (86/88) | 100.0% (58/58) | 98.9% (1,022 lines) | 96.3% (644 conditions) | Pass (+1.2pp / -3.7pp; scope expanded 11.6x) |
| `FamilyTree.ServiceDefaults` | 95.1% (116/122) | 100.0% (68/68) | 100.0% (446 lines) | 98.7% (297 conditions) | Pass (+4.9pp / -1.3pp; scope expanded 3.7x) |
| `FamilyTree.SyntheticDemo` | 100.0% (72/72) | 100.0% (20/20) | 100.0% (72 lines) | 100.0% (20 conditions) | Pass (0.0pp / 0.0pp) |

On the same `main` CI run (`47603237270`), `scripts/report-coverage.py`
reported `97.8%` instrumented assembly lines, `99.3%` `FamilyTree.Domain`
lines (`4,591` observations), and `82.7%` unfiltered Cobertura root
branches (lower than the `93.6%` source-only branch rate because the raw
Cobertura root includes test assemblies whose passing assertion failure
branches never execute). The collector emits real per-line Cobertura
condition counts, including `True`/`False` branch flags. Every new PR and
`main` push must pass both hard coverage gates without `continue-on-error`.
**These are measured test observations, not a claim that all user features
work.**

The compact exception-path matrix prioritizes validation, authentication
failure, privacy denial, malformed input, corruption, concurrency/rollback,
cancellation, recovery, telemetry and dependency failures. It asserts
outcomes, reuses synthetic fixtures, and reports scenario count and runtime.
During the `#114`/`#115` rollout, the original matrix added 7 scenarios,
followed by 195 synthetic scenarios (and 11 corrected preview rejection
assertions) plus three outcome-asserting groups for branch-scoped
authorization, malformed/empty tree centers and missing identity-key
metadata, bringing local instrumented Release runtime from 12.76s to 11.03s
(and `3,064/3,152` lines / `2,216/2,494` branches at `#115` merge). On
`ubuntu-latest` CI run `47603237270` (`e8c7807`), following Release binary
reuse (`#138`) and full M02/M03 component test expansion (`14,476` measured
source lines and `9,196` branch conditions), the merged instrumented
coverage step (`FamilyTree.Tests`, `FamilyTree.DevCert.Tests`, and
`FamilyTree.DevGoogle.Tests`) completed in **29s** inside a **96s**
`build-test` job, and consolidating the four transition/staged reporting
steps into two blocking hard gates removes redundant XML parses and
duplicate step-summary tables while preserving fail-closed behavior.
See [roadmap.md](roadmap.md) for the milestone tracking overview.

## Existing executable test categories

- Domain and workflow unit assertions: relationship semantics, family and
  branch filtering, field/edge privacy, GEDCOM subset limitations, duplicate
  and malformed inputs, review state transitions, undo and safe audit.
- API loopback integration: actual Kestrel application composition, anonymous
  session 401, default-off providers, forged identity headers, private
  read/write 501 and response body equality for denied/unknown IDs.
- SQLite integration: isolated synthetic databases, reopening and competing
  invitation acceptance through independent connections, pending-member denial,
  independent approval, rollback, audit and durable revocation. This exercises
  the persistence component directly, not authenticated HTTP or process restart.
- Web integration: fictional workbench GET/POST/antiforgery, malformed forms,
  approved/rejected transitions, stale versions, undo and localhost-only access.
- MCP: official stdio handshake, synthetic tool validation, bounded draft
  queue concurrency/overflow and host transport registration without starting
  a listener during unit tests.
- Telemetry: default-off exporter, invalid endpoint/config/enum handling,
  metric label privacy and failure/cancellation outcomes.
- Coverage reporter parser: missing or corrupted XML, duplicate source
  lines, independent branches, missing assemblies and hard-fail thresholds.

## Not yet complete (cannot claim M02 release readiness)

Real Google/Microsoft sign-in against registered providers, persistent
membership-to-principal mapping and revocation, fully authenticated
tenant/branch/person/field/media endpoints, durable reviewed genealogy
mutations, actual family tree, complete GEDCOM 7 and 5.5.1 interoperability,
mobile gestures and private data migration remain missing or incomplete.
Tests above are mostly synthetic and cannot substitute for those end-to-end
acceptance tests. Private family APIs stay fail-closed until the independent
security gates have passed. Product version remains 0.1.0.

Run the cross-platform executable assertions with
`dotnet run --project tests/FamilyTree.Tests/FamilyTree.Tests.csproj --configuration Release`.
The private MVP acceptance scenarios in [issue #90](https://github.com/Jamula/FamilyTree/issues/90)
remain unaccepted; a passing component or fail-closed boundary test is not a
passing login, browser, editing, import/export, or restart E2E scenario.
