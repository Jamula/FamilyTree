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
const ISSUE_INTAKE_FILE = 'softwarefactory-issue-intake.yml';
const ISSUE_INTAKE_PIN = '8d29d6dd428dc6f79de28663191480a712c6af9c';
const ISSUE_INTAKE_USES = `Jamula/SoftwareFactory/.github/workflows/reusable-issue-intake.yml@${ISSUE_INTAKE_PIN}`;
const ISSUE_INTAKE_IF = "(github.event_name != 'workflow_dispatch' || github.ref == format('refs/heads/{0}', github.event.repository.default_branch)) && vars.FACTORY_ISSUE_INTAKE_ENABLED == 'true' && vars.FACTORY_KILL_SWITCH != 'true'";
const CONSUMER_WORKFLOWS = Object.freeze({
  'softwarefactory-shadow-replay.yml': {
    job: 'replay',
    workflow: 'shadow-tests.yml',
    inputs: {}
  },
  'softwarefactory-automode-enqueue.yml': {
    job: 'automode-shadow',
    workflow: 'reusable-automode-enqueue.yml',
    inputs: { factory_ref: 'pin', policy_path: '.github/softwarefactory-policy.json', enabled: false }
  },
  'softwarefactory-board-pages.yml': {
    job: 'board-pages',
    workflow: 'reusable-board-pages.yml',
    inputs: { factory_ref: 'pin', policy_path: '.github/softwarefactory-policy.json', enabled: false }
  },
  'softwarefactory-kpi-telemetry.yml': {
    job: 'kpi-telemetry',
    workflow: 'reusable-kpi-telemetry.yml',
    inputs: {
      factory_ref: 'pin',
      policy_path: '.github/softwarefactory-policy.json',
      enabled: false,
      share_with_software_factory: false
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

const INVALID_YAML = Symbol('invalid yaml');
const BLOCK_SCALAR = Symbol('block scalar');

function decodeQuotedScalar(value) {
  if (value.startsWith("'")) {
    const match = /^'((?:''|[^'])*)'\s*(?:#.*)?$/.exec(value);
    return match ? match[1].replace(/''/g, "'") : INVALID_YAML;
  }
  if (!value.startsWith('"')) return INVALID_YAML;
  const match = /^"((?:\\.|[^"\\])*)"\s*(?:#.*)?$/.exec(value);
  if (!match) return INVALID_YAML;
  const escapes = { '0': '\0', a: '\x07', b: '\b', t: '\t', n: '\n', v: '\v', f: '\f', r: '\r', e: '\x1b', ' ': ' ', '"': '"', '/': '/', '\\': '\\', N: '\u0085', _: '\u00a0', L: '\u2028', P: '\u2029' };
  let decoded = '';
  for (let index = 0; index < match[1].length; index += 1) {
    const char = match[1][index];
    if (char !== '\\') { decoded += char; continue; }
    const escaped = match[1][++index];
    if (Object.hasOwn(escapes, escaped)) { decoded += escapes[escaped]; continue; }
    const size = escaped === 'x' ? 2 : escaped === 'u' ? 4 : escaped === 'U' ? 8 : 0;
    const hex = match[1].slice(index + 1, index + 1 + size);
    if (!size || hex.length !== size || !/^[0-9a-f]+$/i.test(hex)) return INVALID_YAML;
    const codepoint = Number.parseInt(hex, 16);
    if (codepoint > 0x10ffff || (codepoint >= 0xd800 && codepoint <= 0xdfff)) return INVALID_YAML;
    decoded += String.fromCodePoint(codepoint);
    index += size;
  }
  return decoded;
}

