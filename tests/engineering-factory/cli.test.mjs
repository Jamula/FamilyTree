import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { fileURLToPath } from 'node:url';
import { parseArgs, runCli } from '../../tools/engineering-factory/cli.mjs';

const execFileAsync = promisify(execFile);
const cliPath = fileURLToPath(new URL('../../tools/engineering-factory/cli.mjs', import.meta.url));

const examplePoliciesPath = fileURLToPath(
  new URL('../../tools/engineering-factory/example-policies.json', import.meta.url)
);
const repoPolicyPath = fileURLToPath(new URL('../../.github/softwarefactory-policy.json', import.meta.url));
const fixturePath = fileURLToPath(
  new URL('../../tools/engineering-factory/replay-fixture.json', import.meta.url)
);

function captureIo(overrides = {}) {
  const out = [];
  const err = [];
  return {
    out,
    err,
    io: {
      writeOut: text => out.push(text),
      writeErr: text => err.push(text),
      ...overrides
    }
  };
}

test('parseArgs handles commands, valued flags, and boolean flags', () => {
  assert.deepEqual(parseArgs([]), { command: 'help', flags: {} });
  assert.deepEqual(parseArgs(['replay', '--policy', 'p.json', '--activate-shadow']), {
    command: 'replay',
    flags: { policy: 'p.json', 'activate-shadow': true }
  });
});

test('CLI help and unknown command return expected exit codes', async () => {
  const h = captureIo();
  assert.equal(await runCli(['help'], h.io), 0);
  assert.match(h.out.join('\n'), /Usage:/);

  const u = captureIo();
  assert.equal(await runCli(['bogus'], u.io), 2);
  assert.match(u.err.join('\n'), /unknown command/);
});

test('CLI validate-policy validates example policies, repo policy, and rejects invalid policies', async () => {
  const missing = captureIo();
  assert.equal(await runCli(['validate-policy'], missing.io), 2);

  const okExamples = captureIo();
  assert.equal(await runCli(['validate-policy', '--policy', examplePoliciesPath], okExamples.io), 0);
  const parsedExamples = JSON.parse(okExamples.out.join('\n'));
  assert.equal(parsedExamples.ok, true);
  assert.equal(parsedExamples.mutationsExecuted, 0);
  assert.equal(parsedExamples.results.length, 4);

  const okRepo = captureIo();
  assert.equal(await runCli(['validate-policy', '--policy', repoPolicyPath], okRepo.io), 0);
  assert.equal(JSON.parse(okRepo.out.join('\n')).ok, true);

  const invalid = captureIo({
    readFile: async () => JSON.stringify({ version: 1, repository: 'bad', extra: true })
  });
  assert.equal(await runCli(['validate-policy', '--policy', 'fake.json'], invalid.io), 1);
  assert.equal(JSON.parse(invalid.out.join('\n')).ok, false);
});

test('CLI replay runs synthetic dry-run with zero mutations, dedupe, metrics, and benchmark', async () => {
  const missing = captureIo();
  assert.equal(await runCli(['replay', '--policy', examplePoliciesPath], missing.io), 2);

  const missingRepo = captureIo();
  assert.equal(
    await runCli(['replay', '--policy', examplePoliciesPath, '--fixture', fixturePath, '--repo', 'no/such'], missingRepo.io),
    1
  );

  // Disabled policy stays STOPPED
  const disabledRun = captureIo();
  assert.equal(
    await runCli(
      ['replay', '--policy', examplePoliciesPath, '--fixture', fixturePath, '--repo', 'example/family-tree'],
      disabledRun.io
    ),
    0
  );
  const disabledReport = JSON.parse(disabledRun.out.join('\n'));
  assert.equal(disabledReport.mutationsExecuted, 0);
  assert.equal(disabledReport.eventResults[0].reason, 'STOPPED');

  // Activated shadow replay evaluates eligible, duplicate, wrong producer, partial acceptance
  const shadowRun = captureIo();
  assert.equal(
    await runCli(
      [
        'replay',
        '--policy',
        examplePoliciesPath,
        '--fixture',
        fixturePath,
        '--repo',
        'example/family-tree',
        '--activate-shadow'
      ],
      shadowRun.io
    ),
    0
  );
  const report = JSON.parse(shadowRun.out.join('\n'));
  assert.equal(report.shadow, true);
  assert.equal(report.mutationsExecuted, 0);
  assert.equal(report.plannedIntentsCount, 1);
  assert.deepEqual(
    report.eventResults.map(r => r.reason),
    ['SHADOW_ELIGIBLE', 'DUPLICATE_DELIVERY', 'CHECKS_INCOMPLETE', 'ACCEPTANCE_INCOMPLETE']
  );
  assert.equal(report.metrics.costPerVerifiedUnit, 'unknown');
  assert.equal(report.benchmark.meetsUnderTwoMinTarget, true);
  assert.equal(report.benchmark.tenXHypothesisStatus, 'hypothesis_not_production_claim');
});

