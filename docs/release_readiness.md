# M01 / 0.1.0 release checklist

M01 (`M01 · Foundation`, legacy M0) is complete: all 9 foundation issues ([#6](https://github.com/Jamula/FamilyTree/issues/6), [#7](https://github.com/Jamula/FamilyTree/issues/7), [#8](https://github.com/Jamula/FamilyTree/issues/8), [#22](https://github.com/Jamula/FamilyTree/issues/22), [#23](https://github.com/Jamula/FamilyTree/issues/23), [#25](https://github.com/Jamula/FamilyTree/issues/25), [#26](https://github.com/Jamula/FamilyTree/issues/26), [#48](https://github.com/Jamula/FamilyTree/issues/48), [#88](https://github.com/Jamula/FamilyTree/issues/88)) closed by 2026-11-23 (UTC) and the native GitHub milestone closed on 2026-12-05 (UTC). Milestone issue completion does **not** mean the release gates below or the `M02 · Private Family MVP` milestone are accepted. See the [roadmap](roadmap.md).

This is a pre-release foundation artifact. `0.1.0` cannot be published until every required release gate is complete or a specific exception is approved.

- [ ] All M01 issue acceptance criteria met and evidence linked; unresolved scope is documented and approved.
- [ ] SHA-pinned required CI build/test, domain assertions and executable HTTP smoke checks pass on the release commit.
- [ ] Dependency/security/license review is done; no known exposed secrets or actual genealogy records.
- [ ] Verify SECURITY.md private vulnerability reporting is enabled/tested.
- [ ] **$0 incremental hosting costs**, no uncontrolled cloud deployments, and separate accounting for shared GitHub/development tooling. Shared engineering costs do not block M01 solely because they are nonzero.
- [ ] Version and changelog match the tag, and release notes explicitly distinguish foundations from functional MVP.
- [ ] Only synthetic test data is shipped; audit release archives.
- [ ] Release tag is annotated, points to an authorized `main` commit and is pushed with owner approval.
- [ ] Published release links and SHA256 asset hashes are checked.
- [ ] No real-data production deployment; authentication and server-side privacy gates are M02.

Product version stays **0.1.0 until the M02 private-family MVP is accepted**. No milestone/feature/patch bump occurs beforehand. See [versioning](versioning.md).
