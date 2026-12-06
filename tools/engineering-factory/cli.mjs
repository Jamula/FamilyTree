#!/usr/bin/env node
// Read-only shadow dry-run CLI for the engineering factory delivery controller.
// Supports synthetic replay fixtures, policy validation, and strictly read-only
// (GET-only) GitHub metadata evaluation. Executes zero live mutations.

import { readFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';
import { createGitHubMetadataReader, createShadowEventAdapter, ShadowMutationAdapter } from './adapter.mjs';
import { benchmarkShadowVsHourly, computeDeliveryMetrics } from './metrics.mjs';
import { isValidRepoName, validatePolicy } from './policy.mjs';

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

export async function runCli(argv, io = {}) {
  const readFileImpl = io.readFile ?? readFile;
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
        '  read-only-live  --policy <path> --repo <owner/repo> --pr <number> [--activate-shadow]'
      ].join('\n')
    );
    return 0;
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
