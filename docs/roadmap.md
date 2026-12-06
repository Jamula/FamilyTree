# FamilyTree roadmap

This roadmap is the canonical reference for milestone numbering, issue grouping and provisional dates. Issue numbers and acceptance criteria remain stable; native GitHub milestones `M01`–`M04` are the authoritative milestone assignments, and issue-title prefixes (such as `M02.01`) provide sub-milestone grouping without replacing those records.

## Canonical milestone identifiers

| Current identifier | Legacy identifier | Native GitHub milestone | Status |
|---|---|---|---|
| M01 | M0 | `M01 · Foundation` (#1, closed) | Complete: all 9 issues closed by 2026-11-23 (UTC); native milestone closed 2026-12-05 (UTC) |
| M02 | M1 | `M02 · Private Family MVP` (#2, open) | Current: 5 of 18 issues closed; 13 open; owner MVP acceptance remains open |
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

Status and forecasts below reflect verified GitHub and `main` evidence as of **2026-12-05 (Pacific time) / 2026-12-06 (UTC)** at `main` commit `5505a6c` (CI run `47594915843`, `.NET 11 build and test` passed). Issue status is not by itself owner acceptance of the MVP.

| Sub-milestone | Workstream and stable issue links | Status | Provisional target (Pacific time) | Confidence | Blocking dependencies | Change since previous forecast (2026-11-24) |
|---|---|---|---|---|---|---|
| M02.01 | Identity, authentication and privacy: [#9](https://github.com/Jamula/FamilyTree/issues/9), [#10](https://github.com/Jamula/FamilyTree/issues/10), [#105](https://github.com/Jamula/FamilyTree/issues/105), [#110](https://github.com/Jamula/FamilyTree/issues/110), [#126](https://github.com/Jamula/FamilyTree/issues/126) (B03 certificate-backed Microsoft OIDC & dev provisioning) | 5 issues open ([PR #107](https://github.com/Jamula/FamilyTree/pull/107) loopback private API and [PR #112](https://github.com/Jamula/FamilyTree/pull/112) profile claims merged; [PR #127](https://github.com/Jamula/FamilyTree/pull/127) in flight for `#126`) | Dec 2026 (TBD pending local OIDC verification) | Low | Real Google/Microsoft OIDC local verification, `#126` B03 cert provisioning, full branch/person/field/media API enforcement and independent security review | Slipped from Nov 25–26; `#107` and `#112` landed on `main`, `#126` added to M02.01 with PR `#127` in flight |
| M02.02 | Genealogy, relationships and UI: [#11](https://github.com/Jamula/FamilyTree/issues/11) (open), [#12](https://github.com/Jamula/FamilyTree/issues/12) (open), [#106](https://github.com/Jamula/FamilyTree/issues/106) (closed via [PR #108](https://github.com/Jamula/FamilyTree/pull/108)) | 1 closed, 2 open ([PR #117](https://github.com/Jamula/FamilyTree/pull/117) in flight for `#12`) | Dec 2026 (conditional on M02.01 API authz) | Low | PR `#117` merge, `#10`/`#105` authenticated API enforcement and browser/keyboard/touch UI acceptance | Slipped from Nov 25–27; `#106` closed via PR `#108` default-off web sign-in gate and PR `#117` opened for durable mutations |
| M02.03 | GEDCOM 7 exchange: [#13](https://github.com/Jamula/FamilyTree/issues/13) | 1 issue open | Dec 2026 (conditional on `#10` and `#12`) | Low | Authorized branch/field export enforcement (`#10`), durable reconciliation (`#12`) and GEDCOM 7 round-trip evidence | Slipped from Nov 26–27; synthetic GEDCOM 7 slice exists, authorized import/export round-trip remains open |
| M02.04 | Quality, recovery and coverage: [#67](https://github.com/Jamula/FamilyTree/issues/67) (open), [#109](https://github.com/Jamula/FamilyTree/issues/109) (closed via [PR #111](https://github.com/Jamula/FamilyTree/pull/111) & [PR #131](https://github.com/Jamula/FamilyTree/pull/131)), [#114](https://github.com/Jamula/FamilyTree/issues/114) (closed via [PR #115](https://github.com/Jamula/FamilyTree/pull/115)) | 2 closed, 1 open (`#67`) | Dec 2026 (pending Domain/Api/Web 95/90 branch closures) | Medium-Low | Closing remaining branch/line gaps in `Domain` (89.5% branch), `Api` (91.7%/83.6%) and `Web` (91.2%/76.5%), then flipping 95/90 gates blocking | Slipped from Nov 26–28; `#109` and `#114` closed on `main`, 4 of 7 components already meet >=95%/90% |
| M02.05 | End-to-end local MVP acceptance: [#90](https://github.com/Jamula/FamilyTree/issues/90) | 1 issue open | TBD pending M02.01–M02.04 completion | Low | Full M02.01–M02.04 acceptance, real local OIDC login, 95/90 blocking gates and explicit owner acceptance | Slipped from Nov 26–28; recovery (`#109`) and measured coverage reporting (`#114`) unblocked, end-to-end vertical slice still pending |
| M02 groundwork (closed) | Local demo MCP & synthetic fixture: [#44](https://github.com/Jamula/FamilyTree/issues/44) (closed), [#45](https://github.com/Jamula/FamilyTree/issues/45) (closed) | 2 closed (2026-11-23 UTC) | Complete (2026-11-23 UTC) | High | None (stdio synthetic-only demo; real-data MCP security gates tracked under M03 `#46`) | Newly indexed in roadmap table for complete M02 accounting |
| M02 governance & velocity | Project governance, velocity and engineering factory: [#118](https://github.com/Jamula/FamilyTree/issues/118), [#120](https://github.com/Jamula/FamilyTree/issues/120), [#128](https://github.com/Jamula/FamilyTree/issues/128) | 3 issues open ([PR #121](https://github.com/Jamula/FamilyTree/pull/121) and [PR #130](https://github.com/Jamula/FamilyTree/pull/130) merged; [PR #129](https://github.com/Jamula/FamilyTree/pull/129) in flight for `#128`) | Dec 2026 (secondary to M02 product critical path) | Medium | `#118` reconciliation review/CI, `#120` measured CI optimizations and `#128` shadow-pilot acceptance | Newly indexed in roadmap following `#115` merge; PR `#129` in flight |
| M02 | Private Family MVP parent milestone (`M02 · Private Family MVP`) | In progress (5 closed, 13 open); acceptance not approved | TBD pending M02.01–M02.05 verification and owner sign-off | Low | Real OIDC verification, M02.01–M02.03 integration, 95/90 blocking coverage (`#67`), vertical slice (`#90`) and owner approval | Slipped from Nov 26–28; `#108`, `#111`, `#115` and `#131` merged on `main` (`5505a6c`) |

### Verified `main` source-coverage snapshot (`5505a6c`)

Measured by `scripts/report-component-coverage.py` in CI run `47594915843` on `main` (`5505a6c`, excluding test and generated files):

| Component | Measured lines | Measured branches | M02 95%/90% target status |
|---|---:|---:|---|
| Overall source | 95.8% (5,893) | 86.6% (4,115) | Line target met; branch -3.4pp |
| `FamilyTree.Persistence` | 98.2% (1,920) | 92.4% (578) | Meets >=95% / >=90% |
| `FamilyTree.Mcp` | 98.5% (194) | 95.1% (102) | Meets >=95% / >=90% |
| `FamilyTree.ServiceDefaults` | 100.0% (130) | 97.2% (72) | Meets >=95% / >=90% |
| `FamilyTree.SyntheticDemo` | 100.0% (72) | 100.0% (20) | Meets >=95% / >=90% |
| `FamilyTree.Domain` | 98.4% (1,381) | 89.5% (1,985) | Line target met; branch -0.5pp |
| `FamilyTree.Api` | 91.7% (779) | 83.6% (396) | Below 95% / 90% |
| `FamilyTree.Web` | 91.2% (1,417) | 76.5% (962) | Below 95% / 90% |

The dates above are low-confidence planning targets, not commitments. Refresh them from current PR, CI, measured coverage and acceptance evidence. Record actual finish dates only when independently verified; owner approval is separate from implementation readiness. Do not change the existing scope, priorities, acceptance criteria, security policy, 95/90 targets or CI to meet a forecast.

## Later milestones (`M03`, `M04`, `M05 onward`)

| Identifier | Scope and stable issue links | Status | Target | Confidence | Blocking dependencies | Change since previous forecast (2026-11-24) |
|---|---|---|---|---|---|---|
| M03 | `M03 · Collaboration and AI`: [#14](https://github.com/Jamula/FamilyTree/issues/14) (stories/media/gratitude/feedback), [#15](https://github.com/Jamula/FamilyTree/issues/15) (opt-in AI copilot), [#16](https://github.com/Jamula/FamilyTree/issues/16) (self-hosted & hosted alpha), [#41](https://github.com/Jamula/FamilyTree/issues/41) (local Aspire/OTel feature telemetry; coordinates with M02), [#46](https://github.com/Jamula/FamilyTree/issues/46) (MCP proposal review & remote-agent security gates; coordinates with M02) | Planned; 5 issues open (isolated synthetic groundwork merged via [PR #113](https://github.com/Jamula/FamilyTree/pull/113), [PR #116](https://github.com/Jamula/FamilyTree/pull/116), [PR #122](https://github.com/Jamula/FamilyTree/pull/122), [PR #123](https://github.com/Jamula/FamilyTree/pull/123) and [PR #125](https://github.com/Jamula/FamilyTree/pull/125)) | TBD pending M02 completion and scoped planning | Not assessed | M02 owner acceptance (`#90`), security/privacy review, GDPR/legal preflight and cost approval | Reconciled `#41` and `#46` to their single native `M03 · Collaboration and AI` milestone; isolated synthetic groundwork landed without activating live features |
| M04 | `M04 · Expansion` (PWA, mobile and optional sponsorship): [#17](https://github.com/Jamula/FamilyTree/issues/17) | Planned; 1 issue open (isolated synthetic PWA/sponsorship groundwork merged via [PR #124](https://github.com/Jamula/FamilyTree/pull/124)) | TBD pending M02 completion and M03 privacy/billing boundaries | Not assessed | M02 completion, authenticated web UI/accessibility audit and explicit owner approval before any donation or packaging activation | Isolated synthetic manifest/policy groundwork merged (`#124`); live activation remains blocked on M02/M03 |
| M05 onward | Future work | Not scoped | TBD; scope is not yet understood | Not assessed | Future planning | Unchanged |

## GitHub tracking and release policy

Native GitHub milestones (`M01 · Foundation`, `M02 · Private Family MVP`, `M03 · Collaboration and AI` and `M04 · Expansion`) are live and carry explicit Entry Criteria, Exit Criteria and What Success Looks Like definitions. Every issue (33 total: 14 closed, 19 open as of 2026-12-05) is assigned to **exactly one** canonical native milestone, and every open issue carries explicit Entry Criteria, Exit Criteria and What Success Looks Like sections. Issue-title prefixes remain useful sub-milestone grouping labels (for example `M02.01`–`M02.05`) and do not override native milestone assignment.

Milestone completion does not publish or version the product. Product version remains **0.1.0 until the owner accepts the M02 Private Family MVP and separately approves a version change**, and incremental production hosting remains **$0** without explicit owner approval. See [release readiness](release_readiness.md), [versioning](versioning.md) and [requirements traceability](requirements_traceability.md).
