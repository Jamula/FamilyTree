import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { readFile } from 'node:fs/promises';
import { basename } from 'node:path';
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
  assert.match(h.out.join('\n'), /readiness/);

  const u = captureIo();
  assert.equal(await runCli(['bogus'], u.io), 2);
  assert.match(u.err.join('\n'), /unknown command/);
});

test('CLI readiness verifies the checked-in disabled, pinned consumer wiring offline', async () => {
  const calls = [];
  const run = captureIo({
    fetch: () => { throw new Error('READINESS_MUST_NOT_USE_NETWORK'); },
    readdir: async directory => {
      calls.push(directory);
      return [
        'ci.yml',
        'softwarefactory-shadow-replay.yml',
        'softwarefactory-automode-enqueue.yml',
        'softwarefactory-board-pages.yml',
        'softwarefactory-kpi-telemetry.yml',
        'softwarefactory-issue-intake.yml'
      ];
    },
    readFile: async (file, encoding) => {
      calls.push(basename(file));
      return readFile(file, encoding);
    }
  });
  assert.equal(await runCli(['readiness'], run.io), 0);
  const report = JSON.parse(run.out.join('\n'));
  assert.equal(report.command, 'readiness');
  assert.equal(report.repository, 'Jamula/FamilyTree');
  assert.equal(report.ok, true);
  assert.equal(report.ready, false);
  assert.equal(report.mutationsExecuted, 0);
  assert.deepEqual(report.policy, {
    mode: 'disabled',
    killSwitch: true,
    maxSpendUsd: 0,
    checks: [{ name: 'build-test', appId: 15368 }],
    coverage: { line: 95, branch: 90 }
  });
  assert.equal(Object.keys(report.workflows).length, 4);
  for (const workflow of Object.values(report.workflows)) {
    assert.equal(workflow.ok, true);
    assert.equal(workflow.pinned, true);
    assert.equal(workflow.ref, 'e4f970140a047d2231da93d0417f4841b87ea589');
    assert.equal(workflow.enabled, false);
    assert.equal(workflow.manualOnly, true);
    assert.equal(workflow.inputsValid, true);
  }
  assert.equal(report.issueIntake.job, 'intake');
  assert.equal(report.issueIntake.ok, true);
  assert.equal(report.issueIntake.pinned, true);
  assert.equal(report.issueIntake.ref, '8d29d6dd428dc6f79de28663191480a712c6af9c');
  assert.equal(report.issueIntake.enabled, false);
  assert.equal(report.issueIntake.manualOnly, false);
  assert.equal(report.issueIntake.inputsValid, true);
  assert.deepEqual(report.blockers.map(blocker => blocker.id), [
    'CONSUMER_DISABLED', 'UPSTREAM_M01', 'SPELLBOOK_SEQUENCE', 'ORG_SETTINGS_UNVERIFIED', 'PROVIDER_AUTHORIZATION_UNVERIFIED'
  ]);
  assert.ok(report.blockers.every(blocker => blocker.owner && blocker.action));
  assert.deepEqual(calls, [
    'softwarefactory-policy.json',
    '.github/workflows',
    'ci.yml',
    'softwarefactory-shadow-replay.yml',
    'softwarefactory-automode-enqueue.yml',
    'softwarefactory-board-pages.yml',
    'softwarefactory-kpi-telemetry.yml',
    'softwarefactory-issue-intake.yml'
  ]);

  const subprocess = await execFileAsync(process.execPath, [cliPath, 'readiness']);
  assert.deepEqual(JSON.parse(subprocess.stdout), report);
});

const workflowNames = [
  'softwarefactory-shadow-replay.yml',
  'softwarefactory-automode-enqueue.yml',
  'softwarefactory-board-pages.yml',
  'softwarefactory-kpi-telemetry.yml'
];
const intakeCaller = 'softwarefactory-issue-intake.yml';

async function readinessFixture({ policy = null, workflow = {}, files = workflowNames, directoryError = null, omitIntake = false } = {}) {
  const source = new Map();
  const realPolicy = await readFile(repoPolicyPath, 'utf8');
  for (const name of [...workflowNames, intakeCaller]) {
    const path = new URL(`../../.github/workflows/${name}`, import.meta.url);
    source.set(name, await readFile(path, 'utf8'));
  }
  const listed = omitIntake || files.includes(intakeCaller) ? files : [...files, intakeCaller];
  return captureIo({
    readdir: async () => {
      if (directoryError) throw directoryError;
      return listed;
    },
    readFile: async path => {
      const name = basename(path);
      if (name === 'softwarefactory-policy.json') {
        if (policy instanceof Error) throw policy;
        return policy ?? realPolicy;
      }
      const replacement = workflow[name];
      if (replacement instanceof Error) throw replacement;
      return replacement === undefined ? source.get(name) : typeof replacement === 'string' ? replacement : replacement(source.get(name));
    }
  });
}