test('CLI read-only-live performs GET-only metadata evaluation with zero mutations', async () => {
  const badArgs = captureIo();
  assert.equal(await runCli(['read-only-live', '--policy', repoPolicyPath], badArgs.io), 2);

  const wrongRepo = captureIo();
  assert.equal(
    await runCli(['read-only-live', '--policy', repoPolicyPath, '--repo', 'other/repo', '--pr', '1'], wrongRepo.io),
    1
  );

  const head = 'a'.repeat(40);
  const base = 'b'.repeat(40);
  const methods = [];
  const fakeFetch = async (url, init) => {
    methods.push(init.method);
    const res = (status, body) => ({
      ok: status === 200,
      status,
      headers: { get: () => null },
      json: async () => body
    });
    if (url.endsWith('/pulls/129')) {
      return res(200, {
        head: { sha: head, repo: { full_name: 'Jamula/FamilyTree' } },
        base: { sha: base, ref: 'main' },
        mergeable: true,
        user: { login: 'cyrusjamula' }
      });
    }
    if (url.includes('/check-runs')) {
      return res(200, {
        check_runs: [{ name: 'build-test', head_sha: head, app: { id: 15368 }, status: 'completed', conclusion: 'success' }]
      });
    }
    if (url.includes('/reviews')) return res(200, []);
    if (url.includes('/files')) return res(200, [{ filename: 'tools/engineering-factory/core.mjs' }]);
    return res(404, {});
  };

  const live = captureIo({ fetch: fakeFetch, env: {} });
  assert.equal(
    await runCli(
      ['read-only-live', '--policy', repoPolicyPath, '--repo', 'Jamula/FamilyTree', '--pr', '129', '--activate-shadow'],
      live.io
    ),
    0
  );
  const output = JSON.parse(live.out.join('\n'));
  assert.equal(output.readOnly, true);
  assert.equal(output.mutationsExecuted, 0);
  assert.equal(output.state, 'blocked'); // Fails closed because credits/threads/acceptance aren't verified by REST alone
  assert.equal(methods.every(m => m === 'GET'), true);

  // Disabled policy in read-only-live stays STOPPED without --activate-shadow
  const disabledLive = captureIo({ fetch: fakeFetch, env: {} });
  assert.equal(
    await runCli(['read-only-live', '--policy', repoPolicyPath, '--repo', 'Jamula/FamilyTree', '--pr', '129'], disabledLive.io),
    0
  );
  assert.equal(JSON.parse(disabledLive.out.join('\n')).reason, 'STOPPED');
});

test('CLI replay handles default array selection, single policy object, empty fixture, and subprocess execution', async () => {
  assert.deepEqual(parseArgs(null), { command: 'help', flags: {} });

  // Replay without --repo selects first policy in array
  const defaultSel = captureIo();
  assert.equal(
    await runCli(['replay', '--policy', examplePoliciesPath, '--fixture', fixturePath], defaultSel.io),
    0
  );
  assert.equal(JSON.parse(defaultSel.out.join('\n')).repository, 'example/family-tree');

  // Empty fixture + single policy object + missing snapshot fallback
  const minimalFixture = captureIo({
    readFile: async filePath => {
      if (filePath === 'single-policy.json') {
        return JSON.stringify({
          version: 1,
          repository: 'example/min',
          defaultBranch: 'main',
          mergeMethod: 'squash',
          mode: 'shadow',
          killSwitch: false,
          checks: [{ name: 'c', appId: 1 }],
          reviewers: ['r'],
          coverage: { line: 95, branch: 90 },
          owners: [{ prefix: 'src/', owner: 'o' }],
          maxActive: 1,
          creditLimit: 10,
          maxSpendUsd: 0,
          riskClasses: ['low']
        });
      }
      if (filePath === 'empty-policies.json') return JSON.stringify([]);
      return JSON.stringify({
        events: [{ deliveryId: 'e1', type: 'manual_reconcile', repository: 'example/min', workflowRef: 'main' }, {}]
      });
    }
  });
  assert.equal(
    await runCli(['replay', '--policy', 'single-policy.json', '--fixture', 'min-fixture.json'], minimalFixture.io),
    0
  );
  assert.equal(JSON.parse(minimalFixture.out.join('\n')).eventResults[0].reason, 'AUTHORITATIVE_READ_FAILED');

  const emptyArray = captureIo({ readFile: async () => JSON.stringify([]) });
  assert.equal(await runCli(['replay', '--policy', 'empty-policies.json', '--fixture', 'x.json'], emptyArray.io), 1);

  const nonStringRepo = captureIo({ readFile: async () => JSON.stringify([{}]) });
  assert.equal(await runCli(['validate-policy', '--policy', 'bad.json'], nonStringRepo.io), 1);

  // Subprocess invocation exercises CLI entrypoint directly (stdout & stderr paths)
  const { stdout } = await execFileAsync(process.execPath, [
    cliPath,
    'validate-policy',
    '--policy',
    examplePoliciesPath
  ]);
  const parsed = JSON.parse(stdout);
  assert.equal(parsed.ok, true);
  assert.equal(parsed.mutationsExecuted, 0);

  const helpRes = await execFileAsync(process.execPath, [cliPath, '--help']);
  assert.match(helpRes.stdout, /Usage:/);

  // Missing policy file returns non-zero exit code via CLI entrypoint
  await assert.rejects(
    () => execFileAsync(process.execPath, [cliPath, 'validate-policy', '--policy', 'nonexistent-file-128.json']),
    err => err.code === 1
  );
});
