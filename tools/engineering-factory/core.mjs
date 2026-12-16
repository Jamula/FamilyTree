// Pure deterministic shadow evaluator and delivery reconcile state machine.
// This module never reads from or mutates GitHub, never executes untrusted PR
// code, and treats PR comments/labels strictly as opaque untrusted data.

import {
  hasExactKeys,
  isNonEmptyText,
  isNonNegativeInt,
  isPlainObject,
  isPositiveInt,
  isSha40,
  isUnique,
  isValidRepoPath,
  normalizeIdentity,
  validatePolicy,
  validPolicy
} from './policy.mjs';

export { validatePolicy, validPolicy };

export const STAGES = Object.freeze([
  'discover',
  'ready',
  'active',
  'review',
  'eligible',
  'merge',
  'verify_main',
  'unblock_next'
]);

const REVIEW_STATES = Object.freeze(['APPROVED', 'CHANGES_REQUESTED', 'COMMENTED', 'DISMISSED']);

const blockedResult = (reason, extra = {}) =>
  Object.freeze({
    state: 'blocked',
    reason,
    shadow: true,
    ...extra
  });

const eligibleResult = (extra = {}) =>
  Object.freeze({
    state: 'eligible',
    reason: 'SHADOW_ELIGIBLE',
    shadow: true,
    ...extra
  });

export function makeIdempotencyKey(repository, itemId, head) {
  if (!isNonEmptyText(repository) || !isPositiveInt(itemId) || !isSha40(head)) {
    return null;
  }
  return `${repository}#${itemId}@${head}`;
}

export function computeBackoffMs(attempt, baseMs = 5_000, maxMs = 300_000) {
  if (!isNonNegativeInt(attempt) || !isPositiveInt(baseMs) || !isPositiveInt(maxMs)) {
    return maxMs > 0 && Number.isSafeInteger(maxMs) ? maxMs : 300_000;
  }
  const scaled = baseMs * 2 ** Math.min(attempt, 20);
  return Math.min(scaled, maxMs);
}

// Sanitize emitted evidence: allow only structured non-PII identifiers, counts,
// booleans, and commit SHAs. PR comments, bodies, and labels are explicitly dropped.
export function sanitizeEvidence(snapshot) {
  if (!isPlainObject(snapshot)) {
    return Object.freeze({ untrustedDataIgnored: true });
  }
  return Object.freeze({
    repository: isNonEmptyText(snapshot.repository) ? snapshot.repository : 'unknown',
    issue: isPositiveInt(snapshot.issue) ? snapshot.issue : null,
    pr: isPositiveInt(snapshot.pr) ? snapshot.pr : null,
    head: isSha40(snapshot.head) ? snapshot.head : null,
    base: isSha40(snapshot.base) ? snapshot.base : null,
    checkCount: Array.isArray(snapshot.checks) ? snapshot.checks.length : 0,
    reviewCount: Array.isArray(snapshot.reviews) ? snapshot.reviews.length : 0,
    dependencyCount: Array.isArray(snapshot.dependencies) ? snapshot.dependencies.length : 0,
    untrustedDataIgnored: true
  });
}

function ownerMatchesPath(owners, path) {
  return owners.some(
    owner =>
      path === owner.prefix ||
      path.startsWith(owner.prefix.endsWith('/') ? owner.prefix : `${owner.prefix}/`)
  );
}

