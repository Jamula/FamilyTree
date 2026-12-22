# Engineering velocity and lean PR merge gates

This document records measured CI, review, and PR throughput metrics for FamilyTree (`#120`), documents exact-head CI optimizations in [`.github/workflows/ci.yml`](../.github/workflows/ci.yml), and captures the current repository and organization ruleset posture without weakening privacy, security, coverage, or `$0` hosting guardrails.

## 1. Preserved CI and merge guardrails

Every change to `.github/workflows/ci.yml` keeps all binding FamilyTree quality and security gates intact:

- **Stable required check context:** `build-test` remains the single required GitHub Actions check.
- **Merge queue compatibility:** If the owner enables the Squash Merge Queue separately, `merge_group: checks_requested` runs the same `build-test` job on the queue commit, with the same coverage gates. Dependency review remains on `pull_request`; queued runs are not subject to PR supersession cancellation. Verify that `build-test` is reported on the exact merge-group SHA before relying on the queue for onboarding.
- **Per-PR-only cancellation:** `concurrency` uses `group: ${{ github.workflow }}-${{ github.event.pull_request.number || github.ref }}` with `cancel-in-progress: ${{ github.event_name == 'pull_request' }}`, so superseded PR runs cancel automatically while `main` push runs and release workflows are never cancelled.
- **No skipped checks:** Draft PRs and docs-only changes execute the full `build-test` suite.
- **Security and policy checks preserved:** Full 40-character SHA-pinned Actions, `actions/dependency-review-action` (`fail-on-severity: high`), `.NET 11` SDK/TFM enforcement, `0.1.0` version freeze, Markdown case-sensitive link validator + negative tests, `$0` workflow policy check, process-level private API acceptance baseline, HTTP smoke, Aspire AppHost smoke, and local fictional MCP stdio handshake.
- **Fail-closed coverage gates preserved:** Missing-report check (`test -s coverage.cobertura.xml`), parser regression tests, `report-coverage.py` (repo-wide instrumented 90% line floor), and `report-component-coverage.py` (7-component distinct source-line 90% floor + complete branch measurements + staged 95%/90% reporting). The two coverage scripts were deliberately **not** consolidated because they measure distinct scopes (all instrumented assemblies vs. the 7 `src/FamilyTree.*` source components) and run in under 1 second combined.
- **Zero extra artifacts or paid services:** No artifact uploads, no paid Code Quality uploads, and no third-party CI dependencies.
- **Shadow delivery controller CI wiring (`#128`):** `build-test` now runs `node --test --experimental-test-coverage` across `tests/engineering-factory/*.test.mjs` using the preinstalled `ubuntu-latest` Node.js runtime (`66` tests, `$0` cost, zero added packages) and fails closed on missing, partial, or test-contaminated LCOV reports or any module / aggregate coverage below `95%` lines or `90%` branches across `tools/engineering-factory/**/*.mjs`.

## 2. Measured CI optimizations and exact-head equivalence

### Changes in `.github/workflows/ci.yml`

1. **Single restore + Release build for `FamilyTree.AcceptanceHarness`:** Restored in `Restore` and built with `--no-restore --configuration Release` in `Build`, eliminating the redundant implicit restore and separate build inside `Process-level private API acceptance baseline`.
2. **Direct Release binary execution for `AcceptanceHarness`, `FamilyTree.Tests`, and `FamilyTree.DevCert.Tests`:** Replaced `dotnet run --project ... --no-build` in the 4-prefix hostile environment acceptance loop and in `dotnet-coverage collect` with direct `dotnet <bin/Release/net11.0/*.dll>` invocation (matching `FamilyTree.DevGoogle.Tests.dll`). This removes repeated MSBuild project evaluations and prevents `dotnet-coverage` from instrumenting `dotnet` CLI wrapper processes.
3. **Job-level .NET CLI hygiene (`DOTNET_NOLOGO`, `DOTNET_CLI_TELEMETRY_OPTOUT`, `DOTNET_SKIP_FIRST_TIME_EXPERIENCE`):** Eliminates repeated first-time SDK banners and throwaway dev-cert initialization inside isolated `AcceptanceHarness` temporary `HOME` directories.
4. **Engineering-factory Node.js validation and fail-closed coverage gate:** Runs `node --test --experimental-test-coverage` on `tests/engineering-factory/*.test.mjs` with `--test-coverage-include='tools/engineering-factory/**/*.mjs'` and `--test-coverage-exclude='tests/**'`, enforcing `>=95%` lines and `>=90%` branches overall and for every discovered controller `.mjs` module (rejecting missing, empty, duplicate, or partial LCOV records).

