#!/usr/bin/env node
// Read-only shadow dry-run CLI for the engineering factory delivery controller.
// Supports synthetic replay fixtures, policy validation, and strictly read-only
// (GET-only) GitHub metadata evaluation. Executes zero live mutations.

import { readFile } from 'node:fs/promises';
import { readdir } from 'node:fs/promises';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { createGitHubMetadataReader, createShadowEventAdapter, ShadowMutationAdapter } from './adapter.mjs';
import { benchmarkShadowVsHourly, computeDeliveryMetrics } from './metrics.mjs';
import { isValidRepoName, validatePolicy } from './policy.mjs';

const CONSUMER_REPOSITORY = 'Jamula/FamilyTree';
const CONSUMER_WORKFLOWS = Object.freeze({
  'softwarefactory-shadow-replay.yml': {
    job: 'replay',
    workflow: 'shadow-tests.yml',
    inputs: {}
  },
  'softwarefactory-automode-enqueue.yml': {
    job: 'automode-shadow',
    workflow: 'reusable-automode-enqueue.yml',
    inputs: { factory_ref: 'pin', policy_path: '.github/softwarefactory-policy.json', enabled: 'false' }
  },
  'softwarefactory-board-pages.yml': {
    job: 'board-pages',
    workflow: 'reusable-board-pages.yml',
    inputs: { factory_ref: 'pin', policy_path: '.github/softwarefactory-policy.json', enabled: 'false' }
  },
  'softwarefactory-kpi-telemetry.yml': {
    job: 'kpi-telemetry',
    workflow: 'reusable-kpi-telemetry.yml',
    inputs: {
      factory_ref: 'pin',
      policy_path: '.github/softwarefactory-policy.json',
      enabled: 'false',
      share_with_software_factory: 'false'
    }
  }
});

const CONSUMER_BLOCKERS = Object.freeze([
  Object.freeze({
    id: 'CONSUMER_DISABLED',
    owner: 'Jamula/FamilyTree owner',
    action: 'Keep wiring disabled; explicit owner approval, exact-head independent security approval, and upstream M01 plus Spellbook sequencing are required before any enablement.'
  }),
  Object.freeze({
    id: 'UPSTREAM_M01',
    owner: 'Jamula/SoftwareFactory owner',
    action: 'Wait for upstream M01 readiness and an independently reviewed, full-SHA-pinned consumer contract; see Jamula/SoftwareFactory#36.'
  }),
  Object.freeze({
    id: 'SPELLBOOK_SEQUENCE',
    owner: 'Jamula/Spellbook owner / owner coordinating rollout',
    action: 'Do not bypass Spellbook sequencing; confirm the owner-approved rollout order before enabling.'
  }),
  Object.freeze({
    id: 'ORG_SETTINGS_UNVERIFIED',
    owner: 'Jamula organization owner/admin',
    action: 'Do not infer live org Copilot settings from the profile; org API returned 404; an authorized admin must verify settings if required.'
  }),
  Object.freeze({
    id: 'PROVIDER_AUTHORIZATION_UNVERIFIED',
    owner: 'Jamula/FamilyTree owner / organization admin',
    action: 'Verify isolated credentials, FamilyTree-scoped authorization, and included quota/provider hard stops; $0 org budgets do not prove FamilyTree attribution or owner go.'
  })
]);

export function parseArgs(argv) {
  const args = Array.isArray(argv) ? argv : [];
  const command = args[0] ?? 'help';
  const flags = {};
  for (let i = 1; i < args.length; i += 1) {
    const token = args[i];
    if (token.startsWith('--')) {
      const key = token.slice(2);
      const next = args[i + 1];
      if (next !== undefined && !next.startsWith('--')) {
        flags[key] = next;
        i += 1;
      } else {
        flags[key] = true;
      }
    }
  }
  return { command, flags };
}

async function readJsonFile(filePath, readFileImpl) {
  const raw = await readFileImpl(filePath, 'utf8');
  return JSON.parse(raw);
}

