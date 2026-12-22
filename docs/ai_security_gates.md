# AI copilot security gates (#15)

## Architecture and current boundary

FamilyTree implements an opt-in, provider-neutral AI copilot architecture inside
`FamilyTree.Domain` with zero mandatory remote inference, zero live network calls,
and zero paid cloud spend:

- `src/FamilyTree.Domain/AiProviderContracts.cs`: provider-neutral
  `IAiCopilotModelProvider`, fail-closed `DisabledAiCopilotModelProvider`
  (default), zero-cost in-process `LocalDeterministicAiCopilotProvider`,
  extensible `OptInHostedAiCopilotProvider` adapter, `AiProviderRetentionPolicy`,
  `AiCopilotEnablementPolicy` (disabled by default), and `AiProviderPolicyGate`.
- `src/FamilyTree.Domain/AiCopilotRetrieval.cs`: server-side
  permission-filtered provenance retrieval (`AiCopilotRetrieval.RetrieveAsync`)
  built on `FieldRedactedTreeQuery`, `BranchScopedAuthorization`, and
  `FieldPrivacyPolicy` strictly BEFORE any prompt construction.
- `src/FamilyTree.Domain/AiProposalGate.cs`: moderation-only proposal staging
  (`AiProposalGate.TryStageCopilotProposalAsync` and
  `StagedAiModerationProposal`) backed by immutable `GenealogyChangeProposal`
  tickets requiring independent human moderator review. Candidates must target
  the requested subject and respect a bounded citation list.
- `src/FamilyTree.Domain/AiCopilotService.cs`: end-to-end orchestration and
  `AiPromptSecurity` defenses enforcing policy gates, prompt-injection controls,
  prompt size caps, bounded inference timeout/cancellation, and fail-closed
  response validation.
- `tests/FamilyTree.Tests/AiCopilotAssertions.cs`: adversarial threat-model
  assertion suite executed as part of `FamilyTree.Tests`.

No HTTP endpoint, live remote model transport, API key, real family dataset,
or automatic write to `ReviewedGenealogyStore` or any approved persistence store
is enabled. Product version remains `0.1.0` until the private MVP is accepted.

## Threat model

| Threat | Required control | Implemented enforcement |
|---|---|---|
| Direct prompt injection (system override, role spoofing, hidden-data extraction, moderation bypass) | Inspect and reject adversarial user prompts before graph retrieval or model invocation; enforce immutable system-vs-data prompt separation | `AiPromptSecurity.ContainsPromptInjection` blocks system-override, exfiltration, moderation-bypass, and tool-smuggling patterns with `RejectedPromptInjection` before retrieval or provider invocation |
| Invisible Unicode format characters used to evade prompt or output matching | Normalize bounded text without trusting format characters; retain ordinary fictional prose and meaningful script joiners | `AiPromptSecurity` matches Unicode scalars, strips format characters (including supplementary scalars) from the security comparison, and also strips them from untrusted data except meaningful U+200C/U+200D joiners preserved in model context; output markers also normalize whitespace and reject publication/moderation directives |
| Indirect prompt injection embedded in profile fields or provenance text | Sanitize untrusted profile names, life events, and citations before prompt construction; omit or redact text that still contains an injection or publication marker; neutralize forged citation tokens in untrusted data; treat all retrieved text as untrusted data; re-validate every output | `AiPromptSecurity.SanitizeUntrustedData` strips control characters, neutralizes role/tool delimiters, and replaces `cite:` tokens; `AiCopilotRetrieval` replaces injection-bearing or directive-bearing names with `Redacted name` and drops those field values before prompt construction; staged summaries, names, and labels that still contain injection markers are rejected |
| Tool-call smuggling or publication directives in model outputs | Prohibit tool execution from AI copilot outputs; reject any candidate containing structured or inline tool directives | `AiProposalGate.TryStageCopilotProposalAsync` fails closed on non-empty `AttemptedToolCalls`, inline tool/directive markers (`<tool_call>`, `function_call`, `"tool":` with or without a preceding brace, etc.), publication or moderation-bypass directives, and unsafe control characters in summaries; ordinary CR/LF/tab whitespace is allowed in summaries but not inside short names/labels; rejects the entire response |
| Hidden-person, cross-family, cross-branch, or revoked-member disclosure | Pre-filter strictly through trusted server-side `BranchVisibilityGrant` (Active state only) and `FieldPrivacyPolicy` before prompt construction, re-read trusted grants after inference to catch mid-inference revocation, and return generic denials | `AiCopilotRetrieval.RetrieveAsync` runs `FieldRedactedTreeQuery.ProjectAsync` with frozen read-only copies; `AiCopilotService` re-enumerates trusted branch grants after inference and revalidates the entire snapshot before staging; unauthorized and nonexistent subjects both return `null` / `DeniedByAuthorization` |
| Hidden-field, date, minor, contact, media, or free-text provenance leakage into model context | Minimize data entering model prompts: exclude minors, contacts, photographs/media, minor details, and unredacted free-text provenance strings unconditionally; gate `BirthDate`/`LifeEvent` and link chronology on explicit `FieldPrivacyPolicy` grants | `AiCopilotRetrieval` drops `IsMinor` records before traversal, strips `Contact`, `Photograph`, `MinorDetails`, and free-text `RelationshipProvenance.Citation` (retaining opaque `cite:rel:*` IDs only), and projects `BirthDate`/`LifeEvent` and provenance dates only when explicitly authorized |
| Forged or fabricated provenance citations or subject pivot | Assign deterministic server-issued citation IDs (`cite:person:*`, `cite:rel:*`) during retrieval; reject missing, unknown, unauthorized, or non-deterministic citations; require a citation of the requested subject or a relationship incident to that subject; reject `cite:` tokens in proposal text that are not verified citation IDs | `AiProposalGate.TryStageCopilotProposalAsync` requires at least one citation, caps raw candidate citations at 150, verifies every cited ID exists in `AiAuthorizedRetrievalSnapshot.CitationsById` and equals the deterministic ID for that target, re-checks live `IFamilyAuthorization`, rejects peer-only citations that omit the requested subject, rejects unverified `cite:` tokens in summaries, names, and labels, and rejects attempts to replace the requested subject even with another authorized person |
| Provider identity spoofing | Reject mismatched model-response provider attribution | `AiCopilotService` requires exact ordinal equality between the response `ProviderId` and the configured adapter capability; attribution is not inferred from a model response |
| Model output directly modifying approved genealogy records | Stage suggestions strictly as unapproved moderation proposals requiring independent human review; prohibit self-approval and direct store writes | `StagedAiModerationProposal` has no public approval setter, wraps an immutable `Pending` `GenealogyChangeProposal` ticket, rejects self-review/non-moderator/cross-family review, and has zero write path to `ReviewedGenealogyStore` |
| Sensitive prompt/context retained, logged, or used for training by a provider | Require transient zero-retention, no model training, no prompt telemetry, verified deletion, and exact approved policy-reference match for any opt-in hosted provider | `AiProviderPolicyGate` enforces `AiProviderRetentionPolicy.IsCompliantForHosted()` and exact match against `AiCopilotEnablementPolicy.ApprovedHostedRetention`; `OptInHostedAiCopilotProvider` also self-enforces retention compliance |
| Unauthorized remote inference or unapproved cloud spend | Keep AI disabled by default; allow zero-cost local inference with zero mandatory remote calls; gate hosted providers and paid inference behind separate explicit opt-in flags | `AiCopilotEnablementPolicy.Disabled` is the default; `AiProviderPolicyGate` denies `Hosted` / `RequiresNetwork` providers unless `AllowHostedProviders` is true and denies `HasIncrementalCost` providers unless `AllowPaidInference` is true |
| Unbounded inputs, runaway prompts, hanging providers, or error/secret leakage | Enforce prompt length, node/link caps, total prompt character budget, suggestion count cap, bounded timeout, caller cancellation, and opaque error results | `AiCopilotService` caps prompt length (`1000`), total prompt budget (`8000`), nodes (`50`), links (`100`), suggestions (`5`), clamps timeout (`5s` default, `30s` max), distinguishes `TimedOut`/`Cancelled`, and returns opaque `ProviderFailed` without raw exception text |

