# Deployment, economics, portability and GDPR preflight (#16)

**Pre-launch contract and compliance preflight.** This document defines the
unit economics, multi-tenant isolation boundaries, fee-free portability policy,
GDPR legal basis, data-subject rights handling, retention schedule, DPA
checklist, and pre-launch privacy/security gates for FamilyTree (`0.1.0`).

> **Release status:** Live hosted alpha deployment, cloud provisioning, paid
> infrastructure, and real-family data remain **blocked** until M02 MVP
> acceptance (#90), independent
> security/privacy review, and explicit owner infrastructure/pricing/legal
> approval are complete.

## Shared-codebase and $0-incremental cost boundary

Self-hosted and any future hosted offering share one reviewed codebase
(`Dockerfile`, `compose.yaml`, `FamilyTree.Domain`, `FamilyTree.Persistence`,
`FamilyTree.Api`, `FamilyTree.Web`) and identical portable data formats
([gedcom_interoperability.md](gedcom_interoperability.md)).

- **Binding hosting limit:** **$0 incremental recurring and $0 incremental
  one-time production hosting spend** ([cost_policy.md](cost_policy.md),
  [cost_control_checklist.md](cost_control_checklist.md)). Shared GitHub
  engineering tooling is accounted for separately as amortized engineering
  overhead, not hosting.
- **No silent overages:** Do not rely on free-tier credits or billing alerts as
  hard spending caps. Any future paid infrastructure exception requires prior
  owner approval of the named provider, unit price, worst-case exposure,
  enforceable hard cap, alternative, and rollback plan.

### Azure F1 alpha candidate: read-only owner selection, not deployment

The owner selected Azure subscription `Azure subscription 1` and authorized
**no paid exception**. The recorded read-only preflight in [#16](https://github.com/Jamula/FamilyTree/issues/16)
found an enabled subscription with no resource groups or Web Apps; Azure
App Service **F1** in West US 2 was the only selected candidate that preserves
the `$0` hosting boundary. F1 is quota-limited (shared 60 CPU minutes/day,
1 GB memory/storage, no Always On, no paid compute overage path); it is not
an availability/SLA production platform. No Azure resource was provisioned
and this is not approval to deploy. There is no FamilyTree Azure IaC in this
slice. The 1 GB limit must cover application files and SQLite; do not add
a paid database, storage account, Key Vault, Container Registry, Log
Analytics, or App Insights dependency without a separate explicit exception.

An initial hosted slice, if separately approved, must be synthetic/auth-only,
not a public private-family deployment. Before any such slice, the owner must
approve stable, registered HTTPS callback URLs (including Microsoft and, when
ready, Google), a reviewed cloud key-custody design that does not put
credentials in source, workflows or logs, F1 persistence and recovery evidence,
and a dedicated hosted-alpha security mode. Do not weaken the current
Development/loopback private-API boundary via a generic flag; future wiring
must enforce trusted HTTPS/host/proxy handling, exact public origin, CSRF,
rate limits, persisted active grants, PII-free telemetry and indistinguishable
authorization denials. The issue records successful Microsoft loopback auth
evidence only; that does not authorize hosted private access.

## Freemium unit economics (zero paywall on portability)

Portability is a non-negotiable user right, **never** a paid feature or exit
barrier. Every tier — including `FreeTier`, `PastDue`, `SupporterCanceled`,
`QuotaExceeded`, `Suspended`, and `DeletionPending` states — guarantees
**$0.00 fee** full authorized export (`PortableExportPolicy.ValidatePortabilityFee`
fails closed on any non-zero fee or paid-tier requirement).

| Tier | Target monthly hosting spend | Included capabilities | Quota enforcement | Portability & deletion fee | Approval status |
|---|---|---|---|---|---|
| **Self-Hosted** (`SelfHosted`) | **$0** (owner-supplied hardware via `compose.yaml`) | Full shared codebase, local encrypted SQLite recovery, GEDCOM 7 export | Hardware-bounded | **$0 (always free)** | Local synthetic engineering build ready; real-data use gated on M02 |
| **Hosted Free Alpha** (`HostedFreeAlpha`, candidate) | **$0** incremental until owner exception | Full core family tree, privacy controls, server-verified membership, GEDCOM 7 & JSON archive export, self-service deletion | Hard-stop server quotas (no auto-overage billing) | **$0 (always free)** | **Unapproved / blocked** pending M02, hosting cap, and legal review |
| **Hosted Supporter** (`HostedSupporter`, candidate future) | Covered strictly by explicit owner-approved budget + supporter margin | Optional higher storage, media, and backup-snapshot capacity only; never gates privacy, security, export, or deletion | Hard-stop ceiling per tier (no surprise overages) | **$0 (always free)** | **Unapproved / not priced** |

### Enforceable per-tenant quota dimensions

Server-side hard limits are modeled in `TenantQuotaLimits` and enforced by
`TenantQuotaEnforcer` (`src/FamilyTree.Domain/TenantIsolationPolicy.cs`).
Negative deltas and arithmetic overflow wraparound are rejected fail-closed,
and hitting a ceiling returns `LimitExceeded` with `OveragesBilled = false`
rather than accruing metered charges.

| Quota dimension | Candidate Free Alpha ceiling | Behavior at ceiling | Notes |
|---|---|---|---|
| `MaxMembers` | 25 active principals | Hard stop on new approvals | Does not block leaving or account deletion |
| `MaxPeopleRecords` | 1,000 person records | Hard stop on new records | Existing reads and exports continue |
| `MaxStorageBytes` | 100 MiB total | Hard stop on writes | Portability export and erasure remain unblocked |
| `MaxMediaBytes` | 50 MiB media subset (`<= MaxStorageBytes`) | Hard stop on uploads | Zero media egress exit fees |
| `MaxRequestsPerMinute` | 120 req/min per tenant | HTTP `429` backpressure | Isolates noisy neighbors per tenant |
| `MaxBackupSnapshots` | 7 rolling snapshots | Oldest expired on rotation | Independent of deletion tombstone retention |

Numeric limits and any supporter pricing are **candidate engineering values
only** until explicitly approved by the owner before launch.

## Local backup and restore plan

The local self-hosted stack (`Dockerfile` + `compose.yaml`, documented in
[self_hosted_local.md](self_hosted_local.md)) wires the `recovery` profile to
`FamilyTree.RecoveryTool` (`SqliteRecovery`, [m1_recovery.md](m1_recovery.md))
over dedicated named volumes (`familytree-data`, `familytree-backups`,
`familytree-restore`) and an external read-only 32-byte key file.

A local synthetic container drill is recorded in
[self_hosted_local.md](self_hosted_local.md#observed-synthetic-evidence). It
does not satisfy M02 acceptance (#90) or any hosted-release gate. #109 is
already closed and is not an open gate.

The isolated `EncryptedLocalSnapshotStore` prototype
([encrypted_local_snapshot.md](encrypted_local_snapshot.md)) remains a
development prototype and is not used by the Compose recovery workflow.

Before calling any self-hosted installation production-recoverable for real
family data, all five gates must remain verified:

1. **Versioned, complete backup format:** SQLite online backup API snapshots
   covering committed WAL state, authenticated with AES-256-GCM, plus explicit
   handling of any future media attachments and schema migrations.
2. **Separated key custody:** External 32-byte backup key kept outside the data
   and backup volumes, plus separate custody of database encryption, identity
   HMAC, and Data Protection certificate keys ([private_api_local_setup.md](private_api_local_setup.md)).
   A lost key must never be represented as recoverable.
3. **Consistent, atomic publication:** Online backup during writes, atomic
   same-directory temp-file rename without clobbering existing backups, bounded
   retention, and no unapproved remote backup uploads.
4. **Isolated restore acceptance:** Restore into an empty directory verified
   with schema checks, `integrity_check`, `foreign_key_check`, symlink/reparse
   rejection, tamper/wrong-key negative tests, and Windows ACL verification.
   #109 is closed; do not treat it as a remaining blocker.
5. **Permission-checked portable export:** Complete, fee-free GEDCOM 7 / archive
   export honoring field and media privacy grants without leaking hidden people
   or other tenants.

## Hosted isolation, export and deletion threat model

Domain contracts in `src/FamilyTree.Domain/TenantIsolationPolicy.cs` and
`src/FamilyTree.Domain/AccountPortabilityContract.cs` (verified by adversarial
assertions in `tests/FamilyTree.Tests/TenantIsolationAssertions.cs`) define the
enforceable invariants below. These checks run locally with no cloud
credentials via the `FamilyTree.Tests` executable. Live hosted HTTP/persistence
wiring and cloud deployment remain gated on M02 and explicit owner approval.

| Threat | Domain contract & required verification |
|---|---|
| Cross-tenant ID substitution, enumeration, or guessed identifiers | `TenantIsolationPolicy.Authorize` binds requests to server-verified principal + authenticated tenant + active membership and returns the identical opaque `NotFoundOrDenied` outcome for cross-tenant, unknown-tenant, and unauthorized requests. |
| Client-supplied tenant header/payload spoofing | `TenantIsolationPolicy.Authorize` rejects any non-matching `ClientSuppliedTenantHint` and never derives authorization from request payloads. |
| Shared database, cache, search index, object storage, or backup crossing tenants | `TenantIsolationPolicy` enforces unique per-tenant `EncryptionKeyScopeId` values and `BuildScopedStorageKey` / `IsOwnedByTenant` reject traversal, control characters, and cross-tenant keys. |
| Missing or stale membership in a query, export, or background job | Both `TenantIsolationPolicy` and `PortableExportPolicy` recheck server-side `MembershipState` (`Left`, `Invited`, `PendingApproval` fail closed; revocation invalidates access immediately). |
| Export paywalling or unauthorized data extraction | `PortableExportPolicy` enforces `FeeAmountUsd == 0m` across all tiers/billing states, requires explicit user intent + verified authorization, mandates `RequiresFieldPrivacyFilter = true` and `AuditWithoutExportedContent = true`, and denies cross-tenant or deleted-tenant requests. |
| Incomplete account deletion or resurrection after backup restore | `AccountDeletionWorkflow` enforces monotonic fail-closed transitions (`Requested` -> `SessionsAndGrantsRevoked` -> `PersonalDataErased` -> `CompletedTombstoned`), derives non-PII key-versioned HMAC-SHA256 tombstones (`KeyId` + `ComputePrincipalDigest` / `FinalizeTombstone`), anchors `BackupExpiryUtc` to cleanup completion, and fails closed in `CanRestoreAccessFromBackup` on corrupt tombstones or unresolvable rotated keys so older backups never resurrect deleted principals. |
| Quota abuse, negative-delta laundering, or integer overflow causing cross-tenant impact or spend | `TenantQuotaEnforcer` hard-stops all 6 dimensions with `OveragesBilled = false`, rejects negative usage/deltas and overflow wraparound, and isolates per-tenant ceilings. |

## GDPR legal basis matrix

> **Not legal advice:** This matrix is an engineering compliance preflight to
> be reviewed and finalized by qualified privacy/legal counsel before any
> public hosted release.

| Processing activity | Data categories | Proposed GDPR lawful basis | Data minimization & safeguards |
|---|---|---|---|
| Account authentication & session security | OIDC provider/issuer/subject HMAC digest, opaque principal ID, encrypted session cookies | **Contract (Art. 6(1)(b))** and **Legitimate Interest (Art. 6(1)(f))** for security/CSRF defense | No raw OIDC profile scraping; HMAC-keyed identity registry; loopback/HTTPS strict cookies |
| Private family tree & membership collaboration | User-contributed genealogy records, relationships, branch/field grants, invitations | **Contract (Art. 6(1)(b))** for member's own account; **Explicit Consent (Art. 6(1)(a))** / household-exemption boundaries reviewed with counsel for living third-party relatives | Default-deny visibility; branch & field privacy policies; living-person and minor fields (`ProfileField.MinorDetails`) explicitly gated ([identity_and_membership_design.md](identity_and_membership_design.md)) |
| Fee-free data portability export & account deletion | Authorized family slice (GEDCOM 7 / JSON archive), deletion request & non-PII tombstone | **Legal Obligation (Art. 6(1)(c))** (GDPR Arts. 17 & 20) and **Contract (Art. 6(1)(b))** | `$0` exit fee; privacy-filtered scope; audit logs record metadata only, never exported payloads |
| Operational diagnostics & abuse prevention | Privacy-filtered latency, status codes, rate-limit counters (no names, emails, or query payloads) | **Legitimate Interest (Art. 6(1)(f))** (availability and security) | Remote OTLP disabled by default; zero PII in telemetry attributes or error messages |
| Security & moderation audit trail | Opaque principal IDs, approval/revocation timestamps, decision outcomes | **Legitimate Interest (Art. 6(1)(f))** and **Legal Obligation (Art. 6(1)(c))** where applicable | Immutable append-only audit; opaque identifiers; bounded retention |
| Optional user support / feedback | User-submitted support text | **Consent (Art. 6(1)(a))** or **Contract (Art. 6(1)(b))** | Opt-in only; instruct users not to paste real family trees into public issue trackers |

## Data-subject rights handling (DSAR workflow)

Before public hosted release, every data-subject right under GDPR Chapter III
must have a tested, self-service or verified-support workflow completed within
the statutory 1-month window (or shorter internal SLA):

1. **Right of Access (Art. 15):** Authenticated members inspect their own
   opaque principal ID, active family/branch memberships, field grants, and
   download a fee-free `JsonAccountArchive` / `Gedcom7` bundle of their
   authorized scope without disclosing hidden fields of other relatives.
2. **Right to Rectification (Art. 16):** Members submit reviewed edits or
   corrections through the governed change-proposal workflow; living subjects
   may request correction of inaccurate facts concerning themselves.
3. **Right to Erasure (Art. 17):** Self-service `AccountDeletionWorkflow`
   immediately revokes sessions, grants, and pending invitations, erases
   account credentials/preferences/drafts/export artifacts, applies the
   documented shared-genealogy anonymization/preservation rule, and records an
   opaque salted `AccountTombstone` so restoring an older backup never
   reactivates deleted access. Living non-member relatives named in a family
   tree must also have a documented takedown/redaction channel verified by
   privacy review before hosted launch.
4. **Right to Restriction & Objection (Arts. 18 & 21):** `MembershipState.Paused`
   suspends active processing while preserving the member's fee-free export
   right; non-essential diagnostics remain opt-in/disabled by default.
5. **Right to Data Portability (Art. 20):** Unconditional `$0`-fee export in
   standard GEDCOM 7 (`ExportFormat.Gedcom7`) and structured archive formats,
   never blocked by billing, cancellation, suspension, or quota-exceeded state.
6. **Minors & Living Individuals:** Living-person details and
   `ProfileField.MinorDetails` stay hidden by default; public hosted release
   requires counsel-approved age-of-digital-consent verification (GDPR Art. 8)
   and guardian-consent controls.

## Data retention schedule

| Data category | Active retention | Post-deletion / post-revocation retention | Purge mechanism |
|---|---|---|---|
| Active family genealogy & memberships | While tenant and membership remain active | Principal link & account credentials erased immediately upon `AccountDeletionWorkflow` completion; shared historical stubs handled per documented family-retention notice | Transactional delete + key destruction / cryptographic erasure on full tenant deletion |
| Auth sessions & antiforgery tokens | Short-lived session lifetime | **0 seconds** (revoked immediately in `SessionsAndGrantsRevoked`) | Session invalidation + key rotation |
| Pending invitations | Bounded invite expiry (max 14 days recommended) | **0 seconds** on revocation or account deletion | Transactional delete |
| Export artifacts (temporary archives) | Immediate stream or <= 24 hours temporary staging | **0 seconds** on account deletion | Immediate purge; never logged |
| Encrypted backups (`familytree-backups`) | Rolling bounded window (e.g., 7–30 days; max 90 days enforced by `AccountDeletionWorkflow.MaxBackupRetentionDays`) | Aged out automatically at `BackupExpiryUtc`; tombstones block access resurrection during the window | Automated expiry purge + `IsBackupRetentionExpired` check |
| Deleted-account tombstones (`AccountTombstone`) | N/A | Retained **only** until `BackupExpiryUtc` (`completedAtUtc + BackupRetentionDays`, max 90 days), containing only an opaque salted hash (zero PII) so snapshots created before cleanup finishes cannot resurrect deleted access | Purged once all pre-erasure backups expire |
| Privacy-filtered operational telemetry & security audit logs | Bounded 30–90 days (no PII, no genealogy content) | Retained up to 90 days strictly for security/abuse investigation unless legal hold applies | Automated TTL deletion |

## Data Processing Agreement (DPA) & subprocessor checklist

Required before offering hosted accounts to families or organizations under
GDPR Art. 28:

- [ ] **Controller / Processor allocation documented:** Clarify where the
  operator acts as independent controller (account/billing/security) vs.
  processor (hosted family workspace data) and evaluate GDPR Art. 2(2)(c)
  household-exemption boundaries with legal counsel.
- [ ] **Zero unapproved subprocessors:** Maintain a public, versioned
  subprocessor register (name, purpose, region, transfer mechanism, DPA link)
  with advance notice before adding or replacing any subprocessor. Currently
  **none** are approved for hosted production.
- [ ] **Technical & organizational measures (TOMs):** Document encryption in
  transit (TLS 1.3), encryption at rest, per-tenant key separation
  (`EncryptionKeyScopeId`), least-privilege non-root containers, read-only root
  filesystems, and zero-PII logging.
- [ ] **Data residency & cross-border transfers:** Document hosting region(s)
  and, where applicable, adequacy decisions or EU Standard Contractual Clauses
  (SCCs) + Transfer Impact Assessment (TIA).
- [ ] **Incident & breach notification:** Establish a tested incident response
  runbook supporting GDPR Art. 33 (72-hour supervisory authority notification)
  and Art. 34 (prompt affected-user notification without undue delay).
- [ ] **Termination, return, and deletion:** Guarantee fee-free full export
  before termination and verifiable deletion of primary data + scheduled backup
  expiry after termination.
- [ ] **Audit & transparency rights:** Define how security summaries,
  open-source verification, and audit inquiries are handled.

## Pre-launch privacy and security review gates

Hosted alpha or real-family use remains **blocked** until every gate below is
recorded with verifiable evidence:

- [ ] **M02 Private MVP accepted (#90):** Verified OIDC login, transactional
  membership/branch/person/field grants, audited mutations, and private web UI.
- [x] **Encrypted SQLite backup/restore accepted (#109):** Closed 2026-12-06.
  This local drill does not reopen it. Windows symbolic-link assertions were
  skipped on the 2026-12-22 evidence host.
- [ ] **Measured coverage gate met:** `>=95%` source lines and `>=90%` source
  branches overall and per executable component (including `FamilyTree.Domain`
  isolation/quota/portability/deletion contracts).
- [ ] **Adversarial multi-tenant testing passed:** Cross-tenant ID
  substitution, storage-key traversal, client hint spoofing, quota overflow,
  export paywall rejection, and deletion non-resurrection tests pass at domain
  and (when wired) HTTP/persistence layers.
- [ ] **Independent security & privacy review completed:** Threat model,
  privacy notice, GDPR lawful basis matrix, minor/living-person rules, and DPA
  reviewed and approved.
- [ ] **Explicit owner cost & launch approval:** Written approval of hosting
  architecture (`$0`-incremental or explicit hard-capped exception), final
  quota numbers, and product version bump out of `0.1.0`.

Until all gates pass, keep hosted deployment and real-family data disabled and
keep issue #16 open.

