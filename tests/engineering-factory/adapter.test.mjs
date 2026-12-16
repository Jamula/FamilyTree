import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import {
  EventDeduplicator,
  SerializedRepoGate,
  ShadowMutationAdapter,
  TRUSTED_EVENT_TYPES,
  createGitHubMetadataReader,
  createShadowEventAdapter
} from '../../tools/engineering-factory/adapter.mjs';

const examples = JSON.parse(
  await readFile(new URL('../../tools/engineering-factory/example-policies.json', import.meta.url))
);
const head = 'a'.repeat(40);
const base = 'b'.repeat(40);
const policy = { ...examples[0], mode: 'shadow', killSwitch: false };

const eligibleSnapshot = {
  policySource: 'trusted-default-branch',
  repository: policy.repository,
  issue: 10,
  pr: 20,
  head,
  observedHead: head,
  base,
  observedBase: base,
  baseBranch: 'main',
  rateLimited: false,
  remainingCredits: 25,
  estimatedSpendUsd: 0,
  activeCount: 0,
  providerReady: true,
  risk: 'low',
  priority: 1,
  paths: ['src/demo.cs'],
  dependencies: [],
  acceptanceComplete: true,
  baseCompatible: true,
  mainHealthy: true,
  threadsResolved: true,
  securityClear: true,
  coverage: { head, line: 96, branch: 91, complete: true },
  checks: [{ name: 'build-test', head, appId: 12345, status: 'completed', conclusion: 'success' }],
  author: 'synthetic-author',
  agent: 'synthetic-agent',
  reviews: [{ reviewer: 'synthetic-reviewer', head, state: 'APPROVED' }]
};

test('EventDeduplicator rejects duplicate deliveryId and coalesces rapid bursts', () => {
  const dedupe = new EventDeduplicator({ burstWindowMs: 10_000 });
  assert.equal(dedupe.checkAndRecord(null).reason, 'INVALID_EVENT');

  const first = dedupe.checkAndRecord({
    deliveryId: 'd-1',
    repository: policy.repository,
    type: 'check_run',
    pr: 20,
    head,
    receivedAtMs: 1000
  });
  assert.equal(first.accepted, true);

  const exactDup = dedupe.checkAndRecord({
    deliveryId: 'd-1',
    repository: policy.repository,
    type: 'check_run',
    pr: 20,
    head,
    receivedAtMs: 2000
  });
  assert.equal(exactDup.accepted, false);
  assert.equal(exactDup.reason, 'DUPLICATE_DELIVERY');

  const burstDup = dedupe.checkAndRecord({
    deliveryId: 'd-2',
    repository: policy.repository,
    type: 'check_run',
    pr: 20,
    head,
    receivedAtMs: 5000
  });
  assert.equal(burstDup.accepted, false);
  assert.equal(burstDup.reason, 'DUPLICATE_BURST_EVENT');

  // Distinct state transition (in_progress -> completed) within burst window is preserved
  const stateChange = dedupe.checkAndRecord({
    deliveryId: 'd-2b',
    repository: policy.repository,
    type: 'check_run',
    pr: 20,
    head,
    checkName: 'build-test',
    status: 'completed',
    conclusion: 'success',
    receivedAtMs: 6000
  });
  assert.equal(stateChange.accepted, true);

  // Distinct second required check completing within burst window is preserved
  const secondCheck = dedupe.checkAndRecord({
    deliveryId: 'd-2c',
    repository: policy.repository,
    type: 'check_run',
    pr: 20,
    head,
    checkName: 'second-gate',
    status: 'completed',
    conclusion: 'success',
    receivedAtMs: 6500
  });
  assert.equal(secondCheck.accepted, true);

  const afterWindow = dedupe.checkAndRecord({
    deliveryId: 'd-3',
    repository: policy.repository,
    type: 'check_run',
    pr: 20,
    head,
    receivedAtMs: 12_000
  });
  assert.equal(afterWindow.accepted, true);
});

test('ShadowMutationAdapter records planned intents and refuses live mutations', () => {
  const stub = new ShadowMutationAdapter();
  const intent = stub.plan('SHADOW_MERGE_CANDIDATE', { repository: policy.repository, item: 20, head });
  assert.equal(intent.executed, false);
  assert.equal(intent.shadow, true);
  assert.equal(stub.plannedIntents.length, 1);

  const fallbackIntent = stub.plan('', {});
  assert.equal(fallbackIntent.action, 'UNKNOWN_ACTION');

  const refusal = stub.executeMutation();
  assert.equal(refusal.executed, false);
  assert.equal(refusal.reason, 'SHADOW_MODE_MUTATION_DISABLED');
  assert.equal(stub.mutationsExecuted, 0);
});

