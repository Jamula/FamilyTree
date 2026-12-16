# Engineering Factory Shadow Delivery Controller (Issue #128)

This document describes the portable, policy-driven, read-only shadow delivery controller under [`tools/engineering-factory/`](../tools/engineering-factory/ONBOARDING.txt).

- **Product version:** `0.1.0` (frozen until private-family MVP acceptance).
- **Mode:** Strictly read-only shadow evaluation (`mutationsExecuted === 0`). No live dispatch, review approval, merge, deployment, MCP server, or credential addition is performed.
- **Cost guardrail:** `$0` incremental hosting spend; zero external npm dependencies; pure Node.js `.mjs` (no Python).
- **Zero-copy rollout alignment:** Shared live workflows belong in `Jamula/SoftwareFactory` behind full 40-character SHA pins; this package provides the isolated, independently verifiable shadow contract and replay harness for FamilyTree consumer acceptance (preserving reference head `1b871b76895f0d4943eda441a3295e843a127f58`).

## Architecture

| Module | Responsibility |
|---|---|
| `tools/engineering-factory/policy.mjs` | Versioned (`version: 1`) strict fail-closed per-repo policy schema and trusted default-branch loader (`loadTrustedPolicy`). Rejects unknown keys, fork/PR-head policies, unallowlisted repos, and non-zero spend limits. |
| `tools/engineering-factory/core.mjs` | Pure snapshot evaluator (`evaluate`), dependency graph/cycle detector (`analyzeDependencies`), fair dependency-aware dispatch planner (`planDispatch`), and deterministic reconcile state machine (`discover -> ready -> active -> review -> eligible -> merge -> verify_main -> unblock_next`). |
| `tools/engineering-factory/adapter.mjs` | Metadata-only read-only shadow event adapter (`createShadowEventAdapter`), burst/delivery deduplicator (`EventDeduplicator`), serialized per-repo runner (`SerializedRepoGate`), GET-only paginated GitHub metadata reader (`createGitHubMetadataReader`), and stubbed `ShadowMutationAdapter`. |
| `tools/engineering-factory/metrics.mjs` | Delivery metrics calculator (`computeDeliveryMetrics`) reporting `unknown` whenever verified inputs are absent, plus shadow-vs-hourly benchmark (`benchmarkShadowVsHourly`). |
| `tools/engineering-factory/cli.mjs` | Runnable CLI for `validate-policy`, synthetic `replay`, and strictly read-only `read-only-live` metadata evaluation. |

## Security Boundaries and Fail-Closed Rules

1. **Trusted policy provenance:** Policy is loaded only from `trusted-default-branch` on the target repository (`isFork !== true`) and matched against an explicit allowlist. Permissions are never inferred from repository names.
2. **Untrusted input isolation:** Pull request titles, bodies, comments, and labels are treated strictly as opaque untrusted data—never parsed as directives, never interpolated into shell commands, and never emitted into sanitized decision evidence.
3. **No untrusted PR checkout:** The metadata adapter reads JSON metadata via `GET` only and never checks out or executes untrusted PR code in a privileged context.
4. **Exact-head gates:** Required checks must match exact `head` SHA, trusted `appId`, `status === 'completed'`, and `conclusion === 'success'`. Independent `APPROVED` reviews must match exact `head` SHA from an allowlisted reviewer distinct from both `author` and `agent`; comments, dismissals, and `CHANGES_REQUESTED` block eligibility.
5. **No partial auto-close or silent bypass:** `acceptanceComplete !== true`, `threadsResolved !== true`, `securityClear !== true`, `mainHealthy !== true`, unknown/ambiguous coverage, unknown/exhausted budget, or rate limits all fail closed.

## GitHub Token, Event, and Automation Constraints