test('CLI readiness keeps issue intake disabled at rest on its reviewed pin', async () => {
  const pin = '8d29d6dd428dc6f79de28663191480a712c6af9c';
  const variants = [
    ['removed caller', text => text.replace(/^[ \t]*uses:.*$/m, '')],
    ['unreviewed uses', text => text.replace(`reusable-issue-intake.yml@${pin}`, `reusable-issue-intake.yml@${'a'.repeat(40)}`)],
    ['extra factory reference', text => `${text}\n# Jamula/SoftwareFactory/.github/workflows/other.yml@${pin}\n`],
    ['removed factory ref', text => text.replace(`factory_ref: ${pin}`, 'factory_ref:')],
    ['factory ref drift', text => text.replace(`factory_ref: ${pin}`, `factory_ref: ${'b'.repeat(40)}`)],
    ['removed gate', text => text.replace(/^[ \t]*if:.*$/m, '')],
    ['weakened gate', text => text.replace("vars.FACTORY_ISSUE_INTAKE_ENABLED == 'true' && ", '')],
    ['removed enabled input', text => text.replace('enabled: true', 'enabled:')],
    ['disabled template input', text => text.replace('enabled: true', 'enabled: false')]
  ];
  for (const [name, transform] of variants) {
    const run = await readinessFixture({ workflow: { [intakeCaller]: transform } });
    assert.equal(await runCli(['readiness'], run.io), 1, name);
    const report = JSON.parse(run.out.join('\n'));
    assert.equal(report.issueIntake.ok, false, name);
    assert.equal(report.mutationsExecuted, 0, name);
    assert.ok(report.blockers.some(entry => entry.id === 'WORKFLOW_CONTRACT_INVALID' && entry.action.includes(intakeCaller)), name);
    assert.ok(Object.values(report.workflows).every(workflow => workflow.ok && workflow.ref === 'e4f970140a047d2231da93d0417f4841b87ea589'), name);
  }

  const missing = await readinessFixture({ omitIntake: true });
  assert.equal(await runCli(['readiness'], missing.io), 1);
  assert.ok(JSON.parse(missing.out.join('\n')).blockers.some(entry => entry.id === 'WORKFLOW_MISSING' && entry.action.includes(intakeCaller)));

  const denied = await readinessFixture({
    workflow: { [intakeCaller]: Object.assign(new Error('denied'), { code: 'EACCES' }) }
  });
  assert.equal(await runCli(['readiness'], denied.io), 1);
  assert.ok(JSON.parse(denied.out.join('\n')).blockers.some(entry => entry.id === 'WORKFLOW_READ_FAILED' && entry.action.includes('EACCES')));
});

test('CLI readiness reports exact unsafe policy and workflow contracts without mutation', async () => {
  const policyVariants = [
    ['invalid JSON', 'not-json', 'POLICY_READ_FAILED'],
    ['missing policy', Object.assign(new Error('missing'), { code: 'ENOENT' }), 'POLICY_READ_FAILED'],
    ['invalid schema', '{}', 'POLICY_CONTRACT_INVALID'],
    ['enabled', JSON.stringify({ ...JSON.parse(await readFile(repoPolicyPath, 'utf8')), mode: 'shadow' }), 'POLICY_CONTRACT_INVALID'],
    ['spend cap', JSON.stringify({ ...JSON.parse(await readFile(repoPolicyPath, 'utf8')), maxSpendUsd: 1 }), 'POLICY_CONTRACT_INVALID']
  ];
  for (const [name, policy, blocker] of policyVariants) {
    const run = await readinessFixture({ policy });
    assert.equal(await runCli(['readiness'], run.io), 1, name);
    const report = JSON.parse(run.out.join('\n'));
    assert.equal(report.ok, false, name);
    assert.equal(report.ready, false, name);
    assert.equal(report.mutationsExecuted, 0, name);
    assert.ok(report.blockers.some(entry => entry.id === blocker), name);
  }

  const workflowVariants = [
    ['untrusted ref', name => name.replaceAll('e4f970140a047d2231da93d0417f4841b87ea589', 'main')],
    ['missing disabled condition', name => name.replace('if: ${{ false }}', '')],
    ['enabled job', name => name.replace('if: ${{ false }}', 'if: ${{ true }}')],
    ['automatic trigger', name => name.replace('  workflow_dispatch:', '  workflow_dispatch:\n  pull_request:')],
    ['duplicate trigger', name => `${name}\non:\n  push:\n`],
    ['wrong upstream workflow', name => name.replace('shadow-tests.yml', 'arbitrary.yml')],
    ['wrong job', name => name.replace('  replay:', '  unrelated:')],
    ['duplicate job', name => `${name}  other:\n    if: \${{ false }}\n`],
    ['read error', Object.assign(new Error('denied'), { code: 'EACCES' })]
  ];
  for (const [name, transform] of workflowVariants) {
    const run = await readinessFixture({ workflow: { [workflowNames[0]]: transform } });
    assert.equal(await runCli(['readiness'], run.io), 1, name);
    const report = JSON.parse(run.out.join('\n'));
    assert.equal(report.workflows[workflowNames[0]].ok, false, name);
    assert.equal(report.mutationsExecuted, 0, name);
    assert.ok(report.blockers.some(entry => entry.action.includes(workflowNames[0])), name);
  }

  const unsafeInputs = await readinessFixture({
    workflow: {
      [workflowNames[1]]: text => text.replace('enabled: false', 'enabled: true'),
      [workflowNames[2]]: text => text.replace('policy_path: .github/softwarefactory-policy.json', 'policy_path: attacker.json'),
      [workflowNames[3]]: text => text.replace('share_with_software_factory: false', 'share_with_software_factory: true')
    }
  });
  assert.equal(await runCli(['readiness'], unsafeInputs.io), 1);
  const unsafeReport = JSON.parse(unsafeInputs.out.join('\n'));
  for (const file of workflowNames.slice(1)) assert.equal(unsafeReport.workflows[file].inputsValid, false);

  const badFactoryRef = await readinessFixture({
    workflow: {
      [workflowNames[1]]: text => text.replace('factory_ref: e4f970140a047d2231da93d0417f4841b87ea589', 'factory_ref: main')
    }
  });
  assert.equal(await runCli(['readiness'], badFactoryRef.io), 1);
  assert.equal(JSON.parse(badFactoryRef.out.join('\n')).workflows[workflowNames[1]].inputsValid, false);

  const mismatched = await readinessFixture({
    workflow: { [workflowNames[1]]: text => text.replaceAll('e4f970140a047d2231da93d0417f4841b87ea589', 'f'.repeat(40)) }
  });
  assert.equal(await runCli(['readiness'], mismatched.io), 1);
  assert.ok(JSON.parse(mismatched.out.join('\n')).blockers.some(entry => entry.id === 'WORKFLOW_PINS_MISMATCH'));
});