test('SerializedRepoGate rejects concurrent runs and releases lock on completion', async () => {
  const gate = new SerializedRepoGate();
  assert.equal((await gate.run('not-a-repo', async () => 'x')).reason, 'INVALID_REPOSITORY');

  let release;
  const blocker = new Promise(resolve => {
    release = resolve;
  });

  const firstPromise = gate.run(policy.repository, async () => {
    await blocker;
    return { ok: true };
  });
  const concurrent = await gate.run(policy.repository, async () => ({ ok: true }));
  assert.equal(concurrent.ok, false);
  assert.equal(concurrent.reason, 'CONCURRENT_RECONCILE_IN_PROGRESS');

  release();
  assert.equal((await firstPromise).ok, true);
  assert.equal((await gate.run(policy.repository, async () => ({ ok: true }))).ok, true);
});

test('createShadowEventAdapter validates events, performs fresh reads, and blocks races/untrusted refs', async () => {
  assert.equal(TRUSTED_EVENT_TYPES.includes('manual_reconcile'), true);
  const mutationAdapter = new ShadowMutationAdapter();
  let freshResponse = eligibleSnapshot;

  const adapter = createShadowEventAdapter({
    policy,
    repositoryAllowlist: [policy.repository],
    mutationAdapter,
    readAuthoritativeSnapshot: async () => freshResponse
  });

  // Unsupported event type
  assert.equal((await adapter.handleEvent({ type: 'issue_comment' })).reason, 'UNSUPPORTED_EVENT_TYPE');

  // Untrusted policy source or fork
  assert.equal(
    (
      await adapter.handleEvent({
        deliveryId: 'e-fork',
        type: 'pull_request',
        repository: policy.repository,
        isFork: true,
        workflowRef: 'main'
      })
    ).reason,
    'UNTRUSTED_POLICY'
  );

  // Untrusted workflow ref (PR branch instead of default branch)
  assert.equal(
    (
      await adapter.handleEvent({
        deliveryId: 'e-ref',
        type: 'pull_request',
        repository: policy.repository,
        workflowRef: 'feature/untrusted'
      })
    ).reason,
    'UNTRUSTED_WORKFLOW_REF'
  );

  // Eligible PR evaluated via fresh authoritative read
  const ok = await adapter.handleEvent({
    deliveryId: 'e-ok',
    type: 'pull_request_review',
    repository: policy.repository,
    pr: 20,
    head,
    workflowRef: 'main',
    receivedAtMs: 1000,
    processedAtMs: 2500
  });
  assert.equal(ok.ok, true);
  assert.equal(ok.state, 'eligible');
  assert.equal(ok.reason, 'SHADOW_ELIGIBLE');
  assert.equal(ok.mutationsExecuted, 0);
  assert.equal(ok.latencyMs, 1500);
  assert.equal(mutationAdapter.plannedIntents.length, 1);

  // Duplicate delivery ignored
  const dup = await adapter.handleEvent({
    deliveryId: 'e-ok',
    type: 'pull_request_review',
    repository: policy.repository,
    pr: 20,
    head,
    workflowRef: 'main',
    receivedAtMs: 2000
  });
  assert.equal(dup.state, 'ignored');
  assert.equal(dup.reason, 'DUPLICATE_DELIVERY');

  // Head changed between event and authoritative read -> STALE_HEAD_OR_BASE
  const stale = await adapter.handleEvent({
    deliveryId: 'e-stale',
    type: 'check_run',
    repository: policy.repository,
    pr: 20,
    head: base,
    workflowRef: 'main',
    receivedAtMs: 30_000,
    processedAtMs: 31_000
  });
  assert.equal(stale.state, 'blocked');
  assert.equal(stale.reason, 'STALE_HEAD_OR_BASE');

  // Authoritative read returns null -> AUTHORITATIVE_READ_FAILED
  freshResponse = null;
  const failedRead = await adapter.handleEvent({
    deliveryId: 'e-null',
    type: 'workflow_run',
    repository: policy.repository,
    pr: 20,
    workflowRef: 'main',
    receivedAtMs: 60_000
  });
  assert.equal(failedRead.reason, 'AUTHORITATIVE_READ_FAILED');

  // Repository-wide reconcile snapshot
  freshResponse = {
    kind: 'repository',
    policySource: 'trusted-default-branch',
    repository: policy.repository,
    rateLimited: false,
    remainingCredits: 40,
    estimatedSpendUsd: 0,
    activeCount: 0,
    providerReady: true,
    mainHealthy: true,
    items: [eligibleSnapshot]
  };
  const repoResult = await adapter.handleEvent({
    deliveryId: 'e-repo',
    type: 'manual_reconcile',
    repository: policy.repository,
    workflowRef: 'main',
    receivedAtMs: 90_000,
    processedAtMs: 91_000
  });
  assert.equal(repoResult.state, 'reconciled');
  assert.equal(repoResult.mutationsExecuted, 0);
  assert.equal(mutationAdapter.plannedIntents.length, 2);

  // Repository-level nonzero spend overrides a PR-level zero and produces no candidate.
  freshResponse = {
    ...freshResponse,
    estimatedSpendUsd: 0.01,
    items: [
      { ...eligibleSnapshot, estimatedSpendUsd: 0 },
      { issue: 21, pr: null, priority: 1, dependencies: [] }
    ]
  };
  const deniedSpend = await adapter.handleEvent({
    deliveryId: 'e-repo-spend',
    type: 'manual_reconcile',
    repository: policy.repository,
    workflowRef: 'main',
    receivedAtMs: 106_000,
    processedAtMs: 107_000
  });
  assert.equal(deniedSpend.state, 'reconciled');
  assert.equal(deniedSpend.reconcile.decisions.some(d => d.stage === 'merge'), false);
  assert.equal(
    deniedSpend.reconcile.decisions.find(d => d.issue === eligibleSnapshot.issue).reason,
    'BUDGET_OR_CONCURRENCY'
  );
  assert.equal(deniedSpend.reconcile.dispatchPlan.reason, 'BUDGET_OR_CONCURRENCY');
  assert.deepEqual(deniedSpend.reconcile.dispatchPlan.dispatches, []);
  assert.equal(mutationAdapter.plannedIntents.length, 2);

  // Missing reader fails closed
  const noReader = createShadowEventAdapter({ policy, repositoryAllowlist: [policy.repository] });
  assert.equal(
    (
      await noReader.handleEvent({
        deliveryId: 'e-no-reader',
        type: 'manual_reconcile',
        repository: policy.repository,
        workflowRef: 'main'
      })
    ).reason,
    'AUTHORITATIVE_READER_MISSING'
  );
});