- **Cloud-agent API authorization:** GitHub's cloud-agent API currently requires a user-to-server token and does **not** support GitHub App installation tokens. This pilot adds zero PATs, zero user tokens, and zero new app scopes, and stubs all dispatch/mutation actions.
- **`GITHUB_TOKEN` event suppression:** Events triggered using `GITHUB_TOKEN` generally do not trigger subsequent GitHub Actions workflows (`workflow_dispatch` and `repository_dispatch` are exceptions, and fork/external PR workflows require approval). The controller never synthesizes approvals or passing check runs.
- **Native Copilot automations:** Native automations are repository-scoped, bounded by availability, permissions, and credit limits, and are not versioned in repository source control. None are enabled by this pilot.
- **No cross-repo credential sharing:** Every adopting repository configures its own isolated policy and tokens independently.
- **No ambient MCP access:** Stage 0 has no checked-in MCP server configuration. Any future opt-in requires an immutable pinned server, authenticated transport, explicit repository/tool allowlists, and the same trusted policy kill switch.

Official references:

- <https://docs.github.com/en/actions/concepts/security/github_token>
- <https://docs.github.com/en/actions/reference/security/secure-use>
- <https://docs.github.com/en/copilot/how-tos/use-copilot-agents/cloud-agent/use-cloud-agent-via-the-api>
- <https://docs.github.com/en/copilot/concepts/agent-capabilities/agent-powered-workflows-and-operations/about-automations>

## Repository Profiles and Portable Onboarding

Synthetic example profiles in `tools/engineering-factory/example-policies.json` are disabled by default (`mode: "disabled"`, `killSwitch: true`) and use fictional IDs:

- **FamilyTree (`example/family-tree`):** `main`, `squash`, `build-test`, `95/90` coverage targets, `maxActive: 1`, `$0` spend cap, and synthetic-only public fixtures (#120/#67/#90).
- **Family Hub (`example/family-hub`):** `trunk`, `merge`, exact-head independent `APPROVED` review, and production boundary gate (#81).
- **Spellbook (`example/spellbook`):** `main`, `squash`, existing coverage gates, and two-agent concurrency cap (`maxActive: 2`, #103).
- **Second non-.NET fixture (`example/rust-ledger`):** `main`, `rebase`, `cargo-clippy-test` and `ts-lint-unit` checks across `crates/` and `web/` owners (`maxActive: 2`).

### Staged Rollout

1. **Stage 0 — Synthetic shadow replay:** Run adversarial unit/replay tests and CLI dry-run with zero mutations. Reusable callers are blocked at the caller with `if: ${{ false }}`; the replay caller has no automatic PR trigger.
2. **Stage 1 — Owner-approved, repo-scoped read-only shadow:** Pin immutable full commit SHAs per repository on the trusted default branch (`mode: "shadow"`, `killSwitch: false` only after independent security review and green CI). Policy and authoritative runtime snapshots must both verify `maxSpendUsd: 0` and `estimatedSpendUsd: 0`.
3. **Stage 2 — Owner-approved repo-scoped dispatch/merge adapter:** Requires separate explicit owner approval, verified included quota/budget hard stops, and exact-head security review.
4. **Stage 3 — Independent pilot:** Validate measured metrics on one repository without global rollout.
5. **Stage 4 — Pinned template adoption:** Independent opt-in per repository with zero shared credentials.

## Verification Commands

```bash
node --test --experimental-test-coverage tests/engineering-factory/*.test.mjs
node tools/engineering-factory/cli.mjs validate-policy --policy tools/engineering-factory/example-policies.json
node tools/engineering-factory/cli.mjs replay --policy tools/engineering-factory/example-policies.json --fixture tools/engineering-factory/replay-fixture.json --repo example/family-tree --activate-shadow
```

## Metrics and Benchmark Honesty

Measured production baselines start as `unknown`. Missing timestamps, credit counts, or windows are always reported as `unknown`. The `< 2 min` shadow event response target and `10x` delivery improvement remain hypotheses until validated on live independently audited runs; synthetic replay comparisons never represent production claims.