### Local exact-head equivalence verification (`main` head `90d7753`, .NET `11.0.100`)

Measured back-to-back on the exact same commit (`90d7753`) before editing `.github/workflows/ci.yml`:

| Benchmark | Method A (`dotnet run --project`) | Method B (direct Release `.dll`) | Delta | Coverage / behavior equivalence |
|---|---:|---:|---:|---|
| `dotnet-coverage collect` (`Tests` + `DevCert.Tests` + `DevGoogle.Tests` + merge) | 53.89s | 42.79s | -11.10s (-20.6%) | Identical across all 7 source components: `96.4%` lines (`7101` lines), `86.6%` branches (`4715` conditions); `FamilyTree.Domain` `98.4%` (`1418` observations) |
| `FamilyTree.AcceptanceHarness` (single prefix invocation) | 5.82s | 1.87s | -3.95s (-67.9%) | Identical `PASS` / `UNACCEPTED` stdout; eliminates 4× MSBuild evaluation across hostile-env prefixes |
| `node --test --experimental-test-coverage` (`tools/engineering-factory/**/*.mjs`, excluding `tests/**`) | — | 0.65s – 2.29s | +0.65s – 2.29s | 66/66 tests pass; `100.00%` lines (`1,918/1,918`) and `96.70%` branches (`704/728`), every module `100.00%` lines / `92.59%–100.00%` branches |

Component-level source coverage comparison on `90d7753` (Method A vs. Method B):

| Component | Source lines | Method A line / branch | Method B line / branch | Exact match |
|---|---:|---:|---:|---|
| `FamilyTree.Domain` | 1,381 | 98.4% / 89.5% (1,985 cond.) | 98.4% / 89.5% (1,985 cond.) | Yes |
| `FamilyTree.Persistence` | 3,128 | 98.0% / 88.5% (1,178 cond.) | 98.0% / 88.5% (1,178 cond.) | Yes |
| `FamilyTree.Api` | 779 | 94.6% / 85.6% (396 cond.) | 94.6% / 85.6% (396 cond.) | Yes |
| `FamilyTree.Web` | 1,417 | 91.2% / 76.5% (962 cond.) | 91.2% / 76.5% (962 cond.) | Yes |
| `FamilyTree.Mcp` | 194 | 98.5% / 95.1% (102 cond.) | 98.5% / 95.1% (102 cond.) | Yes |
| `FamilyTree.ServiceDefaults` | 130 | 100.0% / 97.2% (72 cond.) | 100.0% / 97.2% (72 cond.) | Yes |
| `FamilyTree.SyntheticDemo` | 72 | 100.0% / 100.0% (20 cond.) | 100.0% / 100.0% (20 cond.) | Yes |

### Observed `ubuntu-latest` CI before/after comparison (`main` `90d7753` vs. PR `#138`)

| Metric (`ubuntu-latest` `build-test`) | Before (`main` Run `47596036251` on `90d7753`) | After Run 1 (PR `#138` Run `47597172101` on `a3fdc93`) | After Run 2 with Node LCOV gate (PR `#138` Run `47597771353` on `f8a4e17`) | Observed delta vs. before / post-`#115` median (`122.0s`) |
|---|---:|---:|---:|---|
| Total job execution (`started_at` → `completed_at`) | 118s (152s end-to-end) | 108s | 91s | -10s to -27s vs. `90d7753` (-14s to -31s / -11.5% to -25.4% vs. `122.0s` median) |
| `Process-level private API acceptance baseline` | 13s | 8s | 6s | -5s to -7s (-38.5% to -53.8%) |
| `Validate engineering-factory shadow controller tests and coverage` (Node `v24.22.3`) | Not run | 3s (tests only) | 2s (66/66 tests + fail-closed LCOV 95%/90% gate) | +2s (closes `#128` CI gate) |
| Cobertura overall source coverage (7 components) | `96.1%` (`7,101` lines) / `86.4%` (`4,715` cond.) | `96.1%` (`7,101` lines) / `86.4%` (`4,715` cond.) | `96.1%` (`7,101` lines) / `86.4%` (`4,715` cond.) | Exact match (`0.0%` diff) |
| Cobertura all instrumented assemblies | `95.9%` lines / `77.4%` branches | `95.9%` lines / `77.4%` branches | `95.9%` lines / `77.4%` branches | Exact match (`0.0%` diff) |

## 3. Observed GitHub Actions and PR velocity metrics