// Analyze explicit dependency graph across items and detect cycles or missing/unaccepted edges.
export function analyzeDependencies(items) {
  if (!Array.isArray(items)) {
    return Object.freeze({
      valid: false,
      cycles: Object.freeze([]),
      blockedBy: Object.freeze({}),
      readyIssues: Object.freeze([]),
      error: 'INVALID_DEPENDENCY_GRAPH'
    });
  }

  const byIssue = new Map();
  for (const item of items) {
    if (!isPlainObject(item) || !isPositiveInt(item.issue) || byIssue.has(item.issue)) {
      return Object.freeze({
        valid: false,
        cycles: Object.freeze([]),
        blockedBy: Object.freeze({}),
        readyIssues: Object.freeze([]),
        error: 'INVALID_DEPENDENCY_GRAPH'
      });
    }
    byIssue.set(item.issue, item);
  }

  const adjacency = new Map();
  const blockedBy = {};
  for (const [issue, item] of byIssue.entries()) {
    const deps = item.dependencies;
    if (!Array.isArray(deps)) {
      return Object.freeze({
        valid: false,
        cycles: Object.freeze([]),
        blockedBy: Object.freeze({}),
        readyIssues: Object.freeze([]),
        error: 'INVALID_DEPENDENCY_GRAPH'
      });
    }
    const edges = [];
    const unmet = [];
    for (const dep of deps) {
      if (!hasExactKeys(dep, ['issue', 'accepted']) || !isPositiveInt(dep.issue) || typeof dep.accepted !== 'boolean') {
        return Object.freeze({
          valid: false,
          cycles: Object.freeze([]),
          blockedBy: Object.freeze({}),
          readyIssues: Object.freeze([]),
          error: 'INVALID_DEPENDENCY_GRAPH'
        });
      }
      edges.push(dep.issue);
      const target = byIssue.get(dep.issue);
      const targetAccepted = target ? dep.accepted === true && target.acceptanceComplete === true : dep.accepted === true;
      if (!targetAccepted || dep.issue === issue) {
        unmet.push(dep.issue);
      }
    }
    adjacency.set(issue, edges);
    blockedBy[issue] = Object.freeze(unmet);
  }

  // 3-color DFS cycle detection: 0 = unvisited, 1 = visiting, 2 = visited.
  const color = new Map();
  const stack = [];
  const cycles = [];
  const cycleSet = new Set();

  function dfs(node) {
    color.set(node, 1);
    stack.push(node);
    const neighbors = adjacency.get(node) ?? [];
    for (const next of neighbors) {
      if (next === node) {
        const key = `${node}->${node}`;
        if (!cycleSet.has(key)) {
          cycleSet.add(key);
          cycles.push(Object.freeze([node, node]));
        }
        continue;
      }
      if (!adjacency.has(next)) {
        continue;
      }
      const nextColor = color.get(next) ?? 0;
      if (nextColor === 1) {
        const idx = stack.indexOf(next);
        const cycle = [...stack.slice(idx), next];
        const key = cycle.join('->');
        if (!cycleSet.has(key)) {
          cycleSet.add(key);
          cycles.push(Object.freeze(cycle));
        }
      } else if (nextColor === 0) {
        dfs(next);
      }
    }
    stack.pop();
    color.set(node, 2);
  }

  for (const issue of byIssue.keys()) {
    if ((color.get(issue) ?? 0) === 0) {
      dfs(issue);
    }
  }

  const cycleNodes = new Set(cycles.flat());
  const readyIssues = [];
  for (const issue of byIssue.keys()) {
    if (!cycleNodes.has(issue) && blockedBy[issue].length === 0) {
      readyIssues.push(issue);
    }
  }

  return Object.freeze({
    valid: cycles.length === 0,
    cycles: Object.freeze(cycles),
    blockedBy: Object.freeze(blockedBy),
    readyIssues: Object.freeze(readyIssues),
    error: cycles.length > 0 ? 'DEPENDENCY_CYCLE' : null
  });
}

