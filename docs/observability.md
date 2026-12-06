# Privacy-safe observability foundation (#22, #41)

This project uses native .NET diagnostics (`ActivitySource` and `Meter`) with an intentionally tiny, allowlisted tag vocabulary. The OpenTelemetry 1.21 SDK and OTLP exporter are opt-in, disabled by default; see [local OTLP setup](otel_local.md) and [local Aspire setup](aspire_local.md).

## Current instrumentation
- Activity source and meter: `FamilyTree.Api`
- HTTP span: `familytree.http`
  - Permitted tag only: `familytree.operation` (`health`, `capabilities`, `genealogy`, `other`)
- Workflow span: `familytree.workflow`
  - Permitted tags only: `familytree.workload` (`authorization`, `graph`, `gedcom_import`, `gedcom_export`, `moderation`, `ai`), `familytree.outcome` (`allowed`, `denied`, `failed`), plus bounded `familytree.failure_category` for GEDCOM and `familytree.moderation_outcome` for moderation.
  - Failed spans set `ActivityStatusCode.Error` with **no** status description string so raw exception messages never leave the process.
- HTTP metrics:
  - `familytree.http.requests` (`familytree.operation`, `familytree.result`: `success`, `client_error`, `server_error`)
  - `familytree.http.duration` (ms)
- Workflow metrics:
  - `familytree.workflow.operations` (`familytree.workload`, `familytree.outcome`)
  - `familytree.workflow.duration` (ms)
  - `familytree.authorization.decisions` (`familytree.outcome`: `allowed` or `denied` only; **zero** branch, person, family, tenant, or principal labels)
  - `familytree.gedcom.validations` (`familytree.workload`, `familytree.outcome`, `familytree.failure_category`: `none`, `bounds_exceeded`, `invalid_format`, `unauthorized`, `cancelled`, `unexpected`)
  - `familytree.moderation.decisions` (`familytree.moderation_outcome`: `approved`, `rejected`, `reverted`, `denied`, `failed`)
  - `familytree.moderation.audit_events` (untagged aggregate audit volume only)
  - `familytree.ai.tokens` (untagged numeric token count only)
- No identifier or caller-supplied attribute can be included through this API.
- No OTLP exporter is created unless explicitly enabled with a valid endpoint. Non-local endpoints require explicit owner approval, HTTPS (TLS), active scrubbing, and bounded sampling.

## Bounded workflow wrappers (`FamilyTree.ServiceDefaults`)
All five product workflow domains have bounded, privacy-safe wrappers in `src/FamilyTree.ServiceDefaults`:
1. **Authorized graph traversal** — `InstrumentedTreeProjection.ProjectAsync` records `familytree.workflow` spans and `FamilyTelemetry.RecordWorkflow` (`graph`, `allowed|denied|failed`, duration) with zero IDs or names.
2. **Aggregate server-side authorization decisions** — `InstrumentedFamilyAuthorization` wraps `IFamilyAuthorization` and emits aggregate `familytree.authorization.decisions` (`allowed|denied`) and workflow latency with zero branch/person/tenant/family labels.
3. **GEDCOM 7 import preview & authorized export** — `InstrumentedGedcomWorkflow` instruments `GedcomSevenSubset` and `GedcomSyntheticSlice` preview/export paths with validation outcome, duration, and bounded `GedcomFailureCategory` — never document contents, pointers, filenames, or family names.
4. **Moderation latency, outcomes & audit volume** — `InstrumentedModerationWorkflow` instruments `ReviewedGenealogyStore` (`Review`, `Undo`) and `GenealogyChangeProposal.Review` with latency, `approved|rejected|reverted|denied|failed`, and untagged aggregate audit-event counts — never edit descriptions or subject IDs.
5. **Optional local/provider-neutral AI** — `InstrumentedAiWorkflow` instruments `SyntheticProviderGate.TrySuggestAsync` and `AiProposalGate.TryStageAsync` with bounded outcome, latency, and numeric token counts only — never prompts, user IDs, answers, citations, provider names, or secrets.

**These wrappers instrument domain/service boundaries and do not claim that disabled private routes, live external AI providers, or managed remote collectors are enabled in production.**

## Defense-in-depth scrubbing and isolation
- **Ambient context fail-closed:** `FamilyTelemetry.Start` and `FamilyTelemetry.StartWorkflow` return `null` when ambient `Activity.Current` carries inbound `Baggage` or non-empty `TraceStateString`.
- **Span scrubber (`FamilyTelemetryScrubberProcessor`):** Registered before the OTLP exporter whenever OTLP is enabled. It strips any non-allowlisted tag key or value, clears `TraceStateString` and `StatusDescription`, sanitizes and drops spans with non-allowlisted `DisplayName`, and drops spans (clears `ActivityTraceFlags.Recorded`) if any `ActivityEvent` (such as an exception event), `ActivityLink`, or `Baggage` was attached. Disabling the scrubber (`FAMILYTREE_OTLP_SCRUBBER_ENABLED=false`) fails startup closed.
- **No SDK log export:** `AddFamilyTreeObservability` never attaches an OpenTelemetry `ILoggerProvider`. Application logs and exception messages are never exported over OTLP.

## Forbidden information
Names, email addresses, account/family/person/branch/tenant IDs, birth dates, GEDCOM contents, GEDCOM pointers (`@I1@`), filenames, full URLs, request paths containing identifiers, query strings, photos, tokens, cookies, prompts, AI answers/citations, moderation edit descriptions, message bodies, IP addresses, trace baggage, tracestate, and exception detail strings.

## Sampling, retention, TLS, scrubbers, and remote monitoring quotas
| Control | Local Aspire / loopback | Future remote OTLP (requires `$0` owner approval) |
|---|---|---|
| Default state | Opt-in (`FAMILYTREE_OTLP_ENABLED=true` in AppHost) | Disabled (`FAMILYTREE_REMOTE_OTLP_APPROVED=true` required) |
| Transport security | Loopback HTTP or HTTPS (`127.0.0.1` / `localhost`) | Mandatory HTTPS (TLS); plaintext `http://`, embedded credentials, query strings, and fragments are rejected |
| Span scrubber | Always active (`FamilyTelemetryScrubberProcessor`) | Always active; disabling fails startup closed |
| Trace sampling | Default `1.0` (`AlwaysOnSampler`), configurable `(0, 1.0]` via `FAMILYTREE_OTLP_SAMPLING_RATIO` | Default `0.1` (10%), hard ceiling `0.25` (25%) via `FAMILYTREE_OTLP_SAMPLING_RATIO` |
| Retention | Ephemeral in-memory Aspire Dashboard (cleared on exit) | Max 14 days traces / 30 days aggregate metrics; no log ingestion |
| Cost & quota cap | `$0` local only | Explicit written owner approval + `$0`/fixed-budget hard collector cap (<= 100 MB/day, <= 50k spans/day, <= 10k active metric series, drop-on-cap, zero pay-as-you-go overage) |

All self-hosted environments must be able to turn telemetry off (`FAMILYTREE_OTLP_ENABLED=false` or unset). Hosted integrations and any billable exporters require explicit cost approval (#25) before provisioning.