test('CLI readiness parses workflow mappings without confusing whitespace or block-scalar decoys', async () => {
  const replay = workflowNames[0];
  const unsafe = [
    ['spaced automatic trigger', text => text.replace('  workflow_dispatch:', '  workflow_dispatch :\n  push :')],
    ['spaced duplicate trigger', text => text.replace('on:', 'on :\n  workflow_dispatch:\non:')],
    ['spaced extra job', text => `${text}  live :\n    if: \${{ true }}\n`],
    ['spaced duplicate job', text => `${text}  replay :\n    if: \${{ false }}\n`],
    ['block-scalar disabled job decoy', text => text.replace('    if: ${{ false }}', '    run: |\n      if: ${{ false }}\n      uses: fake')],
    ['block-scalar enabled job decoy', text => text.replace('    if: ${{ false }}', '    if: ${{ true }}\n    run: |\n      if: ${{ false }}')],
    ['root block scalar fake jobs', text => text.replace('jobs:', 'notes: |\n  jobs:\n    replay:\n      if: ${{ false }}')],
    ['block scalar fake input', text => text.replace('    if: ${{ false }}', '    if: ${{ false }}\n    with: |\n      enabled: false')],
    ['flow mapping', text => text.replace('  workflow_dispatch:', '  workflow_dispatch: {}')],
    ['flow trigger list', text => text.replace('  workflow_dispatch:', '  [push, workflow_dispatch]')],
    ['ambiguous quoted boolean', text => text.replace('if: ${{ false }}', 'if: "false"')]
  ];
  for (const [name, transform] of unsafe) {
    const run = await readinessFixture({ workflow: { [replay]: transform } });
    assert.equal(await runCli(['readiness'], run.io), 1, name);
    const report = JSON.parse(run.out.join('\n'));
    assert.equal(report.ok, false, name);
    assert.equal(report.workflows[replay].ok, false, name);
    assert.equal(report.mutationsExecuted, 0, name);
  }

  const valid = await readinessFixture({
    workflow: {
      [replay]: text => text.replace('on:', 'on :').replace('jobs:', 'jobs :').replace('  replay:', '  replay :')
        .replace('if: ${{ false }}', 'if : "${{ false }}" # explicitly disabled')
        .replace('  workflow_dispatch:', '  workflow_dispatch : # manual')
        .replace('name: SoftwareFactory synthetic replay', 'name: SoftwareFactory synthetic replay\nnotes: |\n  on:\n    push:\n  jobs:\n    live:\n      if: ${{ true }}')
    }
  });
  assert.equal(await runCli(['readiness'], valid.io), 0);
  const safe = JSON.parse(valid.out.join('\n'));
  assert.equal(safe.workflows[replay].ok, true);
  assert.equal(safe.workflows[replay].manualOnly, true);

  const nested = await readinessFixture({
    workflow: {
      [workflowNames[1]]: text => text.replace('    with:', '    notes: |\n      with:\n        enabled: true\n    with:')
    }
  });
  assert.equal(await runCli(['readiness'], nested.io), 0);
  assert.equal(JSON.parse(nested.out.join('\n')).workflows[workflowNames[1]].inputsValid, true);

  const realInput = await readinessFixture({
    workflow: {
      [workflowNames[1]]: text => text.replace('    with:', '    notes: |\n      with:\n        enabled: false\n    with:')
        .replace(/^      enabled: false$/m, '      enabled: true')
    }
  });
  assert.equal(await runCli(['readiness'], realInput.io), 1);
  assert.equal(JSON.parse(realInput.out.join('\n')).workflows[workflowNames[1]].inputsValid, false);
});

