// Metadata-only, strictly read-only shadow event adapter and stubbed mutation
// adapter. Never checks out or executes untrusted PR code, never interpolates
// untrusted text into shell commands, and executes zero live mutations.

import { evaluate, makeIdempotencyKey, reconcileRepository, sanitizeEvidence } from './core.mjs';
import { isNonEmptyText, isPlainObject, isPositiveInt, isSha40, isValidRepoName, loadTrustedPolicy } from './policy.mjs';

export const TRUSTED_EVENT_TYPES = Object.freeze([
  'pull_request',
  'pull_request_review',
  'check_suite',
  'check_run',
  'workflow_run',
  'workflow_dispatch',
  'manual_reconcile'
]);

export class EventDeduplicator {
  constructor({ burstWindowMs = 15_000 } = {}) {
    this.burstWindowMs = Number.isSafeInteger(burstWindowMs) && burstWindowMs > 0 ? burstWindowMs : 15_000;
    this.seenDeliveryIds = new Set();
    this.recentBurstKeys = new Map();
  }

  checkAndRecord(event) {
    if (!isPlainObject(event) || !isNonEmptyText(event.deliveryId)) {
      return Object.freeze({ accepted: false, duplicate: false, reason: 'INVALID_EVENT' });
    }
    if (this.seenDeliveryIds.has(event.deliveryId)) {
      return Object.freeze({ accepted: false, duplicate: true, reason: 'DUPLICATE_DELIVERY' });
    }

    const nowMs = Number.isFinite(event.receivedAtMs) ? event.receivedAtMs : 0;
    // Include state-transition attributes so distinct check completions or
    // status transitions within the burst window are never silently dropped.
    const burstKey = [
      event.repository ?? 'unknown',
      event.type ?? 'unknown',
      event.pr ?? event.issue ?? 'repo',
      event.head ?? 'none',
      event.action ?? '',
      event.checkName ?? '',
      event.status ?? '',
      event.conclusion ?? '',
      event.reviewState ?? ''
    ].join('|');

    const lastSeen = this.recentBurstKeys.get(burstKey);
    if (lastSeen !== undefined && nowMs - lastSeen >= 0 && nowMs - lastSeen < this.burstWindowMs) {
      this.seenDeliveryIds.add(event.deliveryId);
      return Object.freeze({ accepted: false, duplicate: true, reason: 'DUPLICATE_BURST_EVENT' });
    }

    this.seenDeliveryIds.add(event.deliveryId);
    this.recentBurstKeys.set(burstKey, nowMs);
    return Object.freeze({ accepted: true, duplicate: false, reason: 'EVENT_ACCEPTED' });
  }
}

// Stubbed mutation/dispatch adapter for shadow pilot: records intents without
// performing any live GitHub mutation, dispatch, review, approval, or merge.
export class ShadowMutationAdapter {
  constructor() {
    this.plannedIntents = [];
    this.mutationsExecuted = 0;
  }

  plan(action, details = {}) {
    const intent = Object.freeze({
      action: isNonEmptyText(action) ? action : 'UNKNOWN_ACTION',
      repository: isNonEmptyText(details.repository) ? details.repository : 'unknown',
      item: isPositiveInt(details.item) ? details.item : null,
      head: isSha40(details.head) ? details.head : null,
      executed: false,
      shadow: true
    });
    this.plannedIntents.push(intent);
    return intent;
  }

  executeMutation() {
    return Object.freeze({
      executed: false,
      shadow: true,
      mutationsExecuted: this.mutationsExecuted,
      reason: 'SHADOW_MODE_MUTATION_DISABLED'
    });
  }
}

// Strictly serialized per-repository runner that refuses concurrent runs.
export class SerializedRepoGate {
  constructor() {
    this.inFlight = new Set();
  }

