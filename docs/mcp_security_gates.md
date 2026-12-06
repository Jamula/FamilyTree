# Agent and MCP security gates (#46)

## Threat boundary
The local stdio MCP process is a **fictional playground**, not a family database.
It has no tenant identity binding, user authentication, approval persistence or
production connector. Never expose it as an unauthenticated HTTP service.

## Pre-MVP threat model
| Attack | Required behavior | Verification |
|---|---|---|
| Malicious text/prompt-injection in a proposal | Treat as untrusted text; never execute, promote or publish; never echo raw payloads into audit logs | `McpSecurityAdversarialSuiteAssertions`, `McpProposalWorkflowAssertions`, and `McpSecurityPolicyAssertions` |
| Cross-family / cross-user ID enumeration | Identical redacted responses for nonexistent, cross-tenant, and cross-user lookups and reviews; zero foreign records listed | `McpSecurityAdversarialSuiteAssertions` and `McpSecurityPolicyAssertions` (M02 #9/#10 live private API authorization tests remain separate gates) |
| Forged moderator identity / self-approval | Server-verified independent human moderator required; strictly reject self-approval, agent identities, and direct writes | `McpProposalWorkflowAssertions` (M02 #12 durable publication remains gated) |
| Lost member access / revoked consent | Irreversibly invalidate session and capability grants on single-capability, session, or consent revocation and on expiry | `McpLifecycleRevocationAssertions`, `McpProposalWorkflowAssertions`, and `McpSecurityAdversarialSuiteAssertions` |
| Sensitive field, disk plaintext, or error leak | AES-256-GCM encrypted per-user drafts with separated keys, per-user AAD, atomic writes, reset/delete, and redacted errors (`The request could not be completed.`) | `McpEncryptedDraftStoreAssertions` and `McpSecurityAdversarialSuiteAssertions` |
| Rogue remote MCP client | Default-off (`fail-closed`) HTTP policy requiring M02 #9/#10/#12/#90 + owner approval, TLS, exact non-loopback/non-wildcard `Host`, strict `https://` `Origin`, verified identity, and bounded rate limits | `McpHttpTransportGuardAssertions` (**live HTTP listener remains prohibited & unbuilt**) |
| Draft overflow / control chars / audit flooding | Bounded per-tenant drafts (100), bounded per-user encrypted drafts (100), bounded audit ring buffer (1000), control-char rejection, no content logging | `McpInputAssertions`, `McpAdversarialAssertions`, `McpEncryptedDraftStoreAssertions`, and `McpSecurityAdversarialSuiteAssertions` |

## Deployment gate
- No remote transport, real genealogy reads, persistent family-record publication, paid hosting, or external AI calls until M02 identity, per-family/person/field authorization, and moderation (`#9`, `#10`, `#12`, `#90`) plus explicit owner approval are complete.
- `McpHttpTransportGuard` enforces the production HTTP transport policy contract and fails closed (`503 remote_transport_disabled`) unless `Enabled`, `M02SecurityGatesVerified`, and `OwnerApprovalRecorded` are all explicitly true and the policy passes strict TLS, exact non-loopback `Host`, canonical `https://` `Origin`, and rate-limit validation.
- The `FamilyTree.Mcp` executable remains strictly **stdio-only** (`McpHostConfiguration.Configure`) with zero ASP.NET Core / Kestrel web-host registration and must never be exposed externally as an unauthenticated loopback proxy.
- Keep provider tokens, encryption keys, private datasets, and raw prompts out of public source, draft filenames, error responses, and telemetry.
- Product version stays `0.1.0` until private-family MVP acceptance; incremental production hosting spend remains `$0`.

## Implemented #46 security controls (synthetic-only boundary)
- **Reviewed stdio tool allowlist (`McpHostConfiguration`)**: Startup verifies that `FamilyDemoTools` is the only `[McpServerToolType]` and exposes exactly the 8 reviewed synthetic demo methods; any unreviewed type or method fails startup before SDK discovery.
- **Identity binding & per-agent capability/consent negotiation (`McpIdentityBinder`, `McpConsentRecord`, `McpBoundAgentSession`, `McpCapabilityPolicy`)**: Requires `IsServerVerified == true`, distinct valid `UserId`/`AgentId`/`TenantFamilyId` (blocking agent-as-user impersonation), and an active time-bounded (`<= 24h`) consent record bound to the exact `(UserId, AgentId, TenantFamilyId)` tuple. Intersects requested capabilities and scopes with explicit consent and the local synthetic allowlist (`McpScopes.LocalDemoScopes`), stripping private/admin/approval/publication privileges. Supports irreversible single-capability, session, and consent revocation.
- **Proposal workflow, mandatory independent human review & sanitized audit (`McpProposalWorkflow`)**: Stages `CreatePerson`, `UpdatePerson`, and `LinkRelationship` drafts as `PendingReview` with `RequiresIndependentHumanApproval = true`, `DirectWriteApplied = false`, and `PublishedToApprovedRecords = false`. `AttemptDirectWrite` always fails closed. `SubmitHumanReview` requires a server-verified independent human moderator in the same tenant, rejecting self-approval, proposing-agent identities, and automated agents; even `ApprovedForHandoff` never mutates approved family records. `GetSanitizedAuditLog` records only fixed reason codes, event kinds, timestamps, proposal IDs, and truncated SHA-256 actor hashes—never raw summaries, notes, prompt text, user IDs, paths, or exception details.
- **Encrypted local per-user draft storage (`EncryptedPerUserDraftStore`, `SeparatedPerUserDraftKeyProvider`)**: Uses AES-256-GCM (32-byte key, 12-byte fresh CSPRNG nonce per write, 16-byte tag) with per-user AAD binding (`familytree.mcp.drafts.v1:<sha256(userId)>`), separated per-user keys zeroized on delete/dispose, hashed filenames (`drafts-<sha256>.enc`) immune to path traversal, atomic temp-file replacement with flush-to-disk, `ResetUserDrafts` / `DeleteUserStorage` cryptographic erasure, and redacted errors on tampering, cross-user ciphertext swapping, or I/O failures.
- **Default-off HTTP transport security guard (`McpHttpTransportGuard`, `McpHttpTransportPolicy`)**: Pure policy validator disabled by default (`McpHttpTransportPolicy.DisabledDefault`). Enforces M02 + owner preconditions, TLS (`426`), exact non-wildcard/non-loopback `Host` allowlist (`403`), canonical `https://` `Origin` allowlist (`403`), verified distinct `(UserId, AgentId)` identity (`401`), and bounded per-principal fixed-window rate limiting with bounded principal table eviction (`429`).

## External & remote agent connection capability evaluation
| Client / host environment | Can reach local stdio `FamilyTree.Mcp`? | Supported today (v0.1.0, $0 spend) | Required before private / remote deployment |
|---|---|---|---|
| **VS Code / GitHub Copilot (local IDE)** | Yes, via workspace `.mcp.json` spawning local stdio process | Synthetic demo only (`familytree-fictional`); zero private data or publication | M02 `#9`/`#10`/`#12`/`#90` verified session binding + OS keyring / secure token broker |
| **GitHub Copilot CLI / local MCP hosts** | Yes, over local stdin/stdout | Synthetic demo only | Same M02 local session binding and consent store |
| **ChatGPT web / mobile (cloud-hosted)** | **No** — cloud chat sessions cannot connect to `localhost` or local stdio processes on a developer machine | Not connected; no public endpoint or tunnel is provisioned | Authenticated HTTPS remote MCP endpoint behind TLS, OAuth 2.1/OIDC + PKCE, exact `Host`/`Origin` allowlists (`McpHttpTransportGuard`), rate limiting, independent security review, and explicit owner hosting/cost approval |
| **GitHub.com Copilot web / cloud coding agents** | **No** — remote cloud sandboxes cannot reach a user's workstation loopback/stdio server | Not connected (repository CI only runs local stdio smoke inside the ephemeral runner) | Same authenticated HTTPS MCP deployment, scoped OIDC/JWT principal binding, and owner approval |
| **Third-party external MCP clients** | **No** (stdio is local-process-only) | Strictly blocked externally | Per-agent registration, explicit user consent per tenant, `McpHttpTransportGuard`, M02 moderation, and owner approval |

No cloud resources, tunnels, reverse proxies, or paid hosting are provisioned or authorized. Local stdio must never be bridged to the internet without full M02 authorization, TLS, exact Host/Origin validation, rate limiting, and owner approval.

## Authenticated/durable integration dependencies
| Dependency | Existing partial contract | MCP work still blocked |
|---|---|---|
| #107 | Default-off loopback private API composition for verified OIDC sessions and persisted membership; live provider, Windows ACL and enabled-private-mode integration remain unverified | Bind live MCP sessions to server-verified OIDC principals via `McpIdentityBinder`, pass family/branch-scoped authorization into private reads, and verify identical unknown/forbidden responses end-to-end. Do not treat MCP client metadata or `AgentId` as identity. |
| #117 | Partial durable person-mutation service with branch-scoped authorization, independent review and audit; private routes remain gated and end-to-end #107/session integration and broader mutation coverage remain outstanding | Only after #107 integration, wire `ApprovedForHandoff` proposals from `McpProposalWorkflow` into the durable moderation pipeline with an independent authenticated human approver, durable audit, and restart/revocation tests. Draft proposals must never mutate approved records directly. |

This MCP lane advances `#46` with full synthetic-boundary security controls, encrypted local per-user draft storage, proposal review/audit guardrails, default-off HTTP transport validation, and adversarial tests. Live private-family MCP access, real-record publication, and live remote HTTP endpoints remain strictly disabled until `#9`/`#10`/`#12`/`#90` plus `#107`/`#117` integrated acceptance, exact-head independent security review, and explicit owner approval; keep `#46` open until those end-to-end deployment gates pass.