test('CLI readiness requires separation after unquoted mapping keys and preserves disabled conditions', async () => {
  const replay = workflowNames[0];
  const malformed = [
    ['condition', text => text.replace('if: ${{ false }}', 'if:${{ false }}')],
    ['spaced condition key', text => text.replace('if: ${{ false }}', 'if :${{ false }}')],
    ['root mapping', text => text.replace('jobs:', 'jobs:ignored')],
    ['nested mapping', text => text.replace('  replay:', '  replay:ignored')],
    ['trigger', text => text.replace('  workflow_dispatch:', '  workflow_dispatch:ignored')],
    ['uses', text => text.replace('uses: Jamula/', 'uses:Jamula/')]
  ];
  for (const [name, transform] of malformed) {
    const run = await readinessFixture({ workflow: { [replay]: transform } });
    assert.equal(await runCli(['readiness'], run.io), 1, name);
    const report = JSON.parse(run.out.join('\n'));
    assert.equal(report.ok, false, name);
    assert.equal(report.workflows[replay].ok, false, name);
  }

  const invalidInput = await readinessFixture({
    workflow: { [workflowNames[1]]: text => text.replace('enabled: false', 'enabled:false') }
  });
  assert.equal(await runCli(['readiness'], invalidInput.io), 1);
  assert.equal(JSON.parse(invalidInput.out.join('\n')).workflows[workflowNames[1]].inputsValid, false);

  for (const condition of ['false', '${{false}}', '${{  false  }}', '"${{ false }}"', "'${{ false }}'", 'false # disabled']) {
    const run = await readinessFixture({
      workflow: { [replay]: text => text.replace('if: ${{ false }}', `if:  ${condition}`) }
    });
    assert.equal(await runCli(['readiness'], run.io), 0, condition);
    const workflow = JSON.parse(run.out.join('\n')).workflows[replay];
    assert.equal(workflow.ok, true, condition);
    assert.equal(workflow.enabled, false, condition);
  }
});

test('CLI readiness requires unquoted boolean false for every disabled input', async () => {
  const targets = [
    [workflowNames[1], 'enabled'],
    [workflowNames[2], 'enabled'],
    [workflowNames[3], 'enabled'],
    [workflowNames[3], 'share_with_software_factory']
  ];
  for (const [file, key] of targets) {
    for (const value of ['"false"', "'false'", '"false" # disabled', "'false' # disabled", '${{ false }}', 'true', '"true"']) {
      const run = await readinessFixture({
        workflow: { [file]: text => text.replace(`${key}: false`, `${key}: ${value}`) }
      });
      assert.equal(await runCli(['readiness'], run.io), 1, `${file} ${key}: ${value}`);
      const report = JSON.parse(run.out.join('\n'));
      assert.equal(report.ok, false, `${file} ${key}: ${value}`);
      assert.equal(report.workflows[file].ok, false, `${file} ${key}: ${value}`);
      assert.equal(report.workflows[file].inputsValid, false, `${file} ${key}: ${value}`);
    }
  }

  const valid = await readinessFixture({
    workflow: {
      [workflowNames[1]]: text => text.replace('enabled: false', 'enabled :  false # explicitly disabled'),
      [workflowNames[2]]: text => text.replace('enabled: false', 'enabled: false # explicitly disabled'),
      [workflowNames[3]]: text => text.replace('enabled: false', 'enabled:  false')
        .replace('share_with_software_factory: false', 'share_with_software_factory : false # explicitly disabled')
    }
  });
  assert.equal(await runCli(['readiness'], valid.io), 0);
  for (const file of workflowNames.slice(1)) {
    const workflow = JSON.parse(valid.out.join('\n')).workflows[file];
    assert.equal(workflow.inputsValid, true, file);
    assert.equal(workflow.ok, true, file);
  }
});

