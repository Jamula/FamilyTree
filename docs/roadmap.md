# FamilyTree roadmap

This roadmap is the canonical reference for milestone numbering, issue grouping and provisional dates. Issue numbers and acceptance criteria remain stable; native GitHub milestones `M01`–`M04` are the authoritative milestone assignments, and issue-title prefixes (such as `M02.01`) provide sub-milestone grouping without replacing those records.

## Canonical milestone identifiers

| Current identifier | Legacy identifier | Native GitHub milestone | Status |
|---|---|---|---|
| M01 | M0 | `M01 · Foundation` (#1, closed) | Complete: all 9 issues closed by 2026-11-23 (UTC); native milestone closed 2026-12-05 (UTC) |
| M02 | M1 | `M02 · Private Family MVP` (#2, open) | Current: 8 open and 14 closed (22 issues), rechecked 2026-12-22 10:31 Pacific / 18:31 UTC on `main` `5c5b23aaa17206ed41cf964d7ff3e2120d464d2d`. Open product issues: [#9](https://github.com/Jamula/FamilyTree/issues/9), [#10](https://github.com/Jamula/FamilyTree/issues/10), [#11](https://github.com/Jamula/FamilyTree/issues/11), [#12](https://github.com/Jamula/FamilyTree/issues/12), [#13](https://github.com/Jamula/FamilyTree/issues/13), [#67](https://github.com/Jamula/FamilyTree/issues/67), [#90](https://github.com/Jamula/FamilyTree/issues/90). The only other open M02 issue at this recheck is [#181](https://github.com/Jamula/FamilyTree/issues/181) (status documentation, not product acceptance). [#126](https://github.com/Jamula/FamilyTree/issues/126) closed 2026-12-14 UTC and [#151](https://github.com/Jamula/FamilyTree/issues/151) closed 2026-12-14 UTC. Owner MVP acceptance remains open |
| M03 | M2 | `M03 · Collaboration and AI` (#3, open) | Planned: 5 open issues; isolated synthetic groundwork merged, live activation blocked on M02 |
| M04 | M3 | `M04 · Expansion` (#4, open) | Planned: 1 open issue (mobile, PWA and optional sponsorship); isolated groundwork merged |
| M05 onward | — | Not created | Not yet scoped |

Use two-digit milestone IDs beginning at `M01`. Optional sub-milestones use two digits after the period, for example `M02.01`. When updating text that contains multiple legacy IDs, map each token simultaneously: M0→M01, M1→M02, M2→M03 and M3→M04. Do not cascade replacements (for example, M1 must not become M03). Closed historical evidence documents preserve their original naming and issue history.

## M01 · Foundation (complete)

All 9 `M01 · Foundation` issues were verified and closed on `main` by **2026-11-23 (UTC)** (native GitHub milestone closed **2026-12-05 UTC**):
[#6](https://github.com/Jamula/FamilyTree/issues/6) (SHA-pinned Actions CI),
[#7](https://github.com/Jamula/FamilyTree/issues/7) (OSS governance and security docs),
[#8](https://github.com/Jamula/FamilyTree/issues/8) (PRD traceability and continuous validation),
[#22](https://github.com/Jamula/FamilyTree/issues/22) (OpenTelemetry service defaults),
[#23](https://github.com/Jamula/FamilyTree/issues/23) (optional local Aspire AppHost),
[#25](https://github.com/Jamula/FamilyTree/issues/25) ($0 spending and approval guards),
[#26](https://github.com/Jamula/FamilyTree/issues/26) (default-branch rulesets),
[#48](https://github.com/Jamula/FamilyTree/issues/48) (`0.1.0` version freeze policy) and
[#88](https://github.com/Jamula/FamilyTree/issues/88) (lowercase doc filenames and link checks).

Completing M01 issues does not publish a `0.1.0` release tag or approve the M02 Private Family MVP; see [release readiness](release_readiness.md).

## M02 · Private Family MVP

Status below reflects verified GitHub issue state and `main` at `5c5b23aaa17206ed41cf964d7ff3e2120d464d2d` as of **2026-12-22 10:31 Pacific / 18:31 UTC**. Counts come from `gh issue list --milestone "M02 · Private Family MVP" --state all` at that time. The 2026-12-13 snapshot is withdrawn: [#126](https://github.com/Jamula/FamilyTree/issues/126) and [#151](https://github.com/Jamula/FamilyTree/issues/151) are closed. Issue status is not owner acceptance of the MVP. A green synthetic harness is not MVP acceptance. Product version remains **0.1.0**. The reader-facing summary is [Project status](../readme.md#project-status).

| Sub-milestone | Workstream and stable issue links | Status | Provisional target (Pacific time) | Confidence | Blocking dependencies | Change since 2026-12-06 snapshot |
|---|---|---|---|---|---|---|
| M02.01 | Identity, authentication and privacy: [#9](https://github.com/Jamula/FamilyTree/issues/9) (open), [#10](https://github.com/Jamula/FamilyTree/issues/10) (open), [#105](https://github.com/Jamula/FamilyTree/issues/105) (closed 2026-12-07 UTC), [#110](https://github.com/Jamula/FamilyTree/issues/110) (closed 2026-12-07 UTC), [#126](https://github.com/Jamula/FamilyTree/issues/126) (closed 2026-12-14 UTC) | 3 closed, 2 open. [#126](https://github.com/Jamula/FamilyTree/issues/126) closure is certificate tooling, not [#9](https://github.com/Jamula/FamilyTree/issues/9) acceptance | Dec 2026 (TBD pending live OIDC owner gate) | Low | Live Google login and the full invite/approve/revoke membership path ([#9](https://github.com/Jamula/FamilyTree/issues/9)) and remaining [#10](https://github.com/Jamula/FamilyTree/issues/10) branch/person/field/media enforcement. A Microsoft loopback callback with private access disabled is not acceptance | Since the 2026-12-13 snapshot, `#126` closed. It does not close `#9` |
| M02.02 | Genealogy, relationships and UI: [#11](https://github.com/Jamula/FamilyTree/issues/11) (open), [#12](https://github.com/Jamula/FamilyTree/issues/12) (open), [#106](https://github.com/Jamula/FamilyTree/issues/106) (closed 2026-12-06 UTC) | 1 closed, 2 open. [PR #117](https://github.com/Jamula/FamilyTree/pull/117) merged 2026-12-06 UTC and does not close `#12` | Dec 2026 (conditional on open M02.01/M02.02 acceptance) | Low | [#11](https://github.com/Jamula/FamilyTree/issues/11) and [#12](https://github.com/Jamula/FamilyTree/issues/12) acceptance, including browser/keyboard/touch UI acceptance. `#117` merge is no longer a blocker | `#117` is merged, not in flight. `#12` remains open |
| M02.03 | GEDCOM 7 exchange: [#13](https://github.com/Jamula/FamilyTree/issues/13) (open) | 1 open. Branch-scoped GEDCOM routes exist when private mode is enabled (merged #104, `PrivateApiGedcomEndpoints` on `main`). Default-off remains fail-closed `501`. `#13` is not closed | Dec 2026 (conditional on `#10` and `#12`) | Low | [#13](https://github.com/Jamula/FamilyTree/issues/13) acceptance. Synthetic route evidence is not owner acceptance | Routes are no longer described as unimplemented. `#13` remains open |
| M02.04 | Quality, recovery and coverage: [#67](https://github.com/Jamula/FamilyTree/issues/67) (open), [#109](https://github.com/Jamula/FamilyTree/issues/109) (closed 2026-12-06 UTC), [#114](https://github.com/Jamula/FamilyTree/issues/114) (closed 2026-12-06 UTC) | 2 closed, 1 open (`#67`) | Dec 2026 (`#67` still open) | Medium | [#67](https://github.com/Jamula/FamilyTree/issues/67) remains open. The recorded local snapshot below meets the numeric gate; it is not a fresh CI measurement and does not close `#67` | Withdrew the 2026-12-06 below-gate component table. CI gates are unchanged |
| M02.05 | End-to-end local MVP acceptance: [#90](https://github.com/Jamula/FamilyTree/issues/90) (open) | 1 open. Synthetic vertical-slice evidence is recorded in [m1 acceptance evidence](m1_acceptance_evidence.md). The evidence table's owner gates remain unaccepted | TBD pending those owner gates | Low | [#9](https://github.com/Jamula/FamilyTree/issues/9) live OIDC membership path, browser accessibility, exact-head security review, Aspire/recovery walkthrough, optional Windows symlink verification, and explicit owner sign-off on [#90](https://github.com/Jamula/FamilyTree/issues/90). [#126](https://github.com/Jamula/FamilyTree/issues/126) is closed and is not this gate | A green harness is not MVP acceptance. `#90` stays open |
| M02 groundwork (closed) | Local demo MCP and synthetic fixture: [#44](https://github.com/Jamula/FamilyTree/issues/44) (closed), [#45](https://github.com/Jamula/FamilyTree/issues/45) (closed) | 2 closed (2026-11-23 UTC) | Complete (2026-11-23 UTC) | High | None for these two issues (stdio synthetic-only demo; real-data MCP security gates remain M03 [#46](https://github.com/Jamula/FamilyTree/issues/46)) | Unchanged |
| M02 governance and velocity | [#118](https://github.com/Jamula/FamilyTree/issues/118) (closed 2026-12-06 UTC), [#120](https://github.com/Jamula/FamilyTree/issues/120) (closed 2026-12-06 UTC), [#128](https://github.com/Jamula/FamilyTree/issues/128) (closed 2026-12-06 UTC) | 3 closed. [PR #129](https://github.com/Jamula/FamilyTree/pull/129) merged 2026-12-06 UTC and is not in flight | Complete (2026-12-06 UTC) | High | None for these three closed issues | `#118`, `#120`, and `#128` are closed. `#129` is merged, not in flight |
| M02 | Private Family MVP parent milestone (`M02 · Private Family MVP`) | In progress: 14 closed, 8 open. Acceptance not approved | TBD pending open product issues and owner sign-off | Low | Open product issues `#9`, `#10`, `#11`, `#12`, `#13`, `#67`, `#90`. Open tracking issue `#181` only, and only while that documentation refresh is open. Owner gates below | Since the 2026-12-13 snapshot, `#126`, `#151`, and `#162` are closed. `#181` is the 2026-12-22 status refresh |

### Recorded local coverage snapshot (not a fresh CI measurement)

[M1 / M02 acceptance evidence](m1_acceptance_evidence.md) records a local `dotnet-coverage` snapshot of **98.68% lines** (15,647/15,856) and **93.76% branches** (8,945/9,540) overall, with every listed component at or above 95% lines and 90% branches. That figure is the manifest's recorded local snapshot. This documentation refresh did not remeasure CI.

CI still enforces hard gates of at least **95% measured source lines** and **90% measured source branches** overall and for every executable component (`Domain`, `Persistence`, `Api`, `Web`, `Mcp`, `ServiceDefaults`, and `SyntheticDemo`). Do not weaken those gates. The 2026-12-06 pre-merge component table is withdrawn. A recorded snapshot does not close [#67](https://github.com/Jamula/FamilyTree/issues/67) or [#90](https://github.com/Jamula/FamilyTree/issues/90).

### Owner gates still unaccepted

The authoritative list is the unaccepted table in [m1 acceptance evidence](m1_acceptance_evidence.md). None is accepted by a green synthetic harness or by closing [#126](https://github.com/Jamula/FamilyTree/issues/126):

1. **Live Google/Microsoft OIDC membership walkthrough** ([#9](https://github.com/Jamula/FamilyTree/issues/9)): Google live login and the full invite, independent approval, and revocation path are unverified. A Microsoft loopback callback with private access disabled is historical evidence, not acceptance.
2. **Authorized browser accessibility and full human walkthrough** ([#11](https://github.com/Jamula/FamilyTree/issues/11), [#90](https://github.com/Jamula/FamilyTree/issues/90)). Unaccepted.
3. **Independent exact-head security review** for the acceptance revision. Unaccepted. Synthetic tests and CodeQL are not that review.
4. **Clean Windows Aspire, local OpenTelemetry, and recovery walkthrough**. Unaccepted.
5. **Optional Windows symlink verification**: `tests/FamilyTree.RecoveryTests/verify-windows-recovery.ps1` when Developer Mode or symlink privilege is available. Optional and unaccepted.
6. **Explicit owner MVP sign-off** on [#90](https://github.com/Jamula/FamilyTree/issues/90): required before any version change above `0.1.0`. Unaccepted.

The dates above are low-confidence planning targets, not commitments. Refresh them from current GitHub issue state, CI, and acceptance evidence. Record actual finish dates only when independently verified. Do not change scope, priorities, acceptance criteria, security policy, the 95/90 targets, or CI to meet a forecast.

## Later milestones (`M03`, `M04`, `M05 onward`)

| Identifier | Scope and stable issue links | Status | Target | Confidence | Blocking dependencies | Change since previous forecast (2026-11-24) |
|---|---|---|---|---|---|---|
| M03 | `M03 · Collaboration and AI`: [#14](https://github.com/Jamula/FamilyTree/issues/14) (stories/media/gratitude/feedback), [#15](https://github.com/Jamula/FamilyTree/issues/15) (opt-in AI copilot), [#16](https://github.com/Jamula/FamilyTree/issues/16) (self-hosted & hosted alpha), [#41](https://github.com/Jamula/FamilyTree/issues/41) (local Aspire/OTel feature telemetry; coordinates with M02), [#46](https://github.com/Jamula/FamilyTree/issues/46) (MCP proposal review & remote-agent security gates; coordinates with M02) | Planned; 5 issues open (isolated synthetic groundwork merged via [PR #113](https://github.com/Jamula/FamilyTree/pull/113), [PR #116](https://github.com/Jamula/FamilyTree/pull/116), [PR #122](https://github.com/Jamula/FamilyTree/pull/122), [PR #123](https://github.com/Jamula/FamilyTree/pull/123) and [PR #125](https://github.com/Jamula/FamilyTree/pull/125)) | TBD pending M02 completion and scoped planning | Not assessed | M02 owner acceptance (`#90`), security/privacy review, GDPR/legal preflight and cost approval | Reconciled `#41` and `#46` to their single native `M03 · Collaboration and AI` milestone; isolated synthetic groundwork landed without activating live features |
| M04 | `M04 · Expansion` (PWA, mobile and optional sponsorship): [#17](https://github.com/Jamula/FamilyTree/issues/17) | Planned; 1 issue open (isolated synthetic PWA/sponsorship groundwork merged via [PR #124](https://github.com/Jamula/FamilyTree/pull/124)) | TBD pending M02 completion and M03 privacy/billing boundaries | Not assessed | M02 completion, authenticated web UI/accessibility audit and explicit owner approval before any donation or packaging activation | Isolated synthetic manifest/policy groundwork merged (`#124`); live activation remains blocked on M02/M03 |
| M05 onward | Future work | Not scoped | TBD; scope is not yet understood | Not assessed | Future planning | Unchanged |

## GitHub tracking and release policy

Native GitHub milestones (`M01 · Foundation`, `M02 · Private Family MVP`, `M03 · Collaboration and AI` and `M04 · Expansion`) are live and carry explicit Entry Criteria, Exit Criteria and What Success Looks Like definitions. Every issue (37 total: 23 closed, 14 open as of 2026-12-22 10:31 Pacific / 18:31 UTC) is assigned to **exactly one** canonical native milestone. M02 is 8 open and 14 closed. M03 remains 5 open. M04 remains 1 open. M01 remains 9 closed. The eighth open M02 issue, [#181](https://github.com/Jamula/FamilyTree/issues/181), is this status refresh and is not a product acceptance gate. Issue-title prefixes remain useful sub-milestone grouping labels (for example `M02.01`–`M02.05`) and do not override native milestone assignment.

Milestone completion does not publish or version the product. Product version remains **0.1.0 until the owner accepts the M02 Private Family MVP and separately approves a version change**, and incremental production hosting remains **$0** without explicit owner approval. See [release readiness](release_readiness.md), [versioning](versioning.md) and [requirements traceability](requirements_traceability.md).