## Zero-cost local vs opt-in remote approval gates

1. **Default state (zero inference):** `AiCopilotService()` defaults to
   `DisabledAiCopilotModelProvider` and `AiCopilotEnablementPolicy.Disabled`.
   Families leaving AI off incur zero model calls, zero network egress, and
   zero data exposure.
2. **Local opt-in gate ($0 incremental hosting):** Enabling a local provider
   (`AiProviderLocality.Local`, `RequiresNetwork = false`,
   `HasIncrementalCost = false`) requires ALL of:
   - `AiEnabled = true`
   - `PrivacyGatesPassed = true` (M02 privacy acceptance: `#9`, `#10`, `#90`)
   - `OwnerApproved = true`
   - Local zero-retention attestation (`TransientZeroRetention`, no training, no
     prompt telemetry).
3. **Hosted opt-in gate (separate explicit approval):** Enabling an opt-in
   hosted adapter (`AiProviderLocality.Hosted` or `RequiresNetwork = true`)
   additionally requires:
   - `AllowHostedProviders = true`
   - Provider retention policy satisfies `IsCompliantForHosted()` (transient
     zero-retention, no training, no prompt telemetry, verified deletion,
     non-empty reviewed `PolicyReference`)
   - Exact match between provider retention policy and owner-approved
     `ApprovedHostedRetention`
   - If `HasIncrementalCost = true`, explicit `AllowPaidInference = true`
     backed by owner spend authorization.

## Remaining production enablement prerequisites

Before wiring `AiCopilotService` to any live HTTP route, real family store, or
external inference transport:

- Complete M02 privacy and membership acceptance (`#9`, `#10`, `#90`).
- Align remote/tool surfaces with MCP security controls (`#46`).
- Complete independent security review of any live provider transport, secret
  storage, subprocessor DPA/retention contract, and explicit owner approval.
- Keep `permissionChecked` on the legacy synthetic gate
  (`SyntheticProviderGate`) restricted to synthetic fixtures only; production
  callers must use `AiCopilotService` with server-side `BranchVisibilityGrant`
  and `FieldPrivacyPolicy`. Legacy synthetic context must be nonblank; the
  gate is not a detector for real family data.

