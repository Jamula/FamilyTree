# M1 / M02 local acceptance evidence manifest

This manifest tracks executable acceptance evidence for #90 (coordinating #9, #10, #11, #12, #13, #41, #67, #105, #106, #109, #110, #114, and #126). The harness is synthetic-only, starts the actual `FamilyTree.Api` binary in isolated local child processes, and verifies both the default-off fail-closed baseline and the opt-in local private-mode vertical slice. **A green synthetic harness or CI run is not owner MVP sign-off; product version remains `0.1.0` until explicit owner approval.**

## Revision and issue checkpoint

On 2026-12-22 UTC, `main` was [`95a28b27373772a0867fe62c700703ca78fd8b0d`](https://github.com/Jamula/FamilyTree/commit/95a28b27373772a0867fe62c700703ca78fd8b0d), containing merged PRs #164 through #172. On that exact revision, [build-test](https://github.com/Jamula/FamilyTree/actions/runs/50979365993) and [CodeQL](https://github.com/Jamula/FamilyTree/actions/runs/50979363887) succeeded. These results do not establish an independent security approval or a live-provider walkthrough, and the optional vertical-slice harness was not rerun for this checkpoint.

[The #67 CI-log evidence](https://github.com/Jamula/FamilyTree/issues/67#issuecomment-7940994456) reports 98.5% source lines and 93.5% source branches overall on that revision; all seven configured components cleared their 95/90 gates. The raw report was not retained, and these figures do not cover every project or establish owner acceptance.

#90, #9 and #10 remain open; #90 was reopened after a documentation merge closed it inadvertently. #126 is closed, but its closure is not acceptance of #9 or #90. Its [recorded Microsoft callback](https://github.com/Jamula/FamilyTree/issues/126#issuecomment-7690855507) used the certificate-backed organizational-tenant flow with private access disabled; it is historical evidence, not proof of Google login or the full private-family workflow on this revision.

The table below retains historical synthetic evidence introduced with #148, not a fresh run on the checkpoint revision. The vertical-slice harness **mints protected synthetic session tickets from its isolated keyring**; it does not exercise a live OIDC provider and therefore cannot satisfy the no-synthetic-auth-shortcut owner acceptance criterion. PR #167 added focused synthetic membership lifecycle evidence, while #172 added fictional, private-mode-disabled browser coverage; neither constitutes a live authenticated browser walkthrough.

## Reproduce locally

Requirements: .NET 11 SDK, Git, and a local terminal. No paid services, production credentials, private records, or real family databases are required.

From the repository root on Windows PowerShell:

```powershell
dotnet --version
dotnet restore FamilyTree.slnx
dotnet build FamilyTree.slnx --configuration Release --no-restore
dotnet build tests/FamilyTree.AcceptanceHarness/FamilyTree.AcceptanceHarness.csproj --configuration Release
# Default-off fail-closed hostile-environment baseline (also run in CI):
dotnet tests/FamilyTree.AcceptanceHarness/bin/Release/net11.0/FamilyTree.AcceptanceHarness.dll --baseline
# Complete isolated synthetic real-process M02 vertical-slice E2E (6 pillars across 4 process restarts):
dotnet tests/FamilyTree.AcceptanceHarness/bin/Release/net11.0/FamilyTree.AcceptanceHarness.dll --vertical-slice
# Or run both together:
dotnet tests/FamilyTree.AcceptanceHarness/bin/Release/net11.0/FamilyTree.AcceptanceHarness.dll --all
```

On Linux or macOS, run the same `dotnet` commands from the repository root.

- **`--baseline` (default when invoked with no arguments)**: clears inherited `FAMILYTREE_*`, `OTEL_*`, Kestrel, listener, and content-root settings across host-prefixed and case-insensitive aliases; runs an isolated Production child process with OTLP forced off; verifies `/health`, `/api/v1/capabilities` (`publicFamilyRecords: false`, `privateApi: false`, empty `gedcomCapabilities`), disabled OIDC, anonymous/forged session denials (`401`), and uniform empty `501` (`no-store`, `nosniff`) across reserved private paths and writes.
- **`--vertical-slice`**: runs four real isolated `FamilyTree.Api` HTTPS loopback child processes with an ephemeral synthetic 3072-bit RSA Data Protection certificate, separate 256-bit encryption/identity/backup keys, strict user-only ACLs, and genuine ASP.NET Core DataProtection-protected `__Host-FamilyTreeSession` tickets (no auth bypass inside `FamilyTree.Api`). It verifies all six synthetic vertical-slice pillars end-to-end across process restarts and an isolated encrypted backup/restore cycle.

## Evidence status

| Acceptance area | Status | Evidence / limitation |
| --- | --- | --- |
| Actual API process and HTTP/HTTPS loopback startup | Verified locally and in CI | `tests/FamilyTree.AcceptanceHarness/Program.cs` (`--baseline`) and `VerticalSliceE2ERunner.cs` (`--vertical-slice`). |
| Child-process telemetry isolation & bounded workflow telemetry | Verified locally and in CI | Hostile inherited OTLP baseline passes; `PrivateApiGedcomAndTreeParamsAssertions.cs` verifies `familytree.authorization.decisions`, `familytree.workflow.operations`, `familytree.gedcom.validations`, and `familytree.moderation.decisions` emit zero names, IDs, filenames, or GEDCOM lines. |
| Anonymous, malformed, forged, expired, and revoked session denial | Verified locally (synthetic keyring) and in CI | `/auth/session` returns `401` for anonymous, forged, and expired tickets; revoked member loses private API access immediately and across process restarts. Live Google/Microsoft IdP login remains **Owner action required** below. |
| Default-off fail-closed private boundary | Verified locally and in CI | Reserved private paths, GEDCOM routes, visibility routes, and writes return uniform empty `501` (`no-store`, `nosniff`) when private mode is disabled or accessed over plain HTTP. |
| Owner bootstrap, invitation issue/accept, replay denial, independent approval, and durable revocation | Verified locally (real process E2E Pillar 1) | `VerticalSliceE2ERunner.cs` verifies bootstrap, single-use invite accept, replay denial (`404`), admin approval, immediate revocation, and post-restart revocation enforcement. |
| Unjoined people, multi-type genealogical & social links, diff review, independent moderation, self-approval denial, and durable undo | Verified locally (real process E2E Pillar 2) | `VerticalSliceE2ERunner.cs` verifies unjoined people, 17-node parent chain, spouse/sibling/friend/mentor links, diff inspection, independent approve/reject, self-approval denial (`404`), and durable undo across process restart. |
| Person-centered authorized tree (depths 0/4/8, spouse/sibling/social toggles, recenter/reload, unknown-vs-forbidden equivalence, zero hidden leaks) | Verified locally (real process E2E Pillar 3) & in-process tests | `PrivateApiComposition.cs` parses `above`/`below` (`0..8`, defaults `4/4`) and `spouses`/`siblings`/`social` (`social` default `false`) into `PrivateTreeReadService`; verified across depths 0/4/8, toggles, recenter, hidden record omission, and identical empty `404` for forbidden/unknown/cross-family IDs. |
| GEDCOM 7/5.5.1 synthetic import preview, reconciliation, independent moderation, and authorized export + versioned sidecar | Verified locally (real process E2E Pillar 4) & in-process tests | `PrivateApiGedcomEndpoints.cs` and `SqlitePrivateSnapshotReader.cs` wire single-transaction preview, conflict-resolved staging, independent moderation review/approve/reject, and branch-scoped authorized GEDCOM 7.0 + `familytree.gedcom-sidecar.v1` export across both scoped and non-scoped families, preserving non-birth pedigrees (`ADOPTED`/`FOSTER`) and omitting hidden people, hidden links, cross-branch links, ungranted dates, notes, and media; advertised in `/api/v1/capabilities` only over HTTPS loopback when enabled. |
| Encrypted SQLite backup, isolated restore, schema allowlist validation, and fresh process startup | Verified locally (real process E2E Pillar 5) & `FamilyTree.RecoveryTests` | `SqliteRecovery.cs` structurally validates core and optional `#112`/`#117`/`#135`/`#141` tables/indexes/triggers while rejecting unexpected arbitrary tables, views, triggers, indexes, or incomplete groups; live full-schema DB backed up, verified plaintext-free, restored to an isolated directory, and verified by a fresh `FamilyTree.Api` child process. |
| Negative privacy & security matrix | Verified locally (real process E2E Pillar 6) & in-process tests | Anonymous/forged/expired/revoked sessions, missing CSRF, mismatched `Origin`, replayed invites, cross-family reads/writes, `no-store`/`nosniff` headers, malformed GEDCOM (`422` static errors with zero input echo for active members; empty `404` for outsiders), and invalid tree query params (`404`). |
| Local measured source coverage (`>=95%` lines / `>=90%` branches overall and per component) | Exact-head CI-log evidence; #67 remains open | The [#67 report](https://github.com/Jamula/FamilyTree/issues/67#issuecomment-7940994456) records **98.5% lines / 93.5% branches** for the checkpoint revision, with all seven configured components passing. Raw report not retained. The older local snapshot below is a separate measurement, not exact-head evidence. |
| Live Google/Microsoft OIDC interactive browser sign-in walkthrough | **Unaccepted** | Microsoft callback/session evidence is recorded in [#9](https://github.com/Jamula/FamilyTree/issues/9#issuecomment-7690817342) with private mode disabled; live Google login and the full authenticated membership/revocation workflow remain unverified. #9 requires both provider callbacks. Owner-provisioned local credentials must stay outside the repository. |
| Authorized browser accessibility and full human walkthrough | **Unaccepted** | #172 covers fictional browser scenarios with private mode disabled, not authenticated private-tree keyboard, touch and screen-reader evidence or the full owner walkthrough (#11, #90). |
| Independent exact-head security review | **Unaccepted** | A formal independent `APPROVED` review and resolution of findings for the acceptance revision have not been established here; synthetic tests and CodeQL are not substitutes (#9, #10, #90). |
| Clean Windows Aspire / local OTel / recovery walkthrough | **Unaccepted** | The historical API process and backup tests are not proof that the complete Windows AppHost, local telemetry, browser/API smoke and recovery walkthrough has been independently reproduced on the acceptance revision. |
| Windows symlink privilege verification (`verify-windows-recovery.ps1`) | **Owner action required (Optional / Unaccepted)** | Local non-elevated Windows runs skip OS symlink creation (`0x80070522`); owner may optionally run `tests/FamilyTree.RecoveryTests/verify-windows-recovery.ps1` with Windows Developer Mode or symlink privilege enabled. |
| Explicit owner MVP sign-off and version freeze | **Owner action required (Unaccepted)** | Product version remains strictly `0.1.0` until explicit owner sign-off after reproducing the live local walkthrough. |

## Measured local component coverage snapshot

Historical report recorded in the manifest by merge `994d5a31fc0d83dd6dc8f028dcdefcd52059d61c`; its exact tested source revision is not identified in the manifest. Collected locally on Windows (.NET `11.0.100`, Release configuration) via `dotnet-coverage` merging `FamilyTree.Tests`, `FamilyTree.DevCert.Tests`, and `FamilyTree.DevGoogle.Tests` (excluding `tests/` and `obj/` generated sources). These are not fresh measurements of the checkpoint revision:

| Component | Measured Lines | Line % | Measured Branches | Branch % | M02 Gate (`>=95%` / `>=90%`) |
| --- | ---: | ---: | ---: | ---: | --- |
| `FamilyTree.Domain` | 4,482 / 4,509 | 99.40% | 4,137 / 4,418 | 93.64% | Pass |
| `FamilyTree.Persistence` | 5,414 / 5,489 | 98.63% | 1,640 / 1,788 | 91.72% | Pass |
| `FamilyTree.Api` | 1,709 / 1,743 | 98.05% | 585 / 628 | 93.15% | Pass |
| `FamilyTree.Web` | 2,513 / 2,575 | 97.59% | 1,650 / 1,745 | 94.56% | Pass |
| `FamilyTree.Mcp` | 1,011 / 1,022 | 98.92% | 620 / 644 | 96.27% | Pass |
| `FamilyTree.ServiceDefaults` | 446 / 446 | 100.00% | 293 / 297 | 98.65% | Pass |
| `FamilyTree.SyntheticDemo` | 72 / 72 | 100.00% | 20 / 20 | 100.00% | Pass |
| **Overall** | **15,647 / 15,856** | **98.68%** | **8,945 / 9,540** | **93.76%** | **Pass** |

## Remaining acceptance dependencies before closing #90

Historical synthetic evidence does not establish that the full acceptance contract passes on the current revision. The following remain open:

1. **Real provider and private workflow**: The owner must complete live Google OIDC and reconcile the earlier Microsoft evidence with #9's current-revision requirements. Following [docs/oidc_local_setup.md](oidc_local_setup.md) and [docs/private_api_local_setup.md](private_api_local_setup.md), independently reproduce the synthetic family, invite, separate approval, revocation and restart-denial workflow through real sign-in, without minted tickets or credentials in the repository.
2. **Human end-to-end evidence**: Reproduce the full #90 checklist on clean local Windows, including authorized tree navigation and accessibility, moderated edits and undo, privacy denials, GEDCOM round-trip, Aspire/local OTel and encrypted backup/restore. #11/#12, #13 and #67 own their respective browser, GEDCOM and fresh coverage evidence; do not infer their acceptance from historical tests.
3. **Independent security review and current evidence**: Obtain formal independent exact-head security approval, resolve or evidence findings, and link current CI, coverage and security results. #9 and #10 remain open until their own criteria and #90 dependencies are met.
4. **Explicit owner MVP sign-off**: After reviewing the full evidence and walkthrough, record formal M02 acceptance on #90 before authorizing any version change above `0.1.0`.

The separate Windows symlink-privilege recovery check remains optional: run `tests/FamilyTree.RecoveryTests/verify-windows-recovery.ps1` with Windows Developer Mode or `SeCreateSymbolicLinkPrivilege` for that additional OS-specific evidence.

## Expansion rule

Preserve the default-off `PrivateApiBoundary` fail-closed behavior in Production and unconfigured environments. Keep the outstanding acceptance dependencies explicitly unaccepted until their evidence, independent review and owner sign-off are recorded. Do not close #90 or bump version `0.1.0` from automated synthetic evidence alone.