  async run(repository, fn) {
    if (!isValidRepoName(repository)) {
      return Object.freeze({ ok: false, reason: 'INVALID_REPOSITORY', executed: false, shadow: true });
    }
    if (this.inFlight.has(repository)) {
      return Object.freeze({ ok: false, reason: 'CONCURRENT_RECONCILE_IN_PROGRESS', executed: false, shadow: true });
    }
    this.inFlight.add(repository);
    try {
      return await fn();
    } finally {
      this.inFlight.delete(repository);
    }
  }
}

export function createShadowEventAdapter({
  policy,
  policySource = 'trusted-default-branch',
  repositoryAllowlist,
  readAuthoritativeSnapshot,
  deduplicator = new EventDeduplicator(),
  mutationAdapter = new ShadowMutationAdapter(),
  repoGate = new SerializedRepoGate()
} = {}) {
  async function handleEvent(event, runtimeState = {}) {
    const startedAtMs = Number.isFinite(event?.receivedAtMs) ? event.receivedAtMs : Date.now();

    if (!isPlainObject(event) || !TRUSTED_EVENT_TYPES.includes(event.type)) {
      return Object.freeze({
        ok: false,
        state: 'blocked',
        reason: 'UNSUPPORTED_EVENT_TYPE',
        shadow: true,
        executed: false,
        mutationsExecuted: mutationAdapter.mutationsExecuted,
        latencyMs: 0
      });
    }

    const trusted = loadTrustedPolicy({
      policy,
      policySource: event.policySource ?? policySource,
      expectedRepository: event.repository,
      repositoryAllowlist,
      isFork: event.isFork === true
    });

    if (!trusted.ok) {
      return Object.freeze({
        ok: false,
        state: 'blocked',
        reason: trusted.reason,
        shadow: true,
        executed: false,
        mutationsExecuted: mutationAdapter.mutationsExecuted,
        latencyMs: 0
      });
    }

    if (event.workflowRef !== trusted.policy.defaultBranch) {
      return Object.freeze({
        ok: false,
        state: 'blocked',
        reason: 'UNTRUSTED_WORKFLOW_REF',
        shadow: true,
        executed: false,
        mutationsExecuted: mutationAdapter.mutationsExecuted,
        latencyMs: 0
      });
    }

    const dedupe = deduplicator.checkAndRecord(event);
    if (!dedupe.accepted) {
      return Object.freeze({
        ok: false,
        state: 'ignored',
        reason: dedupe.reason,
        duplicate: dedupe.duplicate,
        shadow: true,
        executed: false,
        mutationsExecuted: mutationAdapter.mutationsExecuted,
        latencyMs: 0
      });
    }

    if (typeof readAuthoritativeSnapshot !== 'function') {
      return Object.freeze({
        ok: false,
        state: 'blocked',
        reason: 'AUTHORITATIVE_READER_MISSING',
        shadow: true,
        executed: false,
        mutationsExecuted: mutationAdapter.mutationsExecuted,
        latencyMs: 0
      });
    }

    return repoGate.run(trusted.policy.repository, async () => {
      // Fresh authoritative read before any decision; event payload alone is untrusted.
      const fresh = await readAuthoritativeSnapshot({
        repository: trusted.policy.repository,
        pr: event.pr ?? null,
        issue: event.issue ?? null,
        eventType: event.type
      });

      const finishedAtMs = Number.isFinite(event.processedAtMs) ? event.processedAtMs : startedAtMs;
      const latencyMs = Math.max(0, finishedAtMs - startedAtMs);

      if (!isPlainObject(fresh)) {
        return Object.freeze({
          ok: false,
          state: 'blocked',
          reason: 'AUTHORITATIVE_READ_FAILED',
          shadow: true,
          executed: false,
          mutationsExecuted: mutationAdapter.mutationsExecuted,
          latencyMs
        });
      }

      if (fresh.kind === 'repository') {
        const reconciled = reconcileRepository(
          trusted.policy,
          { ...fresh, repositoryAllowlist },
          runtimeState,
          finishedAtMs
        );
        for (const decision of reconciled.decisions ?? []) {
          if (decision.stage === 'merge') {
            mutationAdapter.plan('SHADOW_MERGE_CANDIDATE', {
              repository: trusted.policy.repository,
              item: decision.pr,
              head: decision.evidence?.head ?? null
            });
          }
        }
        return Object.freeze({
          ok: true,
          state: reconciled.reason === 'SHADOW_RECONCILE_COMPLETE' ? 'reconciled' : 'blocked',
          reason: reconciled.reason,
          reconcile: reconciled,
          shadow: true,
          executed: false,
          mutationsExecuted: mutationAdapter.mutationsExecuted,
          latencyMs
        });
      }

      // Single-PR authoritative evaluation: verify event head matches fresh authoritative head if event supplied one.
      const snapshotForEval = {
        ...fresh,
        head: isSha40(event.head) ? event.head : fresh.head,
        observedHead: fresh.observedHead ?? fresh.head
      };

      const verdict = evaluate(trusted.policy, snapshotForEval, { repositoryAllowlist });
      const idempotencyKey = makeIdempotencyKey(
        trusted.policy.repository,
        snapshotForEval.pr,
        snapshotForEval.observedHead
      );

      if (verdict.state === 'eligible') {
        mutationAdapter.plan('SHADOW_MERGE_CANDIDATE', {
          repository: trusted.policy.repository,
          item: snapshotForEval.pr,
          head: snapshotForEval.observedHead
        });
      }

      return Object.freeze({
        ok: true,
        state: verdict.state,
        reason: verdict.reason,
        idempotencyKey,
        evidence: sanitizeEvidence(snapshotForEval),
        shadow: true,
        executed: false,
        mutationsExecuted: mutationAdapter.mutationsExecuted,
        latencyMs
      });
    });
  }

  return Object.freeze({ handleEvent, deduplicator, mutationAdapter, repoGate });
}

