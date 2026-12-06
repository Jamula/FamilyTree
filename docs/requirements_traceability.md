# Requirements-to-Issues Traceability

Every P0 requirement must become an executable test before release. The following links track requirements and issue state as of 2026-12-05 (Pacific) / 2026-12-06 (UTC); merged groundwork is **not a claim of full MVP acceptance**.

See the [roadmap](roadmap.md) for canonical native GitHub milestones (`M01`–`M04`), M02 sub-milestone groupings and live evidence-backed forecasts. Stable GitHub issue links remain the source of acceptance criteria.

## M01 · Foundation (legacy M0)

| Requirement | Issue | Acceptance gestures / tests | Status |
|---|---|---|---|
| Secure CI and policy | [#6](https://github.com/Jamula/FamilyTree/issues/6) | Restore/build, pinned action SHA, required checks | Closed (2026-11-23 UTC) |
| Open-source governance | [#7](https://github.com/Jamula/FamilyTree/issues/7) | Security reporting, licensing, clean public fixtures | Closed (2026-11-23 UTC) |
| Acceptance test matrix | [#8](https://github.com/Jamula/FamilyTree/issues/8) | Browser, integration and unit test coverage matrix | Closed (2026-11-23 UTC) |
| Observability and safe instrumentation | [#22](https://github.com/Jamula/FamilyTree/issues/22) | T01–T04, no private tags or external export by default | Closed (2026-11-23 UTC) |
| Aspire local developer stack | [#23](https://github.com/Jamula/FamilyTree/issues/23) | T05, AppHost build and local startup | Closed (2026-11-23 UTC) |
| Zero-cost approval | [#25](https://github.com/Jamula/FamilyTree/issues/25) | C01, workflow guard without paid cloud resources | Closed (2026-11-23 UTC) |
| Protected auto-merge | [#26](https://github.com/Jamula/FamilyTree/issues/26) | C02, required CI + squash + review resolution | Closed (2026-11-23 UTC) |
| Version freeze policy (`0.1.0`) | [#48](https://github.com/Jamula/FamilyTree/issues/48) | `scripts/check-version-freeze.py` enforcing `0.1.0` until MVP acceptance | Closed (2026-11-23 UTC) |
| Lowercase docs and link checks | [#88](https://github.com/Jamula/FamilyTree/issues/88) | `scripts/check-doc-links.py` case-sensitive link validation | Closed (2026-11-23 UTC) |

### Executable M01 tests (legacy M0)
- T01: `TelemetryAssertions` ensures sanitized trace/meter vocabulary.
- T02: `TreeProjectionAssertions` ensures hidden nodes/edges are removed.
- T03: GEDCOM synthetic fixture smoke tests, not GEDCOM standards conformance.
- T04: `scripts/smoke-http.sh` checks health, landing page and HTTP 501 fail-closed routes.
- C01: `scripts/verify-zero-cost.py` enforces source-level action pinning and no configured deployments.
- C02: GitHub `build-test` is the required branch rule check.

## M02 · Private Family MVP (legacy M1)

| Requirement / workstream | Sub-milestone | Issue | Acceptance gestures / tests | Status |
|---|---|---|---|---|
| Identity and opt-in membership | M02.01 | [#9](https://github.com/Jamula/FamilyTree/issues/9) | U01–U06, U20, U33 | Open |
| Branch / tenant privacy | M02.01 | [#10](https://github.com/Jamula/FamilyTree/issues/10) | U04, U07, U19, U23, U26, U33 | Open |
| Default-off loopback private API composition | M02.01 | [#105](https://github.com/Jamula/FamilyTree/issues/105) | Verified OIDC + persisted private routes behind default-off gate | Open |
| Durable reviewed Person profile claims | M02.01 | [#110](https://github.com/Jamula/FamilyTree/issues/110) | Independent moderation and durable claim linkage | Open |
| Certificate-backed Microsoft OIDC & dev provisioning (B03) | M02.01 | [#126](https://github.com/Jamula/FamilyTree/issues/126) | Windows cert utility, key custody and local OIDC verification | Open |
| Person-centered tree | M02.02 | [#11](https://github.com/Jamula/FamilyTree/issues/11) | U08–U14, U31–U32 | Open |
| Unconnected persons and relationships | M02.02 | [#12](https://github.com/Jamula/FamilyTree/issues/12) | U15–U20 | Open |
| Authenticated private web tree/editing integration | M02.02 | [#106](https://github.com/Jamula/FamilyTree/issues/106) | Default-off private web sign-in gate (PR `#108`) | Closed (2026-12-06 UTC) |
| GEDCOM 7 exchange | M02.03 | [#13](https://github.com/Jamula/FamilyTree/issues/13) | U22–U23, U29 | Open |
| E2E behavior and >=95% line / >=90% branch quality gates | M02.04 | [#67](https://github.com/Jamula/FamilyTree/issues/67) | Component and overall 95/90 measured coverage + E2E verification | Open |
| Encrypted SQLite backup, restore and restart recovery | M02.04 | [#109](https://github.com/Jamula/FamilyTree/issues/109) | Encrypted online backup, isolated restore, Windows checks (PRs `#111`, `#131`) | Closed (2026-12-06 UTC) |
| Measured 95/90 CI reporting and exception-path matrix | M02.04 | [#114](https://github.com/Jamula/FamilyTree/issues/114) | Fail-closed Cobertura component reporter and compact exception tests (PR `#115`) | Closed (2026-12-06 UTC) |
| Local synthetic vertical-slice MVP acceptance | M02.05 | [#90](https://github.com/Jamula/FamilyTree/issues/90) | Complete OIDC + SQLite + tree + GEDCOM + recovery + Aspire smoke | Open |
| MCP tool gateway and safe agent discovery | M02 | [#44](https://github.com/Jamula/FamilyTree/issues/44) | Synthetic stdio handshake, bounded read tools, no approved writes | Closed (2026-11-23 UTC) |
| Fictional multi-generation demo data | M02 | [#45](https://github.com/Jamula/FamilyTree/issues/45) | 32 fictional people, deterministic IDs, all relationships valid | Closed (2026-11-23 UTC) |
| Milestone numbering and roadmap governance | M02 | [#118](https://github.com/Jamula/FamilyTree/issues/118) | Native `M01`–`M04` milestones, canonical docs, link/version/cost checks | Open |
| Parallel execution and lean PR merge gates | M02 | [#120](https://github.com/Jamula/FamilyTree/issues/120) | Lane ownership rules and verified CI/review efficiency | Open |
| Reusable event-driven delivery controller (shadow pilot) | M02 | [#128](https://github.com/Jamula/FamilyTree/issues/128) | Read-only shadow replay controller, metrics and adversarial tests | Open |

## M03 · Collaboration and AI (legacy M2) & M04 · Expansion (legacy M3)

| Requirement / workstream | Milestone | Issue | Acceptance gestures / tests | Status |
|---|---|---|---|---|
| Gratitude, media, feedback | M03 | [#14](https://github.com/Jamula/FamilyTree/issues/14) | U21, U24–U25, U28 | Open (planned) |
| Optional AI copilot | M03 | [#15](https://github.com/Jamula/FamilyTree/issues/15) | U26–U27, prompt-injection/exfiltration tests | Open (planned) |
| Self-hosted and hosted freemium | M03 | [#16](https://github.com/Jamula/FamilyTree/issues/16) | U29–U30, tenant isolation, GDPR/legal preflight | Open (planned) |
| Local Aspire and OpenTelemetry workflow evidence | M03 | [#41](https://github.com/Jamula/FamilyTree/issues/41) | Bounded privacy-safe workflow telemetry in local Aspire | Open (planned) |
| Agent proposals and real-data approval | M03 | [#46](https://github.com/Jamula/FamilyTree/issues/46) | No production access or automatic publication until M02 policies tested | Open (planned) |
| PWA / mobile / sponsorship | M04 | [#17](https://github.com/Jamula/FamilyTree/issues/17) | U31–U32, installation, offline zero-private-cache and accessibility tests | Open (planned) |

## Engineering acceptance
- Each pull request references its issue and adds tests, or documents why automated coverage is not appropriate.
- All read paths and graph traversal tests demonstrate *no existence leaks* for unauthorized people.
- Integration and E2E fixtures contain only synthetic data.
- No release with actual family records until auth, privacy and auditing gates are met.
