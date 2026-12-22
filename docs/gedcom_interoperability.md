# GEDCOM 7 interoperability contract (#13)

FamilyTree uses the **FamilySearch GEDCOM 7** standard as its primary export/import interchange boundary. We do **not** create a proprietary replacement for GEDCOM.

References:
- Official published standard: https://gedcom.io/specifications/FamilySearchGEDCOMv7.html
- Official FamilySearch GitHub reference repository: https://github.com/FamilySearch/GEDCOM
- Tools and validation guidance: https://gedcom.io/tools/
- Previous GEDCOM 5.5.1 spec: https://gedcom.io/specs/

## Safe fixtures
`tests/fixtures/gedcom7/synthetic-family.ged.txt` is a tiny **fully fictional** record set. Copy it to a `.ged` filename when testing with an external standard validator. Keeping `.ged.txt` in git minimizes accidental inclusion of personal GEDCOM exports that are ignored by `.gitignore`.

## Design commitments
1. Evaluate a maintained GEDCOM 7 parser/serializer (with license and .NET 11 compatibility) before implementing any custom parser.
2. Import into a *preview*, not directly into the private tree. Retain source citations, unknown/approximate dates, pointer identities, events, provenance and validation warnings.
3. Verify duplicates and merge decisions through the same administrator approval workflow as other family changes.
4. Export only records the signed-in member is permitted to see; never leak hidden people by pointers, file names, notes, association records, counts or media.
5. Family/social associations use GEDCOM `ASSO` where semantically representable, but unsupported details (membership consent, gratitude, approvals, multiple distinct social links) require a namespaced sidecar for complete lossless backup. Do not misrepresent them as `FAM` ancestry.
6. A complete backup is GEDCOM 7 + versioned sidecar JSON + permitted media archive. The GEDCOM-only export may lose application-specific semantics and must provide a clear warning.
7. GEDZIP support is a later phase; never ingest archives without zip-slip, decompression bomb, virus scanning and media permissions testing.
8. Test against independent tools (e.g., Gramps and webtrees) using a **synthetic** corpus.

## Legacy import relationship visibility

An approved legacy GEDCOM import does not grant relationship visibility. Both
endpoints must have branch-scoped person and display-name visibility for the
recipient before an active administrator can grant an individual relationship.
The dedicated private API routes are
`POST /api/v1/families/{familyId}/branches/{branchId}/gedcom/relationships/{relationshipId}/visibility`
and `DELETE` on the same path followed by `/{recipientId}`. The grant is
branch- and principal-specific; revoking either endpoint, membership, or the
relationship grant removes it from tree and GEDCOM export. Pedigree is omitted
when no corresponding relationship remains visible. The separate scoped-mode
relationship visibility workflow is unchanged.

## Import and export test inventory
| ID | Fixture / scenario | Expected property | Status |
|---|---|---|---|
| G01 | 7.0 minimal parents + child (`synthetic-family.ged.txt`) | Record and family links preserved | Verified (domain + round-trip) |
| G02 | Unknown, approximate and multiple-calendar dates | No invented precision | Verified (`GedcomInteroperability` + fixtures) |
| G03 | Multiple marriages, adoption and blended family (`multi-generation-blended.ged.txt`) | Family roles and `PEDI` semantics preserved | Verified (domain + round-trip + persistence) |
| G04 | `ASSO` friendship, neighbor, and mentor (`social-and-events.ged.txt`) | Social links not treated as ancestors; preserved in `ASSO` + JSON sidecar | Verified (domain + sidecar round-trip) |
| G05 | Private person / relationship / date / event / source / media | Forbidden records absent in export, sidecar, warnings, and reconciliation | Verified (`GedcomAuthorizedExporter` + SQLite provider) |
| G06 | Duplicate individuals and date conflicts in source files | Human resolution and independent moderator approval required before DB write | Verified (`SqliteReviewedGedcomImportProvider`) |
| G07 | GEDCOM 5.5.1 UTF-8 input (`legacy-551-utf8.ged.txt`) | Compatibility warnings, UTF-8 enforcement, and normalized conversion | Verified (`GedcomInteroperability` + 5.5.1 tests) |
| G08 | Normalized graph round-trip + external second-application check | Export -> re-import preserves normalized graph without silent loss | Domain round-trip verified; external Gramps/webtrees check pending |
| G09 | Malformed pointers, invalid UTF-8, deep nesting, oversized inputs, cancellation | Explicit bounded failure without echoing raw content | Verified (adversarial suite) |
| G10 | Media (`OBJE`) and external file paths / URLs | No unsafe file reading or network fetches; omitted with warning | Verified (`GedcomInteroperability` + `GedcomAuthorizedExporter`) |

**Current scope:** Complete bounded GEDCOM 7.0 & 5.5.1 preview, deterministic duplicate/conflict reconciliation, moderation-gated transactional SQLite import (`SqliteReviewedGedcomImportProvider`), authorized export + versioned JSON sidecar (`GedcomAuthorizedExporter`), and synthetic round-trip/adversarial tests are implemented. The authorized import-preview response surfaces upload people, family links, dates, events, sources, and reconciliation matches. It does not write, does not copy existing-tree candidate fields, and omits media paths, URLs, notes, and contact details. Authorized export re-parses its own GEDCOM before returning it and fails closed if that text does not preview or if a request locator is echoed. Live private GEDCOM routes and recovery-safe, explicit legacy relationship grants are implemented. Independent `GedValidate` conformance on the three synthetic 7.0 fixtures is recorded in #13.

**Still open:** Live export cannot round-trip imported dates, events, or sources. `LoadAuthorizedGedcomExportRequest` grants only display names and supplies no events or sources; approved import keeps those details in encrypted `gedcom_imported_metadata`, not on the person row. That snapshot reader is outside this lane. Do not treat a name-and-link export as a full round-trip. GEDZIP ingestion is deferred. External Gramps/webtrees validation was not run. Full #90 owner E2E acceptance remains open. See [GEDCOM library evaluation](gedcom_library_evaluation.md).
