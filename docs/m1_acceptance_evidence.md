# M1 / M02 local acceptance evidence manifest

This manifest tracks executable acceptance evidence for #90 (coordinating #9, #10, #11, #12, #13, #41, #67, #105, #106, #109, #110, #114, and #126). The harness is synthetic-only, starts the actual `FamilyTree.Api` binary in isolated local child processes, and verifies both the default-off fail-closed baseline and the opt-in local private-mode vertical slice. **A green synthetic harness or CI run is not owner MVP sign-off; product version remains `0.1.0` until explicit owner approval.**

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
| GEDCOM 7/5.5.1 synthetic import preview, reconciliation, independent moderation, and authorized export + versioned sidecar | Verified locally (real process E2E Pillar 4) & in-process tests | `PrivateApiGedcomEndpoints.cs` wires preview, conflict-resolved staging, independent moderation review/approve/reject, and authorized GEDCOM 7.0 + `familytree.gedcom-sidecar.v1` export omitting hidden people, hidden links, ungranted dates, notes, and media; advertised in `/api/v1/capabilities` only over HTTPS loopback when enabled. Read-only preview and authorized export work on both scoped and non-scoped families; staged import preserves `#141`'s `FailClosedIfScopedFamilyMode` invariant (non-scoped families only until a dedicated scoped GEDCOM commit provider is tracked under #13/#90). |
| Encrypted SQLite backup, isolated restore, schema allowlist validation, and fresh process startup | Verified locally (real process E2E Pillar 5) & `FamilyTree.RecoveryTests` | `SqliteRecovery.cs` structurally validates core and optional `#112`/`#117`/`#135`/`#141` tables/indexes/triggers while rejecting unexpected arbitrary tables, views, triggers, indexes, or incomplete groups; live full-schema DB backed up, verified plaintext-free, restored to an isolated directory, and verified by a fresh `FamilyTree.Api` child process. |
| Negative privacy & security matrix | Verified locally (real process E2E Pillar 6) & in-process tests | Anonymous/forged/expired/revoked sessions, missing CSRF, mismatched `Origin`, replayed invites, cross-family reads/writes, `no-store`/`nosniff` headers, malformed GEDCOM (`422` static errors with zero input echo for active members; empty `404` for outsiders), and invalid tree query params (`404`). |
| Local measured source coverage (`>=95%` lines / `>=90%` branches overall and per component) | Verified locally (CI verification pending on PR head) | Merged local `dotnet-coverage` Cobertura report across `FamilyTree.Tests`, `FamilyTree.DevCert.Tests`, and `FamilyTree.DevGoogle.Tests` measured **98.66% lines** (15,260/15,467) and **93.71% branches** (8,799/9,390) overall; every one of the 7 components cleared `>=95%` lines and `>=90%` branches (see table below). |
| Live Google/Microsoft OIDC interactive browser sign-in walkthrough | **Owner action required (Unaccepted)** | Automated synthetic tests cannot exercise real owner-provisioned Google/Microsoft OIDC app registrations; owner must run interactive sign-in on `https://localhost:5182` with local credentials per [docs/oidc_local_setup.md](oidc_local_setup.md). |
| Windows symlink privilege verification (`verify-windows-recovery.ps1`) | **Owner action required (Optional / Unaccepted)** | Local non-elevated Windows runs skip OS symlink creation (`0x80070522`); owner may optionally run `tests/FamilyTree.RecoveryTests/verify-windows-recovery.ps1` with Windows Developer Mode or symlink privilege enabled. |
| Explicit owner MVP sign-off and version freeze | **Owner action required (Unaccepted)** | Product version remains strictly `0.1.0` until explicit owner sign-off after reproducing the live local walkthrough. |

## Measured local component coverage snapshot

Collected locally on Windows (.NET `11.0.100`, Release configuration) via `dotnet-coverage` merging `FamilyTree.Tests`, `FamilyTree.DevCert.Tests`, and `FamilyTree.DevGoogle.Tests` (excluding `tests/` and `obj/` generated sources):

| Component | Measured Lines | Line % | Measured Branches | Branch % | M02 Gate (`>=95%` / `>=90%`) |
| --- | ---: | ---: | ---: | ---: | --- |
| `FamilyTree.Domain` | 4,482 / 4,509 | 99.40% | 4,137 / 4,418 | 93.64% | Pass |
| `FamilyTree.Persistence` | 4,907 / 4,976 | 98.61% | 1,435 / 1,570 | 91.40% | Pass |
| `FamilyTree.Api` | 1,829 / 1,867 | 97.96% | 644 / 696 | 92.53% | Pass |
| `FamilyTree.Web` | 2,513 / 2,575 | 97.59% | 1,650 / 1,745 | 94.56% | Pass |
| `FamilyTree.Mcp` | 1,011 / 1,022 | 98.92% | 620 / 644 | 96.27% | Pass |
| `FamilyTree.ServiceDefaults` | 446 / 446 | 100.00% | 293 / 297 | 98.65% | Pass |
| `FamilyTree.SyntheticDemo` | 72 / 72 | 100.00% | 20 / 20 | 100.00% | Pass |
| **Overall** | **15,260 / 15,467** | **98.66%** | **8,799 / 9,390** | **93.71%** | **Pass** |

## Remaining owner actions before closing #90

The automated synthetic vertical slice and real-process E2E harness pass locally, leaving three explicit **Owner action required** gates open before #90 can be closed or version `0.1.0` lifted:

1. **Live Google / Microsoft OIDC interactive walkthrough**: Configure local owner-only Google and/or Microsoft OIDC credentials (never committed to git) following [docs/oidc_local_setup.md](oidc_local_setup.md) and [docs/private_api_local_setup.md](private_api_local_setup.md), sign in interactively through `https://localhost:5182`, and reproduce the synthetic private-family workflow end-to-end in the browser without any synthetic auth shortcuts.
2. **Optional Windows symlink privilege recovery run**: Run `tests/FamilyTree.RecoveryTests/verify-windows-recovery.ps1` in an environment with Windows Developer Mode (or `SeCreateSymbolicLinkPrivilege`) enabled if full Windows OS symlink-rejection evidence is desired beyond Linux CI symlink coverage.
3. **Explicit owner MVP sign-off**: Review the live walkthrough, CI checks, and independent exact-head security review, then record formal M02 Private Family MVP acceptance on #90 before authorizing any version change above `0.1.0`.

## Expansion rule

Preserve the default-off `PrivateApiBoundary` fail-closed behavior in Production and unconfigured environments. Keep the remaining **Owner action required** items explicitly unaccepted until their real-provider interactive walkthrough and owner sign-off are recorded. Do not close #90 or bump version `0.1.0` from automated synthetic evidence alone.

