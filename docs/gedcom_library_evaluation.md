# M02 GEDCOM library selection and conformance rationale (#13)

## Candidate .NET library evaluation

Before expanding FamilyTree's GEDCOM interoperability layer, maintained .NET
candidates were evaluated against FamilyTree's license (Apache-2.0), target
framework (.NET 11 GA), $0 incremental cost policy, hostile-input security
bounds, cancellation support, GEDCOM 7.0 + 5.5.1 coverage, and privacy-safe
error handling.

| Candidate | License | Framework / Packaging | Security & Resource Bounds | Verdict |
|---|---|---|---|---|
| [ArmidaleSoftware/gedcom7](https://github.com/ArmidaleSoftware/gedcom7) (listed on [gedcom.io/tools](https://gedcom.io/tools/)) | MIT (Apache-2.0 compatible) | Targets `net8.0`; source-only repository (no verified NuGet package). `Gedcom7.csproj` runs a Windows `PreBuild` PowerShell script (`-ExecutionPolicy Unrestricted`). | In-memory reference parser/validator (`GedValidate`, `GedCompare`) without FamilyTree's hard byte/line/record/depth/cancellation caps, privacy-safe error redaction, or GEDCOM 5.5.1 compatibility. | **External offline conformance reference only** (not embedded as a runtime dependency). |
| [Gedcom.Net.SDK](https://www.nuget.org/packages/Gedcom.Net.SDK) (Patagames, v1.0.8) | Proprietary commercial EULA (Patagames); requires paid commercial subscription for organizational use and restricts hosting/redistribution. | Targets `.NET 5.0`, `.NET Standard 2.0`, `.NET Framework 2.0` (not native `.NET 11`). | Closed-source binary; incompatible with FamilyTree's Apache-2.0 open-source policy and $0 incremental licensing/hosting requirement. | **Rejected** (license & cost incompatibility). |
| [GedcomSharp](https://github.com/gordon-matt/GedcomSharp) | MIT | Targets `.NET 10`; newer community library. | Conformance, distribution provenance, hostile-input bounds, and long-term maintenance not yet independently verified. | **Deferred** (monitor for future conformance maturity). |

Official references:
- Official GEDCOM tools directory: https://gedcom.io/tools/
- FamilySearch GEDCOM v7 specification: https://gedcom.io/specifications/FamilySearchGEDCOMv7.html
- FamilySearch GEDCOM 5.5.1 specification: https://gedcom.io/specs/

## Conformance and architecture rationale

Because `Gedcom.Net.SDK` is disqualified by its commercial EULA and
`ArmidaleSoftware/gedcom7` is an un-packaged `net8.0` source reference tool
without bounded hostile-input limits, cancellation, error scrubbing, or 5.5.1
support, FamilyTree implements a **zero-dependency, strictly bounded,
fail-closed .NET 11 interoperability engine**:

1. **Read-only GEDCOM 7.0 & 5.5.1 import preview (`GedcomInteroperability`)**:
   - Enforces hard resource caps (256 KiB UTF-8 bytes, 5,000 lines, 1,024 chars
     per line, 1,000 records, nesting depth 32, 10,000 reconciliation matches)
     and cooperative `CancellationToken` checks across every loop.
   - Enforces strict UTF-8 decoding (`throwOnInvalidBytes: true`), rejects
     control characters, stray CR, zero-padded levels, level jumps, duplicate
     pointers, dangling pointers, wrong-target pointer types, and non-UTF-8
     5.5.1 encodings (`ANSI`/`ANSEL`/`ASCII`/missing `CHAR`).
   - Never echoes raw input lines, names, notes, or pointers in error messages.
   - Preserves individuals, family links (`HUSB`/`WIFE`/`CHIL`, `FAMS`/`FAMC`),
     adoption/pedigree semantics (`PEDI` `BIRTH`/`ADOPTED`/`FOSTER`/`SEALING`,
     `ADOP`), life events (`BIRT`/`DEAT`/`BURI`/`MARR`/`DIV`/`RESI`/`OCCU`/etc.),
     lossless date strings (including approximate, range, partial, and
     calendar-escaped dates without inventing precision), source citations
     (`SOUR`, `PAGE`, `DATA`/`TEXT`), and social associations (`ASSO` with
     `ROLE`/`PHRASE` in 7.0 or `RELA` in 5.5.1) kept separate from `FAM`
     ancestry.
   - Refuses to read or fetch local media paths or remote URLs (`OBJE`/`FILE`),
     omitting media safely with explicit warnings.
   - Produces deterministic duplicate/conflict reconciliation candidates
     (`exact-match`, `possible-duplicate`, `birth-date-conflict`,
     `death-date-conflict`) against only the caller's authorized records with
     **zero persistence writes**.
2. **Moderation-gated transactional import (`IReviewedGedcomImportProvider`,
   `IReviewedGedcomImportResolutionProvider`, `SqliteReviewedGedcomImportProvider`)**:
   - Stages an encrypted, integrity-bound canonical commit plan bound to the
     verified submitter, family, branch, and authorized candidate digest.
   - Fails closed if any duplicate/conflict lacks an explicit human resolution
     or if a merge target is outside the submitter's authorized records.
   - Requires an independent active family administrator (`reviewer != submitter`)
     presenting the exact provider-generated HMAC payload binding to approve or
     reject.
   - Rechecks active membership of both submitter and reviewer plus candidate
     digest freshness inside one atomic SQLite transaction before writing
     approved people/relationships and privacy-safe audit entries; pending,
     rejected, self-approved, tampered, stale, replayed, or revoked proposals
     produce zero graph writes.
3. **Authorized export + versioned JSON sidecar (`GedcomAuthorizedExporter`)**:
   - Evaluates active membership, `BranchVisibilityGrant`, and
     `FieldPrivacyPolicy` (`DisplayName`, `BirthDate`, `LifeEvent`,
     `MinorDetails`) for every person, link, event, date, and source.
   - Omits all unauthorized people, links, dates, fields, private notes,
     contacts, and media with zero leaks in GEDCOM text, sidecar JSON, or
     warnings (never disclosing hidden counts or identifiers).
   - Emits GEDCOM 7.0 (`INDI`, grouped multi-parent/multi-spouse `FAM`,
     `PEDI`, `SOUR`, `ASSO`) plus a versioned JSON sidecar
     (`familytree.gedcom-sidecar.v1`) preserving non-GEDCOM semantics (social
     links, provenance citations, date bounds, visibility labels) and explicit
     warnings.

## Explicit scope boundaries and remaining #13 / #90 gates

- Existing foundation types (`GedcomStructurePreview`, `GedcomSevenSubset`,
  `GedcomLegacyCompatibility`, `GedcomSyntheticSlice`,
  `GedcomAuthorizedPersonSlice`) remain intact for backwards regression safety.
- **Not yet claimed by this library/domain/persistence lane:**
  1. Live private HTTP `/api/v1` GEDCOM import/export route wiring (tracked in
     a dedicated integration lane after #117 and #13 merge; private routes stay
     501 until authorized end-to-end).
  2. Offline validation of exported synthetic fixtures with external tools
     (`ArmidaleSoftware/gedcom7` `GedValidate`, Gramps, and webtrees).
  3. Coordinated `SqliteRecovery.cs` schema-whitelist update for the GEDCOM
     tables and `gedcom_branch_authority_membership_change` revocation trigger
     (alongside #117's scoped-mode tables/triggers), plus backup/restore tests
     after staging and approval.
  4. GEDZIP archive ingestion (deferred pending zip-slip, decompression-bomb,
     and media permission gates).
  5. Full #90 private-family MVP end-to-end acceptance.