// Evaluate a single normalized snapshot against policy.
// All evidence is intentionally required; absent or ambiguous evidence fails closed.
export function evaluate(policy, s, options = {}) {
  if (!validPolicy(policy)) return blockedResult('INVALID_POLICY');

  const allowlist = options.repositoryAllowlist ?? policy.repositoryAllowlist;
  if (
    !isPlainObject(s) ||
    s.policySource !== 'trusted-default-branch' ||
    s.repository !== policy.repository ||
    s.isFork === true
  ) {
    return blockedResult('UNTRUSTED_POLICY');
  }
  if (
    allowlist !== undefined &&
    (!Array.isArray(allowlist) || !allowlist.includes(policy.repository))
  ) {
    return blockedResult('REPOSITORY_NOT_ALLOWLISTED');
  }

  if (policy.mode !== 'shadow' || policy.killSwitch) return blockedResult('STOPPED');

  if (
    !isPositiveInt(s.issue) ||
    !isPositiveInt(s.pr) ||
    !isSha40(s.head) ||
    !isSha40(s.observedHead) ||
    !isSha40(s.base) ||
    !isSha40(s.observedBase)
  ) {
    return blockedResult('INVALID_IDENTITY');
  }

  if (s.head !== s.observedHead || s.base !== s.observedBase || s.baseBranch !== policy.defaultBranch) {
    return blockedResult('STALE_HEAD_OR_BASE');
  }

  if (s.rateLimited !== false) return blockedResult('RATE_LIMIT_OR_UNKNOWN');

  if (
    !Number.isFinite(s.remainingCredits) ||
    s.remainingCredits <= 0 ||
    s.remainingCredits > policy.creditLimit ||
    !isNonNegativeInt(s.activeCount) ||
    s.activeCount >= policy.maxActive
  ) {
    return blockedResult('BUDGET_OR_CONCURRENCY');
  }

  if (
    !Number.isFinite(s.estimatedSpendUsd) ||
    s.estimatedSpendUsd !== 0 ||
    s.estimatedSpendUsd > policy.maxSpendUsd
  ) {
    return blockedResult('BUDGET_OR_CONCURRENCY');
  }

  if (s.providerReady !== true) return blockedResult('PROVIDER_UNKNOWN');

  if (!policy.riskClasses.includes(s.risk) || !Number.isSafeInteger(s.priority)) {
    return blockedResult('RISK_OR_PRIORITY_UNKNOWN');
  }
  if (
    policy.priorities &&
    (s.priority < policy.priorities.min || s.priority > policy.priorities.max)
  ) {
    return blockedResult('RISK_OR_PRIORITY_UNKNOWN');
  }

  if (
    !Array.isArray(s.paths) ||
    s.paths.length === 0 ||
    !s.paths.every(isValidRepoPath) ||
    s.paths.some(path => !ownerMatchesPath(policy.owners, path))
  ) {
    return blockedResult('PATH_OWNERSHIP_UNKNOWN');
  }

  if (
    !Array.isArray(s.dependencies) ||
    s.dependencies.some(
      dep =>
        !hasExactKeys(dep, ['issue', 'accepted']) ||
        !isPositiveInt(dep.issue) ||
        dep.issue === s.issue ||
        dep.accepted !== true
    )
  ) {
    return blockedResult('DEPENDENCIES_BLOCKED');
  }

  if (s.acceptanceComplete !== true) return blockedResult('ACCEPTANCE_INCOMPLETE');

  if (s.baseCompatible !== true || s.mainHealthy !== true) {
    return blockedResult('BASE_OR_MAIN_UNHEALTHY');
  }

  if (s.threadsResolved !== true || s.securityClear !== true) {
    return blockedResult('THREADS_OR_SECURITY_UNKNOWN');
  }

  if (
    !hasExactKeys(s.coverage, ['head', 'line', 'branch', 'complete']) ||
    s.coverage.head !== s.head ||
    s.coverage.complete !== true ||
    !Number.isFinite(s.coverage.line) ||
    !Number.isFinite(s.coverage.branch) ||
    s.coverage.line < policy.coverage.line ||
    s.coverage.branch < policy.coverage.branch ||
    s.coverage.line > 100 ||
    s.coverage.branch > 100
  ) {
    return blockedResult('COVERAGE_INCOMPLETE');
  }

  if (
    !Array.isArray(s.checks) ||
    s.checks.some(check => !hasExactKeys(check, ['name', 'head', 'appId', 'status', 'conclusion'])) ||
    policy.checks.some(required => {
      const matches = s.checks.filter(check => check.name === required.name);
      return (
        matches.length !== 1 ||
        matches[0].head !== s.head ||
        matches[0].appId !== required.appId ||
        matches[0].status !== 'completed' ||
        matches[0].conclusion !== 'success'
      );
    })
  ) {
    return blockedResult('CHECKS_INCOMPLETE');
  }

  if (!Array.isArray(s.reviews) || !isNonEmptyText(s.author) || !isNonEmptyText(s.agent)) {
    return blockedResult('REVIEW_MISSING');
  }

  // A later comment or dismissal does not establish that an earlier request was cleared.
  const allowedReviewers = policy.reviewers.map(normalizeIdentity);
  const authorId = normalizeIdentity(s.author);
  const agentId = normalizeIdentity(s.agent);
  if (
    s.reviews.some(
      review =>
        !hasExactKeys(review, ['reviewer', 'head', 'state']) ||
        !isNonEmptyText(review.reviewer) ||
        !isSha40(review.head) ||
        !REVIEW_STATES.includes(review.state)
    ) ||
    !isUnique(s.reviews.map(review => normalizeIdentity(review.reviewer))) ||
    s.reviews.some(review => review.state !== 'APPROVED') ||
    !s.reviews.some(
      review =>
        allowedReviewers.includes(normalizeIdentity(review.reviewer)) &&
        normalizeIdentity(review.reviewer) !== authorId &&
        normalizeIdentity(review.reviewer) !== agentId &&
        review.head === s.head &&
        review.state === 'APPROVED'
    )
  ) {
    return blockedResult('REVIEW_MISSING');
  }

  return eligibleResult();
}

