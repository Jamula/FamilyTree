# Engineering Factory Shadow Delivery Controller ([#128](https://github.com/Jamula/FamilyTree/issues/128))

This document describes the portable, policy-driven, read-only shadow delivery controller under [`tools/engineering-factory/`](../tools/engineering-factory/ONBOARDING.txt).

- **Product version:** `0.1.0` (frozen until private-family MVP acceptance).
- **Mode:** Strictly read-only shadow evaluation (`mutationsExecuted === 0`). No live dispatch, review approval, merge, deployment, MCP server, or credential addition is performed.
- **Cost guardrail:** `$0` incremental hosting spend; zero external npm dependencies; pure Node.js `.mjs` (no Python).
- **Zero-copy rollout alignment:** Shared live workflows belong in `Jamula/SoftwareFactory` behind full 40-character SHA pins; this package provides the isolated, independently verifiable shadow contract and replay harness for FamilyTree consumer acceptance (preserving reference head `1b871b76895f0d4943eda441a3295e843a127f58`).

## FamilyTree Consumer Readiness

Run `node tools/engineering-factory/cli.mjs readiness` from the repository root.
It statically validates checked-in consumer wiring offline, with no network,
mutations, or dependency additions. Use `--policy <path>` and
`--workflows <directory>` to inspect alternate local inputs; the checked-in
defaults are [`.github/softwarefactory-policy.json`](../.github/softwarefactory-policy.json)
and [`.github/workflows/`](../.github/workflows/).

Exit `0` means the expected disabled, pinned, zero-spend, read-only state is
intact, **not** that rollout is approved: `ok: true`, `ready: false`, and
`mutationsExecuted: 0`. Unsafe or missing wiring and invalid policy return
nonzero. The offline checker parses a strict YAML mapping subset (including
spaces before colons); a colon must be followed by whitespace or end-of-line.
Duplicate mappings, unsupported flow syntax, and malformed documents fail
closed. Block-scalar contents are opaque and cannot override the actual
trigger, job condition, or caller inputs; invalid block indentation and
misplaced document markers are rejected. Disabled caller inputs require
unquoted boolean `false`; quoted `"false"` and `'false'` are rejected.
The job condition accepts unquoted `false` or a GitHub expression evaluating
to `false` (`${{ false }}`), including a quoted expression. The JSON includes
`command: "readiness"`, `repository: "Jamula/FamilyTree"`, `policy` (disabled
mode, kill switch, spend cap, checks and coverage), `workflows` (each shadow caller has `enabled: false` and
`pinned: true`), `issueIntake` (disabled at rest on its own pin), and `blockers`. The checked-in policy has `mode: "disabled"`,
`killSwitch: true`, `maxSpendUsd: 0`, `build-test` (app ID `15368`), and
coverage targets `95` lines / `90` branches. The four shadow callers remain
full-SHA-pinned, `if: ${{ false }}`, and manual-only (`workflow_dispatch`).
They stay on `e4f970140a047d2231da93d0417f4841b87ea589` and are not upgraded
with the issue-intake caller. `issueIntake` is separate: it is pinned to the
reviewed commit that contains `reusable-issue-intake.yml`, and `enabled: false`
means the job `if` requires unset `FACTORY_ISSUE_INTAKE_ENABLED` plus a kill
switch that is not `true`. That report field does not mean the template input
`enabled` was rewritten. The caller is not manual-only; its issue and schedule
triggers do not start a job while the activation variable is unset:

All other workflow YAML is inspected for SoftwareFactory job or step callers,
regardless of filename, including flow mappings at the jobs root or individual
jobs and folded `uses` scalars. Flow comments are ignored without altering
quoted content. Quoted Unicode escapes are decoded; continuation values are
inspected and caller-position anchors or unresolved references fail closed.
Flow and block mapping keys also decode quoted escapes, including whole-document
flow mappings with optional document prefixes and YAML 1.1 or 1.2 directives;
duplicate decoded keys fail closed. Unsupported, malformed, or misplaced
directives fail closed. Tabs are accepted between keys and colons in caller
discovery.

| Caller | Checked-in state |
|---|---|
| `softwarefactory-shadow-replay` | No automatic PR trigger; no enablement input |
| `softwarefactory-automode-enqueue` | `enabled: false` |
| `softwarefactory-kpi-telemetry` | `enabled: false`; `share_with_software_factory: false` |
| `softwarefactory-board-pages` | `enabled: false` |
| `softwarefactory-issue-intake` | Disabled at rest. `uses` and `factory_ref` pin `8d29d6dd428dc6f79de28663191480a712c6af9c`. Activation variable remains unset. Policy `mode` stays `disabled` and `killSwitch` stays `true`. |