test('CLI readiness fails closed for malformed YAML that resembles the supported subset', async () => {
  const replay = workflowNames[0];
  const malformed = [
    ['reserved plain scalar indicator', text => text.replace('permissions:', 'notes: @invalid\npermissions:')],
    ['colon at end of plain scalar', text => text.replace('permissions:', 'notes: invalid:\npermissions:')],
    ['colon before a comment in plain scalar', text => text.replace('permissions:', 'notes: invalid: # comment\npermissions:')],
    ['indented document start marker', text => `  ---\n${text}`],
    ['indented document end marker', text => `${text}  ...\n`],
    ['second document start marker', text => text.replace('on:', '---\non:')],
    ['implicit block indentation ends below the first content line', text => text.replace('permissions:', 'notes: |\n    first\n  invalid\npermissions:')],
    ['explicit block indentation is not met', text => text.replace('permissions:', 'notes: |2\n  valid\n invalid\npermissions:')],
    ['tab indentation in a block scalar', text => text.replace('permissions:', 'notes: |\n \tinvalid\npermissions:')]
  ];
  for (const [name, transform] of malformed) {
    const run = await readinessFixture({ workflow: { [replay]: transform } });
    assert.equal(await runCli(['readiness'], run.io), 1, name);
    const report = JSON.parse(run.out.join('\n'));
    assert.equal(report.ok, false, name);
    assert.equal(report.workflows[replay].ok, false, name);
  }

  const valid = await readinessFixture({
    workflow: {
      [replay]: text => `--- # document\n${text.replace('permissions:', 'notes: |2-\n  first\n   second\n\n  last\nmore: |\n  tab\tinside\nplain: value:part\npermissions:')}... # end\n# trailing\n`
    }
  });
  assert.equal(await runCli(['readiness'], valid.io), 0);
  assert.equal(JSON.parse(valid.out.join('\n')).workflows[replay].ok, true);
});

test('CLI readiness fails closed for missing, unexpected, or unreadable wiring and invalid flags', async () => {
  const missing = await readinessFixture({ files: workflowNames.slice(1) });
  assert.equal(await runCli(['readiness'], missing.io), 1);
  assert.ok(JSON.parse(missing.out.join('\n')).blockers.some(entry => entry.id === 'WORKFLOW_MISSING'));

  const extra = await readinessFixture({
    files: [...workflowNames, 'softwarefactory-extra.yml'],
    workflow: { 'softwarefactory-extra.yml': 'jobs:\n  live:\n    uses: Jamula/SoftwareFactory/.github/workflows/live.yml@main\n' }
  });
  assert.equal(await runCli(['readiness'], extra.io), 1);
  assert.ok(JSON.parse(extra.out.join('\n')).blockers.some(entry => entry.id === 'UNEXPECTED_WORKFLOW'));

  const denied = await readinessFixture({ directoryError: Object.assign(new Error('denied'), { code: 'EACCES' }) });
  assert.equal(await runCli(['readiness'], denied.io), 1);
  assert.ok(JSON.parse(denied.out.join('\n')).blockers.some(entry => entry.id === 'WORKFLOWS_READ_FAILED'));

  const input = captureIo({ readFile: async () => { throw new Error('unexpected'); } });
  assert.equal(await runCli(['readiness', '--policy'], input.io), 2);
  assert.equal(await runCli(['readiness', '--workflows'], input.io), 2);

  const overridden = await readinessFixture();
  assert.equal(await runCli(['readiness', '--policy', 'custom/softwarefactory-policy.json', '--workflows', 'custom/workflows'], overridden.io), 0);
});