// Parse RFC 5988 Link header for rel="next" URL.
function parseNextLink(linkHeader) {
  if (typeof linkHeader !== 'string' || linkHeader.length === 0) return null;
  for (const part of linkHeader.split(',')) {
    const match = /<([^>]+)>\s*;\s*rel="next"/.exec(part.trim());
    if (match) return match[1];
  }
  return null;
}

// Strictly read-only (GET-only) GitHub metadata reader with bounded pagination.
// Never sends POST/PUT/PATCH/DELETE, never checks out PR code, never shells out.
export function createGitHubMetadataReader({
  fetchImpl = globalThis.fetch,
  apiBaseUrl = 'https://api.github.com',
  token = null,
  maxPages = 5
} = {}) {
  const safeBase = apiBaseUrl.replace(/\/+$/, '');
  const pageCap = isPositiveInt(maxPages) ? maxPages : 5;

  async function getJson(url) {
    if (typeof fetchImpl !== 'function') {
      throw new Error('FETCH_UNAVAILABLE');
    }
    if (!url.startsWith(`${safeBase}/`)) {
      throw new Error('UNTRUSTED_API_URL');
    }
    const headers = {
      Accept: 'application/vnd.github+json',
      'User-Agent': 'FamilyTree-EngineeringFactory-Shadow/0.1.0',
      'X-GitHub-Api-Version': '2022-11-28'
    };
    if (isNonEmptyText(token)) {
      headers.Authorization = `Bearer ${token}`;
    }
    const response = await fetchImpl(url, { method: 'GET', headers });
    const remaining = response.headers?.get?.('x-ratelimit-remaining');
    const rateLimited = response.status === 403 || response.status === 429 || remaining === '0';
    if (!response.ok) {
      return { ok: false, status: response.status, rateLimited, data: null, nextUrl: null };
    }
    const data = await response.json();
    const nextUrl = parseNextLink(response.headers?.get?.('link') ?? '');
    return { ok: true, status: response.status, rateLimited, data, nextUrl };
  }

  async function getPaginated(initialUrl, extractItems) {
    const items = [];
    let url = initialUrl;
    let pages = 0;
    let rateLimited = false;
    while (url && pages < pageCap) {
      pages += 1;
      const page = await getJson(url);
      if (page.rateLimited) rateLimited = true;
      if (!page.ok) {
        return { ok: false, rateLimited, items: [], truncated: false };
      }
      const chunk = extractItems(page.data);
      if (!Array.isArray(chunk)) {
        return { ok: false, rateLimited, items: [], truncated: false };
      }
      items.push(...chunk);
      url = page.nextUrl;
    }
    return { ok: true, rateLimited, items, truncated: Boolean(url) };
  }

  async function readPullRequestSnapshot({ repository, pr }) {
    if (!isValidRepoName(repository) || !isPositiveInt(pr)) {
      return null;
    }
    const [owner, repo] = repository.split('/');
    const prRes = await getJson(`${safeBase}/repos/${owner}/${repo}/pulls/${pr}`);
    if (!prRes.ok || !isPlainObject(prRes.data)) {
      return {
        policySource: 'trusted-default-branch',
        repository,
        issue: pr,
        pr,
        rateLimited: prRes.rateLimited,
        providerReady: false
      };
    }

    const prData = prRes.data;
    const headSha = prData.head?.sha ?? null;
    const baseSha = prData.base?.sha ?? null;
    const baseBranch = prData.base?.ref ?? null;
    const isFork = prData.head?.repo?.full_name !== repository;

    const [checksRes, reviewsRes, filesRes] = await Promise.all([
      isSha40(headSha)
        ? getPaginated(`${safeBase}/repos/${owner}/${repo}/commits/${headSha}/check-runs?per_page=100`, d => d?.check_runs)
        : Promise.resolve({ ok: false, rateLimited: false, items: [], truncated: false }),
      getPaginated(`${safeBase}/repos/${owner}/${repo}/pulls/${pr}/reviews?per_page=100`, d => d),
      getPaginated(`${safeBase}/repos/${owner}/${repo}/pulls/${pr}/files?per_page=100`, d => d)
    ]);

    const anyRateLimited = prRes.rateLimited || checksRes.rateLimited || reviewsRes.rateLimited || filesRes.rateLimited;
    const truncated = checksRes.truncated || reviewsRes.truncated || filesRes.truncated;

    // Normalize latest review per reviewer (preserving conservative ordering).
    const latestByReviewer = new Map();
    for (const review of reviewsRes.items) {
      const login = review?.user?.login;
      const commitId = review?.commit_id;
      const state = review?.state;
      if (isNonEmptyText(login) && isSha40(commitId) && isNonEmptyText(state)) {
        latestByReviewer.set(login.toLowerCase(), { reviewer: login, head: commitId, state });
      }
    }

    return Object.freeze({
      policySource: 'trusted-default-branch',
      repository,
      isFork,
      issue: pr,
      pr,
      head: headSha,
      observedHead: headSha,
      base: baseSha,
      observedBase: baseSha,
      baseBranch,
      rateLimited: anyRateLimited,
      remainingCredits: null, // Unverified from REST metadata alone -> fails closed until verified.
      activeCount: 0,
      providerReady: !truncated && checksRes.ok && reviewsRes.ok && filesRes.ok,
      risk: 'unknown',
      priority: null,
      paths: filesRes.items.map(file => file?.filename).filter(isNonEmptyText),
      dependencies: [],
      acceptanceComplete: false, // Metadata alone cannot assert acceptance -> fails closed.
      baseCompatible: prData.mergeable === true,
      mainHealthy: null, // Requires authoritative main status check -> fails closed when absent.
      threadsResolved: null, // REST v3 cannot verify GraphQL reviewThreads -> fails closed.
      securityClear: null,
      coverage: null,
      checks: checksRes.items.map(run => ({
        name: run?.name,
        head: run?.head_sha,
        appId: run?.app?.id ?? null,
        status: run?.status,
        conclusion: run?.conclusion
      })),
      author: prData.user?.login ?? '',
      agent: 'shadow-observer',
      reviews: [...latestByReviewer.values()]
    });
  }

  return Object.freeze({ readPullRequestSnapshot });
}