Readiness is an offline wiring check, not permission or a live-settings audit.
Repository ruleset `27853141` was observed with **0 approvals** and **no Merge
Queue**; it was not modified. The organization API returned `404`; do not infer
live organization Copilot settings from the profile or treat `404` as proof
that settings are disabled. The profile repository has no checked-in global
Copilot instructions; GitHub's native organization settings require
`admin:org` to inspect and are not supported in local clients. An authorized
organization admin must verify settings if required. The open organization
[guidelines PR Jamula/.github#2](https://github.com/Jamula/.github/pull/2) is
proposed documentation, not proof of live settings: it describes ruleset
`16162572` (default-branch PRs, zero required approvals, resolved threads,
squash-only, linear history, no force-push/deletion, automatic Copilot review
on pushes but not drafts, and generic/provider secret scanning). It describes
native coverage `98%` / zero drop when configured; required status checks and
Merge Queue are repository-specific. FamilyTree's stricter source `95/90`
gates and exact-head independent `APPROVED` review requirement still apply.
The organization's release guidance is also unmerged; publishing a Release is
not deployment. FamilyTree's product version remains `0.1.0` until owner
acceptance of the private-family MVP.

The organization billing API reported six organization-scoped budgets at `$0`
with prevention enabled (`ai_credits`, `sandbox`, `actions`, `codespaces`,
`packages`, `git_lfs`). No repository-scoped budget or explicit Copilot Premium
Requests budget was present in that response. This does not establish
FamilyTree-attributed included capacity, the intended App identity, isolated
credentials, or owner authorization; do not infer go from $0 budgets.

| Blocker | Owner | Action |
|---|---|---|
| `CONSUMER_DISABLED` | Jamula/FamilyTree owner | Keep wiring disabled; explicit owner approval, exact-head independent security approval, and upstream M01 plus Spellbook sequencing are required before any enablement. |
| `UPSTREAM_M01` | Jamula/SoftwareFactory owner | Wait for upstream M01 readiness and an independently reviewed, full-SHA-pinned consumer contract; see [Jamula/SoftwareFactory#36](https://github.com/Jamula/SoftwareFactory/issues/36). |
| `SPELLBOOK_SEQUENCE` | Jamula/Spellbook owner / owner coordinating rollout | Do not bypass Spellbook sequencing; confirm the owner-approved rollout order before enabling. |
| `ORG_SETTINGS_UNVERIFIED` | Jamula organization owner/admin | Do not infer live org Copilot settings from the profile; org API returned 404; an authorized admin must verify settings if they are required. |
| `PROVIDER_AUTHORIZATION_UNVERIFIED` | Jamula/FamilyTree owner / organization admin | Verify isolated credentials, FamilyTree-scoped authorization, and included quota/provider hard stops; $0 org budgets do not prove FamilyTree attribution or owner go. |

People prioritize and approve agent operations; trace decisions through issues,
PRs and tests. Preserve user/provider choice, low costs, and private or
synthetic-only data with no credentials. This command does not mutate settings
or credentials, dispatch, merge, or deploy, and does not edit upstream or
Spellbook. Tracking: [#128](https://github.com/Jamula/FamilyTree/issues/128),
[#120](https://github.com/Jamula/FamilyTree/issues/120),
[#130](https://github.com/Jamula/FamilyTree/pull/130),
[#156](https://github.com/Jamula/FamilyTree/pull/156), and
[Jamula/SoftwareFactory#36](https://github.com/Jamula/SoftwareFactory/issues/36).

## Architecture

| Module | Responsibility |
|---|---|
| `tools/engineering-factory/policy.mjs` | Versioned (`version: 1`) strict fail-closed per-repo policy schema and trusted default-branch loader (`loadTrustedPolicy`). Rejects unknown keys, fork/PR-head policies, unallowlisted repos, and non-zero spend limits. |
| `tools/engineering-factory/core.mjs` | Pure snapshot evaluator (`evaluate`), dependency graph/cycle detector (`analyzeDependencies`), fair dependency-aware dispatch planner (`planDispatch`), and deterministic reconcile state machine (`discover -> ready -> active -> review -> eligible -> merge -> verify_main -> unblock_next`). |
| `tools/engineering-factory/adapter.mjs` | Metadata-only read-only shadow event adapter (`createShadowEventAdapter`), burst/delivery deduplicator (`EventDeduplicator`), serialized per-repo runner (`SerializedRepoGate`), GET-only paginated GitHub metadata reader (`createGitHubMetadataReader`), and stubbed `ShadowMutationAdapter`. |
| `tools/engineering-factory/metrics.mjs` | Delivery metrics calculator (`computeDeliveryMetrics`) reporting `unknown` whenever verified inputs are absent, plus shadow-vs-hourly benchmark (`benchmarkShadowVsHourly`). |
| `tools/engineering-factory/cli.mjs` | Runnable CLI for offline `readiness`, `validate-policy`, synthetic `replay`, and strictly read-only `read-only-live` metadata evaluation. |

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
node tools/engineering-factory/cli.mjs readiness
node tools/engineering-factory/cli.mjs readiness --policy .github/softwarefactory-policy.json --workflows .github/workflows
node tools/engineering-factory/cli.mjs validate-policy --policy tools/engineering-factory/example-policies.json
node tools/engineering-factory/cli.mjs replay --policy tools/engineering-factory/example-policies.json --fixture tools/engineering-factory/replay-fixture.json --repo example/family-tree --activate-shadow
```

## Metrics and Benchmark Honesty

Measured production baselines start as `unknown`. Missing timestamps, credit counts, or windows are always reported as `unknown`. The `< 2 min` shadow event response target and `10x` delivery improvement remain hypotheses until validated on live independently audited runs; synthetic replay comparisons never represent production claims.