All figures below come directly from the GitHub Actions and Pull Request APIs for `Jamula/FamilyTree`, plus the 2026-11-24 baseline recorded in issue `#120`. No figures are fabricated or interpolated.

### GitHub Actions workflow durations (retained window: `2026-12-05T21:18Z` – `2026-12-06T02:09Z`)

| Workflow / cohort | Sample (`n` completed success) | Median | p95 | Min – Max | Cancelled | Notes |
|---|---:|---:|---:|---:|---:|---|
| `.NET 11 build and test` — Issue `#120` baseline (`2026-11-24`) | Recorded range | — | — | 84s – 108s | — | Pre-`#115`/`#127` historical note in `#120`; raw Nov runs aged out of Actions API |
| `.NET 11 build and test` — All retained runs | 35 (3 failed) | 106.0s | 136.6s | 76s – 189s | 0 | `pull_request` + `push` (`main`) combined |
| `.NET 11 build and test` — `pull_request` runs | 22 (1 failed) | 108.0s | 129.7s | 76s – 130s | 0 | Per-PR concurrency enabled; local batching avoided superseded pushes in this window |
| `.NET 11 build and test` — `push` (`main`) runs | 13 (2 failed) | 103.0s | 166.8s | 82s – 189s | 0 | Zero `main` cancellations (`cancel-in-progress` is false on `push`) |
| `.NET 11 build and test` — Pre-`#115` merge (`2026-12-05`) | 22 | 97.5s | 110.0s | 76s – 121s | 0 | Before `DevCert.Tests` / `DevGoogle.Tests` / 95/90 staged reporting |
| `.NET 11 build and test` — Post-`#115`/`#127` merge (`2026-12-06`, pre-this-PR) | 13 | 122.0s | 166.8s | 96s – 189s | 0 | Includes `DevCert.Tests` + `DevGoogle.Tests` + 4-prefix `AcceptanceHarness` rebuild |
| `Copilot` PR review (`dynamic/agents/copilot-pull-request-reviewer`) | 8 | 272.5s (~4.5m) | 454.4s (~7.6m) | 104s – 529s | 0 | Critical-path wall-clock bottleneck on PRs |
| `CodeQL` (Code Scanning) | 41 (1 failed) | 118.0s | 138.0s | 87s – 149s | 0 | Retained window `2026-12-03` – `2026-12-06` |
| `CodeQL - Code Quality` | 40 (1 failed) | 111.0s | 134.1s | 89s – 137s | 0 | Runs in parallel with `build-test` |
| `Automatic Dependency Submission` | 42 | 41.0s | 52.8s | 32s – 55s | 0 | Runs in parallel with `build-test` |

#### Step breakdown on `main` head `90d7753` (Run `47596036251`, total job `118s`, end-to-end `152s`)

- `Restore`: 11s
- `Build`: 20s
- `Process-level private API acceptance baseline`: 13s (included redundant restore/build + 4× `dotnet run`)
- `Restore local tools`: 2s
- `Domain assertions and local coverage`: 32s (included 2× `dotnet run` inside `dotnet-coverage collect`)
- `Coverage reporter parser regression tests` + `Per-assembly coverage reporter regression tests`: 4s
- `HTTP smoke with synthetic data and fail-closed APIs`: 6s
- `One-command Aspire AppHost smoke`: 15s (includes Debug AppHost build required by Aspire launcher)
- `Local fictional MCP protocol handshake`: 1s
- Coverage enforcement + staged 95/90 reporting (4 steps): 1s combined

### Merged PR throughput and review rounds (`#36` – `#132`, `n = 80` merged PRs)

Because 12 PRs opened on `2026-11-24`/`2026-11-25` sat parked across an 11-day repository hiatus before merging on `2026-12-05`/`2026-12-06`, post-`#121` cohorts are reported both **with** and **without** the hiatus backlog so dwell time is never obscured:

| PR cohort | Sample (`n`) | PR age median | PR age p95 | Total reviews/PR median (p95) | Copilot reviews/PR median (p95) |
|---|---:|---:|---:|---:|---:|
| All merged PRs (`#36` – `#132`) | 80 | 13.7 min | 16,816.7 min | 3 (13.2) | 2 (6.0) |
| Pre-`#121` (merged before `2026-11-25T01:25Z`) | 60 | 8.6 min | 508.6 min | 3 (13.2) | 2 (7.0) |
| Post-`#121` — all (includes 11-day hiatus backlog) | 20 | 15,640.5 min (~10.9d) | 17,068.7 min (~11.9d) | 4.5 (11.7) | 2 (4.0) |
| Post-`#121` — excluding 11-day hiatus backlog (`#113, #116, #119, #121, #125, #130, #131, #132`) | 8 | 103.4 min | 1,164.6 min | 1 (5.2) | 1 (2.3) |
| Parked Nov 24–25 PRs merged Dec 5–6 (`#104, #107, #108, #111, #112, #115, #117, #122, #123, #124, #127, #129`) | 12 | 16,238.1 min (~11.3d) | 17,069.8 min (~11.9d) | 7 (17.3) | 2.5 (4.0) |
| Fresh Dec 5–6 PRs under `#121` discipline (`#130, #131, #132`) | 3 | 3.2 min | 15.3 min | 1 (1.0) | 1 (1.0) |

### Explicit unknowns and measurement limits

- **Pre-`2026-12-05` raw Actions runs:** Only 39 `.NET 11 build and test` runs (`2026-12-05` – `2026-12-06`) and 11 `Copilot` review runs are currently returned by the GitHub Actions API. Earlier November CI numbers rely on the contemporary baseline logged in `#120`.
- **True agent idle time:** GitHub PR metadata (`createdAt`, `mergedAt`, `reviews`) does not record when an agent session went idle versus when a PR was intentionally paused for human review or the Nov 25 – Dec 5 hiatus. Rather than fabricating an idle-time figure, idle intervals remain **unknown** until event-level timestamps are captured by the read-only shadow controller (`tools/engineering-factory/metrics.mjs`).
- **Job splitting decision:** `build-test` executes sequentially in ~1.5–2 minutes on one free `ubuntu-latest` runner. Splitting into multiple parallel jobs would duplicate runner setup, checkout, `.NET 11` installation, NuGet restore, and Release build across jobs—or require artifact upload/download (which adds storage/cost risk flagged by `scripts/verify-zero-cost.py`)—so keeping a single `build-test` job remains faster, simpler, and `$0`.

## 4. Repository and organization ruleset posture

Verified live via GitHub API on `2026-12-06` (read-only inspection; no rulesets modified in code or automation):

| Scope | Ruleset | Key active settings |
|---|---|---|
| Repository (`Jamula/FamilyTree`) | `Default-Branch-Ruleset` (`id: 27853141`) | `copilot_code_review`: `review_on_push: false`, `review_draft_pull_requests: false`; `pull_request`: `required_approving_review_count: 0`, `dismiss_stale_reviews_on_push: true`, `required_review_thread_resolution: true`, `allowed_merge_methods: ["squash"]`; `required_status_checks`: `build-test` (`integration_id: 15368`, `strict: false`); `code_scanning`: CodeQL (`medium_or_higher`, `errors_and_warnings`); `code_coverage`: `minimum_coverage: 90`, `max_coverage_drop: 5`; `require_secret_scanning_alert_resolution`: `provider_patterns`. |
| Organization (`Jamula`) | `Default-Org-Ruleset` (`id: 16162572`) | `copilot_code_review`: `review_on_push: true`, `review_draft_pull_requests: false`; `require_secret_scanning_alert_resolution`: `generic_patterns` + `provider_patterns`; `pull_request`: `required_approving_review_count: 0`, `required_review_thread_resolution: true`, `allowed_merge_methods: ["squash"]`. |

### Operational recommendations for owner/admin (manual application only)

- **Repository Copilot review-on-push is already `false`**, while the inherited organization ruleset currently enforces `review_on_push: true` for non-draft PRs (and skips draft PRs). Because both rulesets skip draft PRs (`review_draft_pull_requests: false`), **keeping WIP PRs in draft and batching local fixes before marking ready** is the primary lever that eliminates duplicate Copilot review rounds without modifying organization-wide rules.
- **Explicit exact-head Copilot review fallback:** As verified in `#120`, the standard reviewer-request connector does not always trigger a fresh Copilot review on an updated head; use `POST /repos/{owner}/{repo}/pulls/{pull_number}/copilot-code-review` or the GitHub UI (**Reviewers → Copilot → Re-request review**) and confirm the resulting review `commit_id` matches the exact PR head SHA before merge.
- **Future hardening options (owner/admin decision only):** When moving from solo-owner M02 development to multi-maintainer M03 operation, consider enabling `required_approving_review_count >= 1` (paired with exact-head independent `APPROVED` review) and GitHub's Squash Merge Queue in repository ruleset `27853141`. Do not modify organization-wide rulesets or weaken CodeQL, secret scanning, thread resolution, coverage, or `build-test`.