test('CLI readiness locates workflow roots after YAML directives and fails closed for unsupported directives', async () => {
  const file = 'factory-directive.yml';
  const ref = 'Jamula/SoftwareFactory/.github/workflows/reusable-automode-enqueue.yml@main';
  const flow = `{ on: push, jobs: { live: { uses: '${ref}', with: { enabled: true } } } }`;
  const multiline = `{\n  on: push,\n  jobs: { live: { uses: '${ref}' } }\n}\n`;
  const unsafe = [
    ['no directive', flow],
    ['directive and document marker', `%YAML 1.2\n---\n${flow}`],
    ['directive and BOM', `\uFEFF%YAML 1.2\n---\n${flow}`],
    ['directive and CRLF', `%YAML 1.2\r\n---\r\n${flow}`],
    ['directive and comments', `# header\n%YAML 1.2 # version\n# document\n--- # start\n# mapping\n${flow}`],
    ['directive and multiline flow', `%YAML 1.2\n---\n${multiline}`],
    ['directive and same-line flow', `%YAML 1.2\n--- ${flow}`],
    ['1.1 directive', `%YAML 1.1\n---\n${flow}`],
    ['indented block root', `%YAML 1.2\n---\n  jobs:\n    live:\n      uses: ${ref}\n`],
    ['unsupported version', `%YAML 1.3\n---\n${flow}`],
    ['unsupported tag directive', `%TAG !factory! tag:example.com,2026:\n---\n${flow}`],
    ['unknown reserved directive', `%UNKNOWN ignored\n---\n${flow}`],
    ['malformed version', `%YAML 1.20\n---\n${flow}`],
    ['missing document marker', `%YAML 1.2\n${flow}`],
    ['directive before end marker only', `%YAML 1.2\n...\n`],
    ['duplicate directive', `%YAML 1.2\n%YAML 1.2\n---\n${flow}`],
    ['directive after marker', `---\n%YAML 1.2\n${flow}`],
    ['indented directive', `  %YAML 1.2\n---\n${flow}`],
    ['directive after flow', `${flow}\n%YAML 1.2\n---\n`],
    ['second document', `%YAML 1.2\n---\n${flow}\n---\n${flow}`],
    ['content after end marker', `...\n${flow}`],
    ['content after root end marker', `${flow}\n...\n${flow}`]
  ];
  for (const [name, text] of unsafe) {
    const run = await readinessFixture({ files: [...workflowNames, file], workflow: { [file]: text } });
    assert.equal(await runCli(['readiness'], run.io), 1, name);
    const report = JSON.parse(run.out.join('\n'));
    assert.equal(report.ok, false, name);
    assert.equal(report.ready, false, name);
    assert.equal(report.mutationsExecuted, 0, name);
    assert.ok(Object.values(report.workflows).every(workflow => workflow.ok), name);
    assert.ok(report.blockers.some(blocker => blocker.id === 'UNEXPECTED_WORKFLOW' && blocker.action.includes(file)), name);
  }

  for (const text of [
    `%YAML 1.2\n---\n{ name: '${ref}', jobs: { local: { uses: actions/checkout@main } } }\n`,
    `%YAML 1.1\n---\njobs:\n  local:\n    uses: actions/checkout@main\n... # end\n# trailing\n`,
    `%YAML 1.2\n---\n{ name: '${ref}' }\n... # end\n# trailing\n`,
    `...\n# empty document\n`
  ]) {
    const run = await readinessFixture({ files: [...workflowNames, file], workflow: { [file]: text } });
    assert.equal(await runCli(['readiness'], run.io), 0);
    assert.equal(JSON.parse(run.out.join('\n')).ok, true);
  }

  const expected = workflowNames[0];
  const supported = await readinessFixture({
    workflow: { [expected]: text => `%YAML 1.2 # version\n---\n${text}` }
  });
  assert.equal(await runCli(['readiness'], supported.io), 0);
  assert.equal(JSON.parse(supported.out.join('\n')).workflows[expected].ok, true);

  const bom = await readinessFixture({
    workflow: { [expected]: text => `\uFEFF%YAML 1.2\n---\n${text}` }
  });
  assert.equal(await runCli(['readiness'], bom.io), 0);
  assert.equal(JSON.parse(bom.out.join('\n')).workflows[expected].ok, true);

  const unsupported = await readinessFixture({
    workflow: { [expected]: text => `%YAML 1.3\n---\n${text}` }
  });
  assert.equal(await runCli(['readiness'], unsupported.io), 1);
  const invalid = JSON.parse(unsupported.out.join('\n'));
  assert.equal(invalid.workflows[expected].ok, false);
  assert.ok(invalid.blockers.some(blocker => blocker.id === 'WORKFLOW_CONTRACT_INVALID'));
});