// Fair, dependency-aware dispatch planner. Never exceeds policy.maxActive,
// never dispatches duplicate work for an active claim or idempotency key,
// and never dispatches when stopped, rate-limited, or over budget.
export function planDispatch(policy, items, runtimeState = {}, nowMs = 0) {
  if (!validPolicy(policy)) {
    return Object.freeze({ ok: false, reason: 'INVALID_POLICY', dispatches: Object.freeze([]), skipped: Object.freeze([]) });
  }
  if (policy.mode !== 'shadow' || policy.killSwitch) {
    return Object.freeze({ ok: false, reason: 'STOPPED', dispatches: Object.freeze([]), skipped: Object.freeze([]) });
  }
  if (runtimeState.rateLimited === true || runtimeState.rateLimited === undefined) {
    return Object.freeze({ ok: false, reason: 'RATE_LIMIT_OR_UNKNOWN', dispatches: Object.freeze([]), skipped: Object.freeze([]) });
  }
  if (
    !Number.isFinite(runtimeState.remainingCredits) ||
    runtimeState.remainingCredits <= 0 ||
    runtimeState.remainingCredits > policy.creditLimit ||
    !Number.isFinite(runtimeState.estimatedSpendUsd) ||
    runtimeState.estimatedSpendUsd !== 0 ||
    runtimeState.estimatedSpendUsd > policy.maxSpendUsd
  ) {
    return Object.freeze({ ok: false, reason: 'BUDGET_OR_CONCURRENCY', dispatches: Object.freeze([]), skipped: Object.freeze([]) });
  }
  if (runtimeState.providerReady !== true) {
    return Object.freeze({ ok: false, reason: 'PROVIDER_UNKNOWN', dispatches: Object.freeze([]), skipped: Object.freeze([]) });
  }

  const graph = isPlainObject(runtimeState.dependencyGraph) && Array.isArray(runtimeState.dependencyGraph.readyIssues)
    ? runtimeState.dependencyGraph
    : analyzeDependencies(items);
  if (!graph.valid) {
    return Object.freeze({
      ok: false,
      reason: graph.error,
      cycles: graph.cycles,
      dispatches: Object.freeze([]),
      skipped: Object.freeze([])
    });
  }

  const activeClaims = isPlainObject(runtimeState.activeClaims) ? runtimeState.activeClaims : {};
  const processedKeys = new Set(Array.isArray(runtimeState.processedKeys) ? runtimeState.processedKeys : []);
  const recoveredOrphans = [];
  const liveActiveIssues = new Set();

  for (const [issueKey, claim] of Object.entries(activeClaims)) {
    const issueNum = Number(issueKey);
    if (!isPlainObject(claim) || !isPositiveInt(issueNum)) continue;
    if (Number.isFinite(claim.leaseExpiresAtMs) && claim.leaseExpiresAtMs <= nowMs) {
      recoveredOrphans.push(
        Object.freeze({
          issue: issueNum,
          reason: 'ORPHAN_LEASE_EXPIRED',
          retryAfterMs: computeBackoffMs(isNonNegativeInt(claim.attempts) ? claim.attempts : 0)
        })
      );
    } else {
      liveActiveIssues.add(issueNum);
    }
  }

  // Reconcile authoritative activeCount with claim ledger; fail closed if activeCount is invalid.
  let authoritativeActive = liveActiveIssues.size;
  if (Object.hasOwn(runtimeState, 'activeCount')) {
    if (!isNonNegativeInt(runtimeState.activeCount)) {
      return Object.freeze({ ok: false, reason: 'BUDGET_OR_CONCURRENCY', dispatches: Object.freeze([]), skipped: Object.freeze([]) });
    }
    authoritativeActive = Math.max(liveActiveIssues.size, runtimeState.activeCount);
  }

  let slots = Math.max(0, policy.maxActive - authoritativeActive);
  const dispatches = [];
  const skipped = [];

  // Fair ordering: lower priority number first, then oldest queuedAtMs, then issue number.
  const candidates = [...items].sort((a, b) => {
    const prioDiff = (Number.isSafeInteger(a.priority) ? a.priority : Number.MAX_SAFE_INTEGER) -
      (Number.isSafeInteger(b.priority) ? b.priority : Number.MAX_SAFE_INTEGER);
    if (prioDiff !== 0) return prioDiff;
    const queueDiff = (Number.isFinite(a.queuedAtMs) ? a.queuedAtMs : 0) -
      (Number.isFinite(b.queuedAtMs) ? b.queuedAtMs : 0);
    if (queueDiff !== 0) return queueDiff;
    return a.issue - b.issue;
  });

  for (const item of candidates) {
    if (item.stage === 'done' && item.acceptanceComplete === true) {
      continue;
    }
    if (item.stage === 'done' && item.acceptanceComplete !== true) {
      skipped.push(Object.freeze({ issue: item.issue, reason: 'ACCEPTANCE_INCOMPLETE' }));
      continue;
    }
    if (!graph.readyIssues.includes(item.issue)) {
      skipped.push(Object.freeze({ issue: item.issue, reason: 'DEPENDENCIES_BLOCKED' }));
      continue;
    }
    if (liveActiveIssues.has(item.issue)) {
      skipped.push(Object.freeze({ issue: item.issue, reason: 'DUPLICATE_AGENT_WORK' }));
      continue;
    }
    if (isSha40(item.head)) {
      const key = makeIdempotencyKey(policy.repository, item.issue, item.head);
      if (key && processedKeys.has(key)) {
        skipped.push(Object.freeze({ issue: item.issue, reason: 'DUPLICATE_IDEMPOTENCY_KEY', idempotencyKey: key }));
        continue;
      }
    }
    if (slots <= 0) {
      skipped.push(Object.freeze({ issue: item.issue, reason: 'CONCURRENCY_LIMIT' }));
      continue;
    }
    slots -= 1;
    dispatches.push(
      Object.freeze({
        issue: item.issue,
        stage: 'ready',
        plannedAction: 'SHADOW_DISPATCH_CANDIDATE',
        executed: false,
        shadow: true
      })
    );
  }

  return Object.freeze({
    ok: true,
    reason: 'SHADOW_DISPATCH_PLANNED',
    shadow: true,
    executed: false,
    dispatches: Object.freeze(dispatches),
    skipped: Object.freeze(skipped),
    recoveredOrphans: Object.freeze(recoveredOrphans)
  });
}