function selectPolicy(parsed, repoFilter) {
  if (Array.isArray(parsed)) {
    return repoFilter ? (parsed.find(entry => entry?.repository === repoFilter) ?? null) : (parsed[0] ?? null);
  }
  return repoFilter && parsed?.repository !== repoFilter ? null : parsed;
}

function readFailure(error) {
  if (error instanceof SyntaxError) return 'INVALID_JSON';
  return ['ENOENT', 'EACCES', 'EPERM', 'EISDIR', 'ENOTDIR'].includes(error?.code) ? error.code : 'READ_FAILED';
}

function yamlValue(text) {
  const value = text.trim();
  if (value.startsWith('"') && value.endsWith('"')) return value.slice(1, -1);
  if (value.startsWith("'") && value.endsWith("'")) return value.slice(1, -1);
  return value;
}

function yamlEntries(text, parentIndent, parentKey) {
  const lines = text.split(/\r?\n/);
  const entries = new Map();
  let indent = null;
  for (const line of lines) {
    if (!line.trim() || line.trim().startsWith('#')) continue;
    const match = /^(\s*)(['"]?)([A-Za-z0-9_-]+)\2:\s*(.*)$/.exec(line);
    if (!match) continue;
    const currentIndent = match[1].length;
    if (indent === null && currentIndent === parentIndent && match[3] === parentKey) {
      indent = currentIndent;
    } else if (indent !== null) {
      if (currentIndent <= indent) break;
      if (currentIndent === indent + 2) {
        if (!entries.has(match[3])) entries.set(match[3], []);
        entries.get(match[3]).push(yamlValue(match[4]));
      }
    }
  }
  return entries;
}

function yamlTopLevel(text) {
  const names = [];
  for (const line of text.split(/\r?\n/)) {
    const match = /^(['"]?)([A-Za-z0-9_-]+)\1:\s*(.*)$/.exec(line);
    if (match) names.push(match[2]);
  }
  return names;
}

function singleValue(entries, key) {
  const values = entries.get(key);
  return values?.length === 1 ? values[0] : null;
}

function inspectConsumerWorkflow(text, expected) {
  const top = yamlTopLevel(text);
  const triggers = yamlEntries(text, 0, 'on');
  const jobs = yamlEntries(text, 0, 'jobs');
  const job = yamlEntries(text, 2, expected.job);
  const inputs = yamlEntries(text, 4, 'with');
  const uses = singleValue(job, 'uses');
  const prefix = `Jamula/SoftwareFactory/.github/workflows/${expected.workflow}@`;
  const ref = uses?.startsWith(prefix) ? uses.slice(prefix.length) : null;
  const pin = typeof ref === 'string' && /^[0-9a-f]{40}$/.test(ref) ? ref : null;
  const condition = singleValue(job, 'if');
  const disabled = condition === '${{ false }}' || condition === 'false';
  const triggerOnly = triggers.size === 1 && singleValue(triggers, 'workflow_dispatch') === '';
  const inputValues = {};
  for (const [key, expectedValue] of Object.entries(expected.inputs)) {
    const actual = singleValue(inputs, key);
    inputValues[key] = expectedValue === 'pin' ? actual === pin && pin !== null : actual === expectedValue;
  }
  const allowedInputs = Object.keys(expected.inputs);
  const inputsValid = Object.keys(inputValues).every(key => inputValues[key]) &&
    [...inputs.keys()].every(key => allowedInputs.includes(key));
  const valid = top.filter(key => key === 'on').length === 1 &&
    top.filter(key => key === 'jobs').length === 1 &&
    triggerOnly && jobs.size === 1 && singleValue(jobs, expected.job) === '' &&
    pin !== null && disabled && inputsValid;
  return {
    job: expected.job,
    ref: pin,
    pinned: pin !== null,
    enabled: !disabled,
    manualOnly: triggerOnly,
    inputsValid,
    ok: valid
  };
}

async function consumerReadiness(policyPath, workflowsDirectory, readFileImpl, readdirImpl) {
  const blockers = [];
  let policy = null;
  let policyReadFailed = false;
  try {
    policy = JSON.parse(await readFileImpl(policyPath, 'utf8'));
  } catch (error) {
    policyReadFailed = true;
    blockers.push({
      id: 'POLICY_READ_FAILED',
      owner: 'Jamula/FamilyTree owner',
      action: `Restore a readable, valid policy at .github/softwarefactory-policy.json (${readFailure(error)}).`
    });
  }

  const policyValidation = policyReadFailed ? null : validatePolicy(policy);
  const policyMatches = policyValidation?.ok === true &&
    policy.repository === CONSUMER_REPOSITORY && policy.defaultBranch === 'main' &&
    policy.mergeMethod === 'squash' && policy.mode === 'disabled' && policy.killSwitch === true &&
    policy.maxSpendUsd === 0 && policy.maxActive === 1 &&
    policy.coverage.line === 95 && policy.coverage.branch === 90 &&
    policy.checks.some(check => check.name === 'build-test' && check.appId === 15368);
  if (policyValidation && !policyMatches) {
    blockers.push({
      id: 'POLICY_CONTRACT_INVALID',
      owner: 'Jamula/FamilyTree owner',
      action: 'Keep Jamula/FamilyTree on main/squash, disabled with kill switch true, maxActive 1, $0 spend, build-test from app 15368, and 95/90 coverage.'
    });
  }

  const workflows = {};
  let files = null;
  try {
    files = await readdirImpl(workflowsDirectory);
  } catch (error) {
    blockers.push({
      id: 'WORKFLOWS_READ_FAILED',
      owner: 'Jamula/FamilyTree owner',
      action: `Restore the readable consumer workflow directory .github/workflows (${readFailure(error)}).`
    });
  }
  const expectedFiles = Object.keys(CONSUMER_WORKFLOWS);
  if (files !== null) {
    for (const file of files.filter(name => /^softwarefactory-.*\.ya?ml$/.test(name))) {
      if (!expectedFiles.includes(file)) {
        blockers.push({
          id: 'UNEXPECTED_WORKFLOW',
          owner: 'Jamula/FamilyTree owner',
          action: 'Review unexpected SoftwareFactory-prefixed consumer workflows; the readiness check recognizes only the four disabled callers.'
        });
        break;
      }
    }
  }
  for (const [file, expected] of Object.entries(CONSUMER_WORKFLOWS)) {
    let text = null;
    try {
      if (files !== null && !files.includes(file)) {
        blockers.push({
          id: 'WORKFLOW_MISSING',
          owner: 'Jamula/FamilyTree owner',
          action: `Restore the disabled, full-SHA-pinned consumer caller ${file}.`
        });
      } else if (files !== null) {
        text = await readFileImpl(join(workflowsDirectory, file), 'utf8');
      }
    } catch (error) {
      blockers.push({
        id: 'WORKFLOW_READ_FAILED',
        owner: 'Jamula/FamilyTree owner',
        action: `Restore a readable, disabled, full-SHA-pinned consumer caller ${file} (${readFailure(error)}).`
      });
    }
    if (text !== null) {
      const result = inspectConsumerWorkflow(text, expected);
      workflows[file] = result;
      if (!result.ok) {
        blockers.push({
          id: 'WORKFLOW_CONTRACT_INVALID',
          owner: 'Jamula/FamilyTree owner',
          action: `Restore manual-only, job-disabled, full-SHA-pinned wiring and disabled inputs for ${file}.`
        });
      }
    } else {
      workflows[file] = { job: expected.job, ref: null, pinned: false, enabled: null, manualOnly: false, inputsValid: false, ok: false };
    }
  }
  const refs = Object.values(workflows).map(workflow => workflow.ref).filter(Boolean);
  if (refs.length === expectedFiles.length && new Set(refs).size !== 1) {
    blockers.push({
      id: 'WORKFLOW_PINS_MISMATCH',
      owner: 'Jamula/FamilyTree owner',
      action: 'Align all four consumer callers to one reviewed full SoftwareFactory commit SHA.'
    });
  }
  return {
    command: 'readiness',
    repository: CONSUMER_REPOSITORY,
    ok: blockers.length === 0,
    ready: false,
    mutationsExecuted: 0,
    policy: {
      mode: policy?.mode ?? null,
      killSwitch: policy?.killSwitch ?? null,
      maxSpendUsd: policy?.maxSpendUsd ?? null,
      checks: policyValidation?.ok ? policy.checks : [],
      coverage: policyValidation?.ok ? policy.coverage : null
    },
    workflows,
    blockers: [...blockers, ...CONSUMER_BLOCKERS]
  };
}

export async function runCli(argv, io = {}) {
  const readFileImpl = io.readFile ?? readFile;
  const readdirImpl = io.readdir ?? readdir;
  const writeOut = io.writeOut ?? (text => process.stdout.write(`${text}\n`));
  const writeErr = io.writeErr ?? (text => process.stderr.write(`${text}\n`));
  const fetchImpl = io.fetch ?? globalThis.fetch;
  const env = io.env ?? process.env;

  const { command, flags } = parseArgs(argv);

  if (command === 'help' || command === '--help' || command === '-h') {
    writeOut(
      [
        'Usage: node tools/engineering-factory/cli.mjs <command> [options]',
        '',
        'Commands:',
        '  validate-policy --policy <path>',
        '  replay          --policy <path> --fixture <path> [--repo <owner/repo>] [--activate-shadow]',
        '  read-only-live  --policy <path> --repo <owner/repo> --pr <number> [--activate-shadow]',
        '  readiness       [--policy <path>] [--workflows <directory>] (offline; no mutations)'
      ].join('\n')
    );
    return 0;
  }

  if (command === 'readiness') {
    if ((flags.policy !== undefined && typeof flags.policy !== 'string') ||
        (flags.workflows !== undefined && typeof flags.workflows !== 'string')) {
      writeErr('ERROR: --policy and --workflows must specify paths');
      return 2;
    }
    const report = await consumerReadiness(
      flags.policy ?? '.github/softwarefactory-policy.json',
      flags.workflows ?? '.github/workflows',
      readFileImpl,
      readdirImpl
    );
    writeOut(JSON.stringify(report, null, 2));
    return report.ok ? 0 : 1;
  }

  if (command === 'validate-policy') {
    if (typeof flags.policy !== 'string') {
      writeErr('ERROR: --policy <path> is required');
      return 2;
    }
    const parsed = await readJsonFile(flags.policy, readFileImpl);
    const list = Array.isArray(parsed) ? parsed : [parsed];
    const results = list.map(entry => ({
      repository: typeof entry?.repository === 'string' ? entry.repository : 'unknown',
      ...validatePolicy(entry)
    }));
    const allOk = results.every(result => result.ok);
    writeOut(JSON.stringify({ command, ok: allOk, mutationsExecuted: 0, results }, null, 2));
    return allOk ? 0 : 1;
  }

  if (command === 'replay') {
    if (typeof flags.policy !== 'string' || typeof flags.fixture !== 'string') {
      writeErr('ERROR: --policy <path> and --fixture <path> are required');
      return 2;
    }
    const rawPolicy = await readJsonFile(flags.policy, readFileImpl);
    const selected = selectPolicy(rawPolicy, typeof flags.repo === 'string' ? flags.repo : null);
    if (!selected) {
      writeErr('ERROR: matching policy not found');
      return 1;
    }

    // Policies are stored disabled by default; --activate-shadow enables in-memory shadow evaluation only.
    const effectivePolicy =
      flags['activate-shadow'] === true ? { ...selected, mode: 'shadow', killSwitch: false } : selected;

    const fixture = await readJsonFile(flags.fixture, readFileImpl);
    const snapshotsByKey = fixture.snapshots ?? {};
    const mutationAdapter = new ShadowMutationAdapter();
    const adapter = createShadowEventAdapter({
      policy: effectivePolicy,
      policySource: 'trusted-default-branch',
      repositoryAllowlist: effectivePolicy.repositoryAllowlist ?? [effectivePolicy.repository],
      mutationAdapter,
      readAuthoritativeSnapshot: async ({ repository, pr, issue }) => {
        const key = `${repository}#${pr ?? issue ?? 'repo'}`;
        return snapshotsByKey[key] ?? snapshotsByKey.default ?? null;
      }
    });

    const eventResults = [];
    const benchmarkSamples = [];
    for (const event of fixture.events ?? []) {
      const outcome = await adapter.handleEvent(event, fixture.runtimeState ?? {});
      eventResults.push({
        deliveryId: event.deliveryId ?? 'unknown',
        type: event.type ?? 'unknown',
        state: outcome.state,
        reason: outcome.reason,
        shadow: outcome.shadow,
        executed: outcome.executed,
        mutationsExecuted: outcome.mutationsExecuted
      });
      if (Number.isFinite(event.receivedAtMs) && Number.isFinite(event.processedAtMs) && outcome.state !== 'ignored') {
        benchmarkSamples.push({
          occurredAtMs: event.receivedAtMs,
          decidedAtMs: event.processedAtMs
        });
      }
    }

    const metrics = computeDeliveryMetrics(fixture.metricsRecords ?? [], {
      windowDays: fixture.metricsWindowDays
    });
    const benchmark = benchmarkShadowVsHourly(benchmarkSamples, {
      pollIntervalMs: fixture.pollIntervalMs
    });

    const report = {
      command,
      shadow: true,
      repository: effectivePolicy.repository,
      policyMode: effectivePolicy.mode,
      killSwitch: effectivePolicy.killSwitch,
      mutationsExecuted: mutationAdapter.mutationsExecuted,
      plannedIntentsCount: mutationAdapter.plannedIntents.length,
      eventResults,
      metrics,
      benchmark
    };
    writeOut(JSON.stringify(report, null, 2));
    return 0;
  }

  if (command === 'read-only-live') {
    const repo = flags.repo;
    const prNum = Number(flags.pr);
    if (typeof flags.policy !== 'string' || !isValidRepoName(repo) || !Number.isSafeInteger(prNum) || prNum <= 0) {
      writeErr('ERROR: --policy <path>, --repo <owner/repo>, and positive integer --pr <number> are required');
      return 2;
    }
    const rawPolicy = await readJsonFile(flags.policy, readFileImpl);
    const selected = selectPolicy(rawPolicy, repo);
    if (!selected) {
      writeErr('ERROR: matching policy not found for repository');
      return 1;
    }
    const effectivePolicy =
      flags['activate-shadow'] === true ? { ...selected, mode: 'shadow', killSwitch: false } : selected;

    const reader = createGitHubMetadataReader({
      fetchImpl,
      token: env.GITHUB_TOKEN ?? null
    });
    const mutationAdapter = new ShadowMutationAdapter();
    const adapter = createShadowEventAdapter({
      policy: effectivePolicy,
      policySource: 'trusted-default-branch',
      repositoryAllowlist: effectivePolicy.repositoryAllowlist ?? [effectivePolicy.repository],
      mutationAdapter,
      readAuthoritativeSnapshot: ({ repository, pr }) => reader.readPullRequestSnapshot({ repository, pr })
    });

    const nowMs = Date.now();
    const outcome = await adapter.handleEvent({
      deliveryId: `cli-live-readonly-${repo}-${prNum}-${nowMs}`,
      type: 'manual_reconcile',
      repository: repo,
      pr: prNum,
      workflowRef: effectivePolicy.defaultBranch,
      receivedAtMs: nowMs,
      processedAtMs: Date.now()
    });

    writeOut(
      JSON.stringify(
        {
          command,
          shadow: true,
          readOnly: true,
          repository: repo,
          pr: prNum,
          state: outcome.state,
          reason: outcome.reason,
          evidence: outcome.evidence ?? null,
          mutationsExecuted: outcome.mutationsExecuted
        },
        null,
        2
      )
    );
    return 0;
  }

  writeErr(`ERROR: unknown command '${command}'`);
  return 2;
}

const isMain = process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href;
if (isMain) {
  runCli(process.argv.slice(2)).then(
    code => {
      process.exitCode = code;
    },
    err => {
      process.stderr.write(`ERROR: ${err?.message ?? 'CLI_FAILED'}\n`);
      process.exitCode = 1;
    }
  );
}