function yamlScalar(text) {
  const value = text.trim();
  if (value.startsWith('"') || value.startsWith("'")) {
    const content = decodeQuotedScalar(value);
    return content === INVALID_YAML ? INVALID_YAML : { quoted: content };
  }
  const plain = value.replace(/\s+#.*$/, '').trim();
  if (/^[!&*[\]{},|>%'"\x60@]/.test(plain) || /^[-?:](?:\s|$)/.test(plain) || /:(?:\s|$)/.test(plain)) return INVALID_YAML;
  if (plain === 'false') return false;
  if (plain === 'true') return true;
  return plain;
}

function yamlDocumentMarker(line, marker) {
  return line === marker || (line.startsWith(marker) && /^[ \t]+(?:#.*)?$/.test(line.slice(marker.length)));
}

function yamlDocumentStart(lines) {
  let cursor = 0;
  let directive = false;
  let explicit = false;
  for (; cursor < lines.length; cursor += 1) {
    const line = lines[cursor];
    if (!line.trim() || line.trim().startsWith('#')) continue;
    if (/^ *%/.test(line)) {
      if (explicit || directive || !/^%YAML[ \t]+1\.[12](?:[ \t]+(?:#.*)?)?$/.test(line)) return -1;
      directive = true;
      continue;
    }
    if (yamlDocumentMarker(line, '---')) {
      if (explicit) return -1;
      explicit = true;
      continue;
    }
    if (yamlDocumentMarker(line, '...')) {
      if ((directive && !explicit) || lines.slice(cursor + 1).some(next => next.trim() && !next.trim().startsWith('#'))) return -1;
      return lines.length;
    }
    if (directive && !explicit) return -1;
    return cursor;
  }
  return directive && !explicit ? -1 : cursor;
}

function yamlMapping(text) {
  const lines = text.replace(/^\uFEFF/, '').split(/\r?\n/);
  const start = yamlDocumentStart(lines);
  if (start === -1) return INVALID_YAML;
  for (let index = 0; index < start; index += 1) {
    if (lines[index].startsWith('%')) lines[index] = '';
  }
  let cursor = 0;
  let documentStarted = false;
  const mapping = indent => {
    const result = new Map();
    while (cursor < lines.length) {
      const line = lines[cursor];
      if (!line.trim() || line.trim().startsWith('#')) { cursor += 1; continue; }
      if (indent === 0 && yamlDocumentMarker(line, '---')) {
        if (documentStarted) return INVALID_YAML;
        documentStarted = true;
        cursor += 1;
        continue;
      }
      if (indent === 0 && yamlDocumentMarker(line, '...')) {
        cursor += 1;
        if (lines.slice(cursor).some(next => next.trim() && !next.trim().startsWith('#'))) return INVALID_YAML;
        cursor = lines.length;
        return result;
      }
      if (indent === 0) documentStarted = true;
      const spaces = /^ */.exec(line)[0].length;
      if (spaces < indent) break;
      if (spaces !== indent || line[spaces] === '\t' || line.includes('\t')) return INVALID_YAML;
      const match = /^ *(?:(["'])([A-Za-z0-9_.-]+)\1|([A-Za-z0-9_.-]+)) *:(?=\s|$) *(.*)$/.exec(line);
      if (!match) return INVALID_YAML;
      const key = match[2] ?? match[3];
      const raw = match[4];
      if (result.has(key)) return INVALID_YAML;
      cursor += 1;
      let value = null;
      if (/^[|>](?:[+-]|[1-9]|[+-][1-9]|[1-9][+-])?\s*(?:#.*)?$/.test(raw)) {
        value = BLOCK_SCALAR;
        const indicator = /[1-9]/.exec(raw.split('#', 1)[0]);
        let contentIndent = indicator ? indent + Number(indicator[0]) : null;
        while (cursor < lines.length) {
          const next = lines[cursor];
          if (next.trim()) {
            const nextIndent = /^ */.exec(next)[0].length;
            if (nextIndent <= indent) break;
            if (next[nextIndent] === '\t') return INVALID_YAML;
            if (contentIndent === null) contentIndent = nextIndent;
            if (nextIndent < contentIndent) return INVALID_YAML;
          }
          cursor += 1;
        }
      } else if (raw.trim() && !raw.trim().startsWith('#')) {
        value = yamlScalar(raw);
        if (value === INVALID_YAML) return INVALID_YAML;
      } else {
        let next = cursor;
        while (next < lines.length && (!lines[next].trim() || lines[next].trim().startsWith('#'))) next += 1;
        if (next < lines.length && /^ */.exec(lines[next])[0].length > indent) {
          if (/^ */.exec(lines[next])[0].length !== indent + 2) return INVALID_YAML;
          value = mapping(indent + 2);
          if (value === INVALID_YAML) return INVALID_YAML;
        }
      }
      result.set(key, value);
    }
    return result;
  };
  const result = mapping(0);
  return cursor === lines.length ? result : INVALID_YAML;
}

function yamlMap(value) { return value instanceof Map ? value : null; }
function yamlText(value) { return typeof value === 'string' ? value : value?.quoted ?? null; }
function yamlCondition(value) {
  return value === false || /^\$\{\{\s*false\s*\}\}$/.test(yamlText(value) ?? '');
}

function workflowLineValues(text, key) {
  return [...text.matchAll(new RegExp(`^[ \\t]*${key}:[ \\t]*(\\S+)[ \\t]*$`, 'gm'))].map(match => match[1]);
}

function inspectIssueIntakeCaller(text) {
  const normalized = text.replace(/\r/g, '');
  const uses = workflowLineValues(normalized, 'uses');
  const factoryRefs = workflowLineValues(normalized, 'factory_ref');
  const references = [...normalized.matchAll(/Jamula\/SoftwareFactory\/\.github\/workflows\/[^\s'"]+/g)].map(match => match[0]);
  const ifLines = [...normalized.matchAll(/^[ \t]*if:[ \t]*(.*)$/gm)].map(match => match[1].trim());
  const enabledLines = workflowLineValues(normalized, 'enabled');
  const pinOk = uses.length === 1 && uses[0] === ISSUE_INTAKE_USES && references.length === 1;
  const factoryOk = factoryRefs.length === 1 && factoryRefs[0] === ISSUE_INTAKE_PIN;
  const gated = ifLines.length === 1 && ifLines[0] === ISSUE_INTAKE_IF;
  const templateEnabled = enabledLines.length === 1 && enabledLines[0] === 'true';
  return {
    job: 'intake',
    ref: pinOk ? ISSUE_INTAKE_PIN : null,
    pinned: pinOk,
    enabled: gated ? false : true,
    manualOnly: false,
    inputsValid: factoryOk && gated && templateEnabled,
    ok: pinOk && factoryOk && gated && templateEnabled
  };
}

function inspectConsumerWorkflow(text, expected) {
  const top = yamlMapping(text);
  const triggers = yamlMap(top instanceof Map ? top.get('on') : null);
  const jobs = yamlMap(top instanceof Map ? top.get('jobs') : null);
  const job = yamlMap(jobs?.get(expected.job));
  const inputs = yamlMap(job?.get('with')) ?? new Map();
  const uses = yamlText(job?.get('uses'));
  const prefix = `Jamula/SoftwareFactory/.github/workflows/${expected.workflow}@`;
  const ref = uses?.startsWith(prefix) ? uses.slice(prefix.length) : null;
  const pin = typeof ref === 'string' && /^[0-9a-f]{40}$/.test(ref) ? ref : null;
  const disabled = yamlCondition(job?.get('if'));
  const triggerOnly = triggers?.size === 1 && triggers.has('workflow_dispatch') &&
    triggers.get('workflow_dispatch') === null;
  const inputValues = {};
  for (const [key, expectedValue] of Object.entries(expected.inputs)) {
    const actual = inputs.get(key);
    const text = yamlText(actual);
    inputValues[key] = expectedValue === 'pin' ? text === pin && pin !== null :
      typeof expectedValue === 'boolean' ? actual === expectedValue : text === expectedValue;
  }
  const allowedInputs = Object.keys(expected.inputs);
  const inputsValid = Object.keys(inputValues).every(key => inputValues[key]) &&
    [...inputs.keys()].every(key => allowedInputs.includes(key)) &&
    (!job?.has('with') || yamlMap(job.get('with')) !== null);
  const valid = top instanceof Map && triggers !== null && jobs !== null &&
    triggerOnly && jobs.size === 1 && job !== null && pin !== null && disabled && inputsValid;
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

function softwareFactoryReference(value) {
  return /^Jamula\/SoftwareFactory\/\.github\/workflows\/[^@\s]+(?:@.*)?$/i.test(value);
}

function quoteStartsToken(text, index) {
  return index === 0 || /[\s{[,:]/.test(text[index - 1]);
}

function flowFields(raw) {
  const fields = [];
  let field = '';
  let quote = null;
  let depth = 0;
  if (!raw.trim().startsWith('{')) return null;
  let closed = false;
  const text = raw.trim().slice(1);
  for (const [index, char] of [...text].entries()) {
    if (quote) {
      field += char;
      if (char === quote && (quote === "'" || text[index - 1] !== '\\')) quote = null;
    } else if ((char === '"' || char === "'") && quoteStartsToken(text, index)) {
      field += char;
      quote = char;
    } else if (char === '{' || char === '[') {
      field += char;
      depth += 1;
    } else if (char === '}' || char === ']') {
      if (char === '}' && depth === 0) { fields.push(field); closed = true; break; }
      field += char;
      depth -= 1;
    } else if (char === ',' && depth === 0) {
      fields.push(field);
      field = '';
    } else {
      field += char;
    }
  }
  if (!closed || quote || depth !== 0) return null;
  const result = new Map();
  for (const entry of fields) {
    if (!entry.trim()) continue;
    const match = /^\s*(?:"((?:\\.|[^"\\])*)"|'((?:''|[^'])*)'|([A-Za-z0-9_.-]+))\s*:\s*(.*?)\s*$/.exec(entry);
    if (!match) return null;
    const key = match[1] !== undefined ? decodeQuotedScalar(`"${match[1]}"`) :
      match[2] !== undefined ? decodeQuotedScalar(`'${match[2]}'`) : match[3];
    if (key === INVALID_YAML) return null;
    if (result.has(key)) return null;
    result.set(key, match[4]);
  }
  return result;
}

function flowScalar(raw) {
  const value = raw.trim();
  return value.startsWith('"') || value.startsWith("'") ? decodeQuotedScalar(value) : value;
}

function stripFlowComment(line) {
  let quote = null;
  for (let index = 0; index < line.length; index += 1) {
    const char = line[index];
    if (quote) {
      if (char === quote && (quote === "'" || line[index - 1] !== '\\')) quote = null;
    } else if ((char === '"' || char === "'") && quoteStartsToken(line, index)) {
      quote = char;
    } else if (char === '#' && (index === 0 || /\s/.test(line[index - 1]))) {
      return line.slice(0, index);
    }
  }
  return line;
}

function flowText(lines, start, indent) {
  const parts = [stripFlowComment(lines[start]).trim()];
  for (const next of lines.slice(start + 1)) {
    const trimmed = stripFlowComment(next).trim();
    if (!trimmed) continue;
    if (/^ */.exec(next)[0].length <= indent) {
      if (trimmed.startsWith('}') || trimmed.startsWith(']')) parts.push(trimmed);
      break;
    }
    if (parts[parts.length - 1].endsWith('\\')) {
      parts[parts.length - 1] = parts[parts.length - 1].slice(0, -1);
      parts[parts.length - 1] += trimmed;
    } else {
      parts.push(trimmed);
    }
  }
  return parts.join(' ');
}

function flowJobCaller(raw) {
  const fields = flowFields(raw);
  if (!fields) return null;
  const uses = fields.get('uses');
  if (uses === undefined) return false;
  const value = flowScalar(uses);
  return value === INVALID_YAML || /^[&*!]/.test(value) ? true : softwareFactoryReference(value);
}

function yamlNodeProperty(raw) {
  return /^[&*!]/.test(raw.trim());
}

function continuedScalar(lines, index, indent) {
  const parts = [];
  for (const next of lines.slice(index + 1)) {
    if (!next.trim() || next.trim().startsWith('#')) continue;
    if (/^ */.exec(next)[0].length <= indent) break;
    parts.push(next.trim());
  }
  return parts.join(' ');
}

function continuedFlow(lines, index, indent) {
  for (let cursor = index + 1; cursor < lines.length; cursor += 1) {
    const line = lines[cursor];
    if (!line.trim() || line.trim().startsWith('#')) continue;
    if (/^ */.exec(line)[0].length <= indent) break;
    if (line.trim().startsWith('{')) return flowText(lines, cursor, indent);
    return null;
  }
  return null;
}

function callsSoftwareFactory(text) {
  const keys = [];
  const lines = text.replace(/^\uFEFF/, '').split(/\r?\n/);
  const significant = yamlDocumentStart(lines);
  if (significant === -1) return true;
  if (significant < lines.length) {
    for (const [index, line] of lines.entries()) {
      if (index <= significant) continue;
      if (line.startsWith('%') || yamlDocumentMarker(line, '---')) return true;
      if (yamlDocumentMarker(line, '...')) {
        if (lines.slice(index + 1).some(next => next.trim() && !next.trim().startsWith('#'))) return true;
        break;
      }
    }
    const prefix = /^---[ \t]+(?=\{)/.exec(lines[significant].trim());
    if (prefix) lines[significant] = lines[significant].trim().slice(prefix[0].length);
  }
  if (significant < lines.length && yamlNodeProperty(lines[significant])) return true;
  if (significant < lines.length && /^---[ \t]+[&*!]/.test(lines[significant].trim())) return true;
  if (significant < lines.length && lines[significant].trim().startsWith('{')) {
    const fields = flowFields(flowText(lines, significant, /^ */.exec(lines[significant])[0].length));
    if (!fields) return true;
    const jobs = fields.get('jobs');
    if (jobs === undefined) return false;
    if (yamlNodeProperty(jobs)) return true;
    const jobFields = flowFields(jobs);
    if (!jobFields) return true;
    for (const job of jobFields.values()) {
      if (yamlNodeProperty(job) || (job.trim().startsWith('{') && flowJobCaller(job) !== false)) return true;
    }
    return false;
  }
  const rootIndent = lines.slice(significant).filter(line => line.trim() && !line.trim().startsWith('#') &&
    !yamlDocumentMarker(line, '...'))
    .reduce((indent, line) => Math.min(indent, /^ */.exec(line)[0].length), Infinity);
  let blockIndent = null;
  for (const [index, line] of lines.entries()) {
    if (index < significant || !line.trim() || line.trim().startsWith('#')) continue;
    const indent = /^ */.exec(line)[0].length;
    if (blockIndent !== null) {
      if (indent > blockIndent) continue;
      blockIndent = null;
    }
    if (/^ *\?(?:[ \t]+|$)/.test(line) || /^ *:(?=[ \t]|$)/.test(line)) return true;
    const sequence = /^ *-(?: +|$)/.test(line);
    const match = /^ *(?:-[ \t]+)?(?:"((?:\\.|[^"\\])*)"|'((?:''|[^'])*)'|([A-Za-z0-9_.-]+))[ \t]*:[ \t]*(.*)$/.exec(line);
    const keyIndent = indent + (sequence ? 2 : 0);
    while (keys.length && keys[keys.length - 1].indent >= keyIndent) keys.pop();
    if (sequence && keys.length && keys[keys.length - 1].key === '-') keys.pop();
    if (sequence && keys.length && keys[keys.length - 1].key === 'steps') keys.push({ key: '-', indent });
    if (!match) continue;
    const key = match[1] !== undefined ? decodeQuotedScalar(`"${match[1]}"`) :
      match[2] !== undefined ? decodeQuotedScalar(`'${match[2]}'`) : match[3];
    if (key === INVALID_YAML) return true;
    const raw = match[4];
    const parent = keys[keys.length - 1];
    const grandparent = keys[keys.length - 2];
    const directJobUse = grandparent?.key === 'jobs' && grandparent.indent === rootIndent && key === 'uses';
    const stepUse = parent?.key === '-' && grandparent?.key === 'steps' &&
      keys[keys.length - 3]?.indent > rootIndent && keys[keys.length - 4]?.key === 'jobs';
    if (indent === rootIndent && key === 'jobs' && yamlNodeProperty(raw)) return true;
    if (parent?.key === 'jobs' && parent.indent === rootIndent && yamlNodeProperty(raw)) return true;
    const empty = !raw.trim() || raw.trim().startsWith('#');
    const continuation = empty ? continuedFlow(lines, index, keyIndent) : null;
    if (indent === rootIndent && key === 'jobs' && (raw.trim().startsWith('{') || continuation !== null)) {
      const fields = flowFields(continuation ?? flowText([raw, ...lines.slice(index + 1)], 0, indent));
      if (!fields) return true;
      for (const job of fields.values()) {
        if (yamlNodeProperty(job) || (job.trim().startsWith('{') && flowJobCaller(job) !== false)) return true;
      }
    }
    if (parent?.key === 'jobs' && parent.indent === rootIndent && (raw.trim().startsWith('{') || continuation !== null)) {
      const caller = flowJobCaller(continuation ?? flowText([raw, ...lines.slice(index + 1)], 0, keyIndent));
      if (caller !== false) return true;
    }
    if (/^[|>](?:[+-]|[1-9]|[+-][1-9]|[1-9][+-])?\s*(?:#.*)?$/.test(raw)) {
      blockIndent = keyIndent;
      if (key === 'uses' && (directJobUse || stepUse)) {
        const value = [];
        for (const next of lines.slice(index + 1)) {
          if (next.trim() && /^ */.exec(next)[0].length <= keyIndent) break;
          if (next.trim()) value.push(next.trim());
        }
        if (softwareFactoryReference(value.join(' '))) return true;
      }
      continue;
    }
    if (key === 'uses' && (directJobUse || stepUse)) {
      const scalar = raw.trim() && !raw.trim().startsWith('#') ? raw : continuedScalar(lines, index, keyIndent);
      if (yamlNodeProperty(scalar) || !scalar) return true;
      const value = yamlScalar(scalar);
      if (value === INVALID_YAML || softwareFactoryReference(yamlText(value) ?? '')) return true;
    }
    if (!raw.trim() || raw.trim().startsWith('#')) keys.push({ key, indent: keyIndent });
  }
  return false;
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
  const recognizedFiles = [...expectedFiles, ISSUE_INTAKE_FILE];
  if (files !== null) {
    for (const file of files.filter(name => /\.ya?ml$/i.test(name) && !recognizedFiles.includes(name))) {
      try {
        const text = await readFileImpl(join(workflowsDirectory, file), 'utf8');
        if (callsSoftwareFactory(text)) {
          blockers.push({
            id: 'UNEXPECTED_WORKFLOW',
            owner: 'Jamula/FamilyTree owner',
            action: `Review unexpected SoftwareFactory caller ${file}; the readiness check recognizes only the four disabled shadow callers and the disabled-at-rest issue-intake caller.`
          });
        }
      } catch (error) {
        blockers.push({
          id: 'WORKFLOW_READ_FAILED',
          owner: 'Jamula/FamilyTree owner',
          action: `Restore a readable workflow to inspect SoftwareFactory callers in ${file} (${readFailure(error)}).`
        });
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
  let issueIntake = { job: 'intake', ref: null, pinned: false, enabled: null, manualOnly: false, inputsValid: false, ok: false };
  if (files !== null && !files.includes(ISSUE_INTAKE_FILE)) {
    blockers.push({
      id: 'WORKFLOW_MISSING',
      owner: 'Jamula/FamilyTree owner',
      action: `Restore the disabled-at-rest, full-SHA-pinned issue-intake caller ${ISSUE_INTAKE_FILE}.`
    });
  } else if (files !== null) {
    try {
      const text = await readFileImpl(join(workflowsDirectory, ISSUE_INTAKE_FILE), 'utf8');
      issueIntake = inspectIssueIntakeCaller(text);
      if (!issueIntake.ok) {
        blockers.push({
          id: 'WORKFLOW_CONTRACT_INVALID',
          owner: 'Jamula/FamilyTree owner',
          action: `Restore the variable-gated, full-SHA-pinned issue-intake caller ${ISSUE_INTAKE_FILE}; do not activate it.`
        });
      }
    } catch (error) {
      blockers.push({
        id: 'WORKFLOW_READ_FAILED',
        owner: 'Jamula/FamilyTree owner',
        action: `Restore a readable disabled-at-rest issue-intake caller ${ISSUE_INTAKE_FILE} (${readFailure(error)}).`
      });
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
    issueIntake,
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