test('createGitHubMetadataReader uses GET-only, paginates safely, detects rate limits, and fails closed', async () => {
  const methods = [];
  const urls = [];
  const fakeFetch = async (url, init) => {
    methods.push(init.method);
    urls.push(url);
    const makeRes = (status, body, extraHeaders = {}) => ({
      ok: status >= 200 && status < 300,
      status,
      headers: { get: key => extraHeaders[key.toLowerCase()] ?? null },
      json: async () => body
    });

    if (url.endsWith('/pulls/20')) {
      return makeRes(200, {
        head: { sha: head, repo: { full_name: 'example/family-tree' } },
        base: { sha: base, ref: 'main' },
        mergeable: true,
        user: { login: 'synthetic-author' }
      }, { 'x-ratelimit-remaining': '50' });
    }
    if (url.includes('/check-runs?per_page=100')) {
      return makeRes(
        200,
        { check_runs: [{ name: 'build-test', head_sha: head, app: { id: 12345 }, status: 'completed', conclusion: 'success' }] },
        { link: '<https://api.github.com/repos/example/family-tree/commits/' + head + '/check-runs?page=2>; rel="next"' }
      );
    }
    if (url.includes('/check-runs?page=2')) {
      return makeRes(200, { check_runs: [] });
    }
    if (url.includes('/reviews?per_page=100')) {
      return makeRes(200, [
        { user: { login: 'synthetic-reviewer' }, commit_id: base, state: 'CHANGES_REQUESTED' },
        { user: { login: 'synthetic-reviewer' }, commit_id: head, state: 'APPROVED' }
      ]);
    }
    if (url.includes('/files?per_page=100')) {
      return makeRes(200, [{ filename: 'src/demo.cs' }]);
    }
    return makeRes(404, {});
  };

  const reader = createGitHubMetadataReader({ fetchImpl: fakeFetch, token: 'synthetic-readonly-token', maxPages: 3 });
  assert.equal(await reader.readPullRequestSnapshot({ repository: 'bad', pr: 1 }), null);

  const snap = await reader.readPullRequestSnapshot({ repository: 'example/family-tree', pr: 20 });
  assert.equal(methods.every(m => m === 'GET'), true);
  assert.equal(urls.some(u => u.includes('page=2')), true);
  assert.equal(snap.isFork, false);
  assert.equal(snap.providerReady, true);
  assert.equal(snap.checks.length, 1);
  assert.equal(snap.reviews.length, 1);
  assert.equal(snap.reviews[0].state, 'APPROVED');
  // Unverified fields fail closed by design
  assert.equal(snap.remainingCredits, null);
  assert.equal(snap.acceptanceComplete, false);
  assert.equal(snap.threadsResolved, null);

  // Rate-limited API response fails closed
  const rateLimitedReader = createGitHubMetadataReader({
    fetchImpl: async () => ({
      ok: false,
      status: 429,
      headers: { get: () => '0' },
      json: async () => ({})
    })
  });
  const rlSnap = await rateLimitedReader.readPullRequestSnapshot({ repository: 'example/family-tree', pr: 20 });
  assert.equal(rlSnap.rateLimited, true);
  assert.equal(rlSnap.providerReady, false);

  // Truncated pagination marks providerReady false
  const truncatedReader = createGitHubMetadataReader({
    maxPages: 1,
    fetchImpl: async url => ({
      ok: true,
      status: 200,
      headers: {
        get: k =>
          k === 'link' && url.includes('/files')
            ? '<https://api.github.com/repos/example/family-tree/pulls/20/files?page=2>; rel="next"'
            : null
      },
      json: async () =>
        url.endsWith('/pulls/20')
          ? { head: { sha: head, repo: { full_name: 'example/family-tree' } }, base: { sha: base, ref: 'main' }, mergeable: true, user: { login: 'a' } }
          : url.includes('/check-runs')
            ? { check_runs: [] }
            : []
    })
  });
  const truncSnap = await truncatedReader.readPullRequestSnapshot({ repository: 'example/family-tree', pr: 20 });
  assert.equal(truncSnap.providerReady, false);

  // Security: Link header redirecting to an untrusted host fails closed
  const ssrfReader = createGitHubMetadataReader({
    fetchImpl: async url => ({
      ok: true,
      status: 200,
      headers: {
        get: k =>
          k === 'link' && url.includes('/files')
            ? '<https://evil.example/steal>; rel="next"'
            : k === 'link'
              ? '<https://api.github.com/prev>; rel="prev"'
              : null
      },
      json: async () =>
        url.endsWith('/pulls/20')
          ? { head: { sha: head, repo: { full_name: 'example/family-tree' } }, base: { sha: base, ref: 'main' }, mergeable: true, user: { login: 'a' } }
          : url.includes('/check-runs')
            ? { check_runs: [] }
            : []
    })
  });
  await assert.rejects(
    () => ssrfReader.readPullRequestSnapshot({ repository: 'example/family-tree', pr: 20 }),
    /UNTRUSTED_API_URL/
  );

  // Missing fetchImpl fails closed
  const noFetchReader = createGitHubMetadataReader({ fetchImpl: null });
  await assert.rejects(
    () => noFetchReader.readPullRequestSnapshot({ repository: 'example/family-tree', pr: 20 }),
    /FETCH_UNAVAILABLE/
  );

  // Malformed paginated payload / non-ok sub-request / missing head sha fail closed
  const malformedReader = createGitHubMetadataReader({
    fetchImpl: async url => {
      if (url.endsWith('/pulls/21')) {
        return {
          ok: true,
          status: 200,
          headers: { get: () => null },
          json: async () => ({ head: { sha: 'not-a-sha' }, base: { sha: base, ref: 'main' } })
        };
      }
      if (url.includes('/reviews')) {
        return { ok: true, status: 200, headers: { get: () => null }, json: async () => ({ unexpected: true }) };
      }
      return { ok: false, status: 500, headers: { get: () => null }, json: async () => ({}) };
    }
  });
  const malformedSnap = await malformedReader.readPullRequestSnapshot({ repository: 'example/family-tree', pr: 21 });
  assert.equal(malformedSnap.providerReady, false);
});