test('CLI readiness discovers SoftwareFactory callers in unprefixed workflow YAML only', async () => {
  const ref = 'e4f970140a047d2231da93d0417f4841b87ea589';
  const caller = `name: Factory live
on:
  push:
jobs:
  live:
    uses: Jamula/SoftwareFactory/.github/workflows/reusable-automode-enqueue.yml@${ref}
    with:
      enabled: true
`;
  for (const file of ['factory-live.yml', 'factory-live.yaml', 'softwarefactory-extra.yml']) {
    const run = await readinessFixture({ files: [...workflowNames, file], workflow: { [file]: caller } });
    assert.equal(await runCli(['readiness'], run.io), 1, file);
    const report = JSON.parse(run.out.join('\n'));
    assert.equal(report.ok, false, file);
    assert.equal(report.ready, false, file);
    assert.equal(report.mutationsExecuted, 0, file);
    assert.equal(Object.keys(report.workflows).length, 4, file);
    assert.ok(Object.values(report.workflows).every(workflow => workflow.ok), file);
    assert.ok(report.blockers.some(blocker => blocker.id === 'UNEXPECTED_WORKFLOW' && blocker.action.includes(file)), file);
  }

  const quoted = await readinessFixture({
    files: [...workflowNames, 'factory-live.yml'],
    workflow: { 'factory-live.yml': caller.replace('jobs:', '"jobs":').replace('    uses:', '    "uses" :')
      .replace(`Jamula/SoftwareFactory/.github/workflows/reusable-automode-enqueue.yml@${ref}`,
        `"jamula/softwarefactory/.github/workflows/reusable-automode-enqueue.yml@${ref}" # caller`) }
  });
  assert.equal(await runCli(['readiness'], quoted.io), 1);
  assert.ok(JSON.parse(quoted.out.join('\n')).blockers.some(blocker => blocker.id === 'UNEXPECTED_WORKFLOW'));

  const disabled = await readinessFixture({
    files: [...workflowNames, 'factory-disabled.yml'],
    workflow: { 'factory-disabled.yml': caller.replace('  push:', '  workflow_dispatch:').replace('    with:', '    if: ${{ false }}\n    with:').replace('enabled: true', 'enabled: false') }
  });
  assert.equal(await runCli(['readiness'], disabled.io), 1);
  assert.ok(JSON.parse(disabled.out.join('\n')).blockers.some(blocker => blocker.id === 'UNEXPECTED_WORKFLOW'));

  const step = await readinessFixture({
    files: [...workflowNames, 'factory-step.yml'],
    workflow: { 'factory-step.yml': 'jobs:\n  local:\n    steps:\n      - name: Factory\n        uses: Jamula/SoftwareFactory/.github/workflows/live.yml@${{ github.sha }}\n' }
  });
  assert.equal(await runCli(['readiness'], step.io), 1);
  assert.ok(JSON.parse(step.out.join('\n')).blockers.some(blocker => blocker.id === 'UNEXPECTED_WORKFLOW'));

  const path = `Jamula/SoftwareFactory/.github/workflows/reusable-automode-enqueue.yml@${ref}`;
  for (const [name, text] of [
    ['flow job', `on: push\njobs:\n  live: { uses: "${path}", with: { enabled: true } }\n`],
    ['plain apostrophes', `on: push\njobs:\n  live: { name: Owner's automation, uses: ${path}, concurrency: owner's-factory }\n`],
    ['plain apostrophes multiline', `on: push\njobs:\n  live: {\n    name: Owner's automation,\n    uses: ${path},\n    concurrency: owner's-factory }\n`],
    ['BOM jobs first', `\uFEFFjobs:\n  live:\n    uses: ${path}\n`],
    ['BOM flow', `\uFEFF{ jobs: { live: { uses: '${path}' } } }\n`],
    ['second step', `jobs:\n  local:\n    steps:\n      - uses: actions/checkout@main\n      - uses: ${path}\n`],
    ['third step', `jobs:\n  local:\n    steps:\n      - uses: actions/checkout@main\n      - run: echo done\n      - name: Factory\n        uses: ${path}\n`],
    ['multiline flow job', `on: push\njobs:\n  live: {\n    uses: '${path}',\n    with: { enabled: true }\n  }\n`],
    ['root flow jobs', `on: push\njobs: { live: { uses: '${path}', with: { enabled: true } } }\n`],
    ['jobs continuation flow', `on: push\njobs:\n  { live: { uses: '${path}', with: { enabled: true } } }\n`],
    ['job continuation flow', `on: push\njobs:\n  live:\n    { uses: '${path}', with: { enabled: true } }\n`],
    ['multiline job continuation flow', `on: push\njobs:\n  live: # value follows\n    # caller\n    {\n      uses: '${path}',\n      with: { enabled: true }\n    }\n`],
    ['root multiline flow jobs', `on: push\njobs: {\n  # caller\n  live: { uses: '${path}', with: { enabled: true } }\n}\n`],
    ['escaped quoted reference', `on: push\njobs:\n  live:\n    uses: "\\u004aamula/SoftwareFactory/.github/workflows/reusable-automode-enqueue.yml@${ref}"\n`],
    ['escaped flow reference', `on: push\njobs:\n  live: { uses: "\\u004aamula/SoftwareFactory/.github/workflows/reusable-automode-enqueue.yml@${ref}" }\n`],
    ['escaped root flow reference', `on: push\njobs: { live: { uses: "\\u004aamula/SoftwareFactory/.github/workflows/reusable-automode-enqueue.yml@${ref}" } }\n`],
    ['escaped flow key', `on: push\njobs:\n  live: { "\\u0075ses": '${path}', with: { enabled: true } }\n`],
    ['escaped block jobs key', `on: push\n"\\u006aobs":\n  live:\n    uses: ${path}\n`],
    ['escaped block uses key', `on: push\njobs:\n  live:\n    "u\\u0073es": ${path}\n`],
    ['whole document flow', `{ on: push, jobs: { live: { uses: '${path}', with: { enabled: true } } } }\n`],
    ['whole multiline document flow', `{\n  on: push,\n  "\\u006aobs": { live: { "\\u0075ses": '${path}' } }\n}\n`],
    ['flow quoted continuation', `on: push\njobs:\n  live: { uses: "Jamula/SoftwareFactory/.github/\\\n    workflows/reusable-automode-enqueue.yml@${ref}" }\n`],
    ['same-line root anchor', `&root { on: push, jobs: { live: { uses: '${path}' } } }\n`],
    ['preceding root anchor', `&root\n{ on: push, jobs: { live: { uses: '${path}' } } }\n`],
    ['document root anchor', `--- &root\n{ on: push, jobs: { live: { uses: '${path}' } } }\n`],
    ['document-prefixed flow', `--- {on: push, jobs: {live: {uses: '${path}', with: {enabled: true}}}}\n`],
    ['document-prefixed multiline flow', `--- {on: push,\n  jobs: {live: {uses: '${path}'}}}\n`],
    ['tab before jobs colon', `on: push\njobs\t:\n  live:\n    uses: ${path}\n`],
    ['tab before job colon', `on: push\njobs:\n  live\t:\n    uses: ${path}\n`],
    ['tab before uses colon', `on: push\njobs:\n  live:\n    uses\t: ${path}\n`],
    ['tab after uses colon', `on: push\njobs:\n  live:\n    uses:\t${path}\n`],
    ['explicit uses key', `on: push\njobs:\n  live:\n    ? uses\n    : ${path}\n`],
    ['explicit jobs key', `on: push\n? jobs\n:\n  live:\n    uses: ${path}\n`],
    ['explicit quoted key', `on: push\njobs:\n  live:\n    ? "uses"\n    : ${path}\n`],
    ['duplicate decoded flow key', `on: push\njobs:\n  live: { uses: actions/checkout@main, "\\u0075ses": '${path}' }\n`],
    ['continued reference', `on: push\njobs:\n  live:\n    uses:\n      ${path}\n`],
    ['continued commented reference', `on: push\njobs:\n  live:\n    uses: # reference follows\n      # caller\n      ${path}\n`],
    ['jobs anchor', `on: push\njobs: &factory_jobs\n  live:\n    uses: ${path}\n`],
    ['job anchor', `on: push\njobs:\n  live: &factory_job\n    uses: ${path}\n`],
    ['reference anchor', `on: push\njobs:\n  live:\n    uses: &factory_ref ${path}\n`],
    ['unresolved reference', `on: push\njobs:\n  live:\n    uses:\n`],
    ['flow job with comment', `on: push\njobs:\n  live: {\n    # caller\n    uses: '${path}',\n    with: { enabled: true }\n  }\n`],
    ['flow job with quoted hash', `on: push\njobs:\n  live: { uses: '${path}', with: { note: "hash # value" },\n    # caller\n    if: true }\n`],
    ['folded job', `on: push\njobs:\n  live:\n    uses: >-\n      ${path}\n`],
    ['folded step', `jobs:\n  local:\n    steps:\n      - uses: >-\n          ${path}\n`]
  ]) {
    const run = await readinessFixture({ files: [...workflowNames, 'factory-live.yml'], workflow: { 'factory-live.yml': text } });
    assert.equal(await runCli(['readiness'], run.io), 1, name);
    assert.ok(JSON.parse(run.out.join('\n')).blockers.some(blocker => blocker.id === 'UNEXPECTED_WORKFLOW'), name);
  }

  for (const text of [
    'jobs:\n  local: { uses: actions/checkout@main, with: { uses: Jamula/SoftwareFactory/.github/workflows/fake.yml@main } }\n',
    'jobs: { local: { uses: actions/checkout@main, with: { uses: Jamula/SoftwareFactory/.github/workflows/fake.yml@main } } }\n',
    'jobs:\n  { local: { uses: actions/checkout@main } }\n',
    'jobs:\n  local:\n    { uses: actions/checkout@main }\n',
    'jobs:\n  local: { uses: actions/checkout@main, with: { note: "quoted # value" } }\n',
    'jobs:\n  local:\n    steps:\n      - run: |\n          ? uses\n          : ignored\n',
    'jobs:\n  local:\n    uses: >-\n      actions/checkout@main\n'
  ]) {
    const run = await readinessFixture({ files: [...workflowNames, 'factory-safe.yml'], workflow: { 'factory-safe.yml': text } });
    assert.equal(await runCli(['readiness'], run.io), 0);
  }

  const unrelated = `name: Jamula/SoftwareFactory
on: push
env:
  uses: Jamula/SoftwareFactory/.github/workflows/not-a-caller.yml@main
jobs:
  local:
    runs-on: ubuntu-latest
    steps:
      # uses: Jamula/SoftwareFactory/.github/workflows/comment.yml@main
      - name: Jamula/SoftwareFactory/.github/workflows/name.yml@main
        run: |
          uses: Jamula/SoftwareFactory/.github/workflows/script.yml@main
      - uses: actions/checkout@main
      - run: echo done
    env:
      uses: Jamula/SoftwareFactory/.github/workflows/env.yml@main
`;
  const names = ['softwarefactory-extra.yml', 'softwarefactory-extra.yaml', 'ci.yaml', 'factory-notes.txt'];
  const reads = [];
  const safe = await readinessFixture({
    files: [...workflowNames, ...names],
    workflow: Object.fromEntries(names.map(name => [name, name.endsWith('.txt') ? caller : unrelated]))
  });
  const originalRead = safe.io.readFile;
  safe.io.readFile = (path, encoding) => {
    reads.push(basename(path));
    return originalRead(path, encoding);
  };
  assert.equal(await runCli(['readiness'], safe.io), 0);
  assert.equal(JSON.parse(safe.out.join('\n')).ok, true);
  assert.ok(names.filter(name => name.endsWith('.yml') || name.endsWith('.yaml')).every(name => reads.includes(name)));
  assert.ok(!reads.includes('factory-notes.txt'));

  const denied = await readinessFixture({
    files: [...workflowNames, 'factory-live.yml'],
    workflow: { 'factory-live.yml': Object.assign(new Error('denied'), { code: 'EACCES' }) }
  });
  assert.equal(await runCli(['readiness'], denied.io), 1);
  assert.ok(JSON.parse(denied.out.join('\n')).blockers.some(blocker => blocker.id === 'WORKFLOW_READ_FAILED' && blocker.action.includes('factory-live.yml')));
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