// Deterministic per-repository reconcile state machine covering:
// discover -> ready -> active -> review -> eligible -> merge -> verify_main -> unblock_next
export function reconcileRepository(policy, repoSnapshot, runtimeState = {}, nowMs = 0) {
  const baseDecision = (stage, reason, extra = {}) =>
    Object.freeze({
      repository: isPlainObject(policy) && isNonEmptyText(policy.repository) ? policy.repository : 'unknown',
      stage,
      reason,
      shadow: true,
      executed: false,
      mutationsExecuted: 0,
      ...extra
    });

  if (!validPolicy(policy)) {
    return baseDecision('discover', 'INVALID_POLICY');
  }
  if (!isPlainObject(repoSnapshot) || repoSnapshot.policySource !== 'trusted-default-branch' || repoSnapshot.isFork === true) {
    return baseDecision('discover', 'UNTRUSTED_POLICY');
  }
  if (repoSnapshot.repository !== policy.repository) {
    return baseDecision('discover', 'UNTRUSTED_POLICY');
  }
  const allowlist = repoSnapshot.repositoryAllowlist ?? policy.repositoryAllowlist;
  if (allowlist !== undefined && (!Array.isArray(allowlist) || !allowlist.includes(policy.repository))) {
    return baseDecision('discover', 'REPOSITORY_NOT_ALLOWLISTED');
  }
  if (policy.mode !== 'shadow' || policy.killSwitch) {
    return baseDecision('discover', 'STOPPED');
  }

  // Serialized per-repository reconcile lock: concurrent reconcile fails closed.
  const activeLocks = isPlainObject(runtimeState.repoLocks) ? runtimeState.repoLocks : {};
  if (activeLocks[policy.repository] === true) {
    return baseDecision('discover', 'CONCURRENT_RECONCILE_IN_PROGRESS', {
      retryAfterMs: computeBackoffMs(isNonNegativeInt(runtimeState.lockAttempts) ? runtimeState.lockAttempts : 0)
    });
  }

  if (repoSnapshot.rateLimited !== false) {
    return baseDecision('discover', 'RATE_LIMIT_OR_UNKNOWN', {
      retryAfterMs: computeBackoffMs(isNonNegativeInt(runtimeState.rateLimitAttempts) ? runtimeState.rateLimitAttempts : 0)
    });
  }

  if (repoSnapshot.mainHealthy !== true) {
    return baseDecision('verify_main', 'MAIN_VERIFICATION_FAILED', {
      haltMerges: true
    });
  }

  const items = Array.isArray(repoSnapshot.items) ? repoSnapshot.items : [];
  const graph = analyzeDependencies(items);
  if (!graph.valid) {
    return baseDecision('discover', graph.error, { cycles: graph.cycles });
  }

  const processedKeys = new Set(Array.isArray(runtimeState.processedKeys) ? runtimeState.processedKeys : []);
  const activeClaims = isPlainObject(runtimeState.activeClaims) ? runtimeState.activeClaims : {};
  const decisions = [];
  let mergeReserved = runtimeState.mergeInFlight === true;
  const newlyVerifiedIssues = new Set();

  for (const item of items) {
    const evidence = sanitizeEvidence({ ...item, repository: policy.repository });

    // Partial completion must never auto-close or mark verified.
    if (item.lifecycle === 'closing' && item.acceptanceComplete !== true) {
      decisions.push(
        Object.freeze({
          issue: item.issue,
          pr: item.pr ?? null,
          stage: 'review',
          reason: 'ACCEPTANCE_INCOMPLETE',
          plannedAction: 'BLOCK_AUTO_CLOSE',
          executed: false,
          shadow: true,
          evidence
        })
      );
      continue;
    }

    // Post-merge main verification -> unblock downstream items.
    if (item.lifecycle === 'merged') {
      if (item.mainVerified === true && item.acceptanceComplete === true) {
        newlyVerifiedIssues.add(item.issue);
        decisions.push(
          Object.freeze({
            issue: item.issue,
            pr: item.pr ?? null,
            stage: 'verify_main',
            reason: 'MAIN_VERIFIED',
            plannedAction: 'UNBLOCK_DOWNSTREAM',
            executed: false,
            shadow: true,
            evidence
          })
        );
      } else {
        decisions.push(
          Object.freeze({
            issue: item.issue,
            pr: item.pr ?? null,
            stage: 'verify_main',
            reason: item.acceptanceComplete !== true ? 'ACCEPTANCE_INCOMPLETE' : 'MAIN_VERIFICATION_FAILED',
            plannedAction: 'HALT_AND_ESCALATE',
            executed: false,
            shadow: true,
            evidence
          })
        );
      }
      continue;
    }

    // Active agent claim without a reviewable PR yet: check orphan recovery.
    if (!isPositiveInt(item.pr)) {
      const claim = activeClaims[String(item.issue)];
      if (isPlainObject(claim)) {
        if (Number.isFinite(claim.leaseExpiresAtMs) && claim.leaseExpiresAtMs <= nowMs) {
          decisions.push(
            Object.freeze({
              issue: item.issue,
              pr: null,
              stage: 'active',
              reason: 'ORPHAN_RECOVERED',
              plannedAction: 'SHADOW_REQUEUE',
              retryAfterMs: computeBackoffMs(isNonNegativeInt(claim.attempts) ? claim.attempts : 0),
              executed: false,
              shadow: true,
              evidence
            })
          );
        } else {
          decisions.push(
            Object.freeze({
              issue: item.issue,
              pr: null,
              stage: 'active',
              reason: 'IN_PROGRESS',
              plannedAction: 'WAIT_ACTIVE_LEASE',
              executed: false,
              shadow: true,
              evidence
            })
          );
        }
        continue;
      }

      const ready = graph.readyIssues.includes(item.issue);
      decisions.push(
        Object.freeze({
          issue: item.issue,
          pr: null,
          stage: ready ? 'ready' : 'discover',
          reason: ready ? 'READY_FOR_DISPATCH' : 'DEPENDENCIES_BLOCKED',
          plannedAction: ready ? 'SHADOW_DISPATCH_CANDIDATE' : 'WAIT_DEPENDENCIES',
          executed: false,
          shadow: true,
          evidence
        })
      );
      continue;
    }

    // PR exists: evaluate exact-head eligibility with idempotency key.
    const idempotencyKey = makeIdempotencyKey(policy.repository, item.pr, item.head);
    if (idempotencyKey && processedKeys.has(idempotencyKey)) {
      decisions.push(
        Object.freeze({
          issue: item.issue,
          pr: item.pr,
          stage: 'review',
          reason: 'DUPLICATE_IDEMPOTENCY_KEY',
          idempotencyKey,
          plannedAction: 'NOOP_ALREADY_EVALUATED',
          executed: false,
          shadow: true,
          evidence
        })
      );
      continue;
    }

    // Enforce full repository dependency graph before evaluating PR eligibility.
    if (!graph.readyIssues.includes(item.issue)) {
      decisions.push(
        Object.freeze({
          issue: item.issue,
          pr: item.pr,
          stage: 'review',
          reason: 'DEPENDENCIES_BLOCKED',
          idempotencyKey,
          plannedAction: 'BLOCKED_IN_REVIEW',
          executed: false,
          shadow: true,
          evidence
        })
      );
      continue;
    }

    const evalResult = evaluate(policy, {
      ...item,
      policySource: repoSnapshot.policySource,
      repository: policy.repository,
      rateLimited: repoSnapshot.rateLimited,
      remainingCredits: repoSnapshot.remainingCredits,
      estimatedSpendUsd: repoSnapshot.estimatedSpendUsd,
      activeCount: repoSnapshot.activeCount,
      providerReady: repoSnapshot.providerReady,
      mainHealthy: repoSnapshot.mainHealthy
    }, { repositoryAllowlist: allowlist });

    if (evalResult.state !== 'eligible') {
      decisions.push(
        Object.freeze({
          issue: item.issue,
          pr: item.pr,
          stage: 'review',
          reason: evalResult.reason,
          idempotencyKey,
          plannedAction: 'BLOCKED_IN_REVIEW',
          executed: false,
          shadow: true,
          evidence
        })
      );
      continue;
    }

    // Serialized merge slot per repository: at most one shadow merge candidate per cycle.
    if (mergeReserved) {
      decisions.push(
        Object.freeze({
          issue: item.issue,
          pr: item.pr,
          stage: 'eligible',
          reason: 'MERGE_SERIALIZED_WAIT',
          idempotencyKey,
          plannedAction: 'WAIT_SERIALIZED_MERGE',
          executed: false,
          shadow: true,
          evidence
        })
      );
    } else {
      mergeReserved = true;
      decisions.push(
        Object.freeze({
          issue: item.issue,
          pr: item.pr,
          stage: 'merge',
          reason: 'SHADOW_MERGE_ELIGIBLE',
          idempotencyKey,
          plannedAction: 'SHADOW_MERGE_CANDIDATE',
          mergeMethod: policy.mergeMethod,
          executed: false,
          shadow: true,
          evidence
        })
      );
    }
  }

  // Compute downstream items newly unblocked by verified merged items.
  const unblockedNext = [];
  if (newlyVerifiedIssues.size > 0) {
    for (const item of items) {
      if (item.lifecycle === 'merged') continue;
      const deps = item.dependencies;
      if (
        deps.length > 0 &&
        deps.some(dep => newlyVerifiedIssues.has(dep.issue)) &&
        deps.every(dep => dep.accepted === true || newlyVerifiedIssues.has(dep.issue))
      ) {
        unblockedNext.push(item.issue);
      }
    }
  }

  const dispatchPlan = planDispatch(
    policy,
    items.filter(item => !isPositiveInt(item.pr) && item.lifecycle !== 'merged'),
    {
      rateLimited: repoSnapshot.rateLimited,
      remainingCredits: repoSnapshot.remainingCredits,
      estimatedSpendUsd: repoSnapshot.estimatedSpendUsd,
      activeCount: repoSnapshot.activeCount,
      providerReady: repoSnapshot.providerReady,
      activeClaims,
      processedKeys: [...processedKeys],
      dependencyGraph: graph
    },
    nowMs
  );

  return baseDecision(unblockedNext.length > 0 ? 'unblock_next' : 'eligible', 'SHADOW_RECONCILE_COMPLETE', {
    decisions: Object.freeze(decisions),
    unblockedNext: Object.freeze(unblockedNext),
    dispatchPlan
  });
}
