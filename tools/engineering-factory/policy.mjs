// Versioned, strict, fail-closed per-repository policy schema and trusted loader.
// Never loads policy from an untrusted pull request head or fork.

export const SUPPORTED_POLICY_VERSION = 1;
export const ALLOWED_MERGE_METHODS = Object.freeze(['merge', 'squash', 'rebase']);
export const ALLOWED_SHADOW_MODES = Object.freeze(['disabled', 'shadow']);

const REQUIRED_KEYS = Object.freeze([
  'version',
  'repository',
  'defaultBranch',
  'mergeMethod',
  'mode',
  'killSwitch',
  'checks',
  'reviewers',
  'coverage',
  'owners',
  'maxActive',
  'creditLimit',
  'riskClasses'
]);

const OPTIONAL_KEYS = Object.freeze([
  'repositoryAllowlist',
  'maxSpendUsd',
  'priorities'
]);

const ALL_ALLOWED_KEYS = new Set([...REQUIRED_KEYS, ...OPTIONAL_KEYS]);

export const isPlainObject = value =>
  value !== null &&
  typeof value === 'object' &&
  !Array.isArray(value) &&
  Object.getPrototypeOf(value) === Object.prototype;

export const hasExactKeys = (value, keys) =>
  isPlainObject(value) &&
  Object.keys(value).length === keys.length &&
  keys.every(key => Object.hasOwn(value, key));

export const isNonEmptyText = value =>
  typeof value === 'string' && value.trim().length > 0 && value === value.trim();

export const isPositiveInt = value => Number.isSafeInteger(value) && value > 0;

export const isNonNegativeInt = value => Number.isSafeInteger(value) && value >= 0;

export const isUnique = values => new Set(values).size === values.length;

export const isSha40 = value => typeof value === 'string' && /^[0-9a-f]{40}$/.test(value);

export const normalizeIdentity = value => value.toLowerCase();

export const isValidRepoName = value =>
  isNonEmptyText(value) && /^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/.test(value);

export const isValidBranchName = value =>
  isNonEmptyText(value) &&
  !/[\s~^:?*[\]\\]/.test(value) &&
  !value.includes('..') &&
  !value.startsWith('/') &&
  !value.endsWith('/') &&
  !value.endsWith('.');

export const isValidRepoPath = path =>
  isNonEmptyText(path) &&
  !path.startsWith('/') &&
  !path.includes('\\') &&
  !path.includes('\0') &&
  !path.split('/').some(part => part === '..' || part === '.');

export function validatePolicy(policy) {
  const errors = [];
  if (!isPlainObject(policy)) {
    return Object.freeze({ ok: false, errors: Object.freeze(['POLICY_NOT_OBJECT']) });
  }

  for (const key of Object.keys(policy)) {
    if (!ALL_ALLOWED_KEYS.has(key)) {
      errors.push(`UNKNOWN_KEY:${key}`);
    }
  }
  for (const key of REQUIRED_KEYS) {
    if (!Object.hasOwn(policy, key)) {
      errors.push(`MISSING_KEY:${key}`);
    }
  }
  if (errors.length > 0) {
    return Object.freeze({ ok: false, errors: Object.freeze(errors) });
  }

  if (policy.version !== SUPPORTED_POLICY_VERSION) {
    errors.push('UNSUPPORTED_VERSION');
  }
  if (!isValidRepoName(policy.repository)) {
    errors.push('INVALID_REPOSITORY');
  }
  if (!isValidBranchName(policy.defaultBranch)) {
    errors.push('INVALID_DEFAULT_BRANCH');
  }
  if (!ALLOWED_MERGE_METHODS.includes(policy.mergeMethod)) {
    errors.push('INVALID_MERGE_METHOD');
  }
  if (!ALLOWED_SHADOW_MODES.includes(policy.mode)) {
    errors.push('INVALID_MODE');
  }
  if (typeof policy.killSwitch !== 'boolean') {
    errors.push('INVALID_KILL_SWITCH');
  }

  if (
    !Array.isArray(policy.checks) ||
    policy.checks.length === 0 ||
    policy.checks.some(
      check =>
        !hasExactKeys(check, ['name', 'appId']) ||
        !isNonEmptyText(check.name) ||
        !isPositiveInt(check.appId)
    ) ||
    !isUnique(policy.checks.map(check => check.name))
  ) {
    errors.push('INVALID_CHECKS');
  }

  if (
    !Array.isArray(policy.reviewers) ||
    policy.reviewers.length === 0 ||
    policy.reviewers.some(reviewer => !isNonEmptyText(reviewer)) ||
    !isUnique(policy.reviewers.map(normalizeIdentity))
  ) {
    errors.push('INVALID_REVIEWERS');
  }

  if (
    !hasExactKeys(policy.coverage, ['line', 'branch']) ||
    ![policy.coverage.line, policy.coverage.branch].every(
      value => Number.isFinite(value) && value >= 0 && value <= 100
    )
  ) {
    errors.push('INVALID_COVERAGE_THRESHOLDS');
  }

  if (
    !Array.isArray(policy.owners) ||
    policy.owners.length === 0 ||
    policy.owners.some(
      entry =>
        !hasExactKeys(entry, ['prefix', 'owner']) ||
        !isValidRepoPath(entry.prefix) ||
        !isNonEmptyText(entry.owner)
    ) ||
    !isUnique(policy.owners.map(entry => entry.prefix))
  ) {
    errors.push('INVALID_OWNERS');
  }

  if (!isPositiveInt(policy.maxActive)) {
    errors.push('INVALID_MAX_ACTIVE');
  }
  if (!Number.isFinite(policy.creditLimit) || policy.creditLimit <= 0) {
    errors.push('INVALID_CREDIT_LIMIT');
  }

  if (
    !Array.isArray(policy.riskClasses) ||
    policy.riskClasses.length === 0 ||
    policy.riskClasses.some(risk => !isNonEmptyText(risk)) ||
    !isUnique(policy.riskClasses)
  ) {
    errors.push('INVALID_RISK_CLASSES');
  }

  if (Object.hasOwn(policy, 'repositoryAllowlist')) {
    if (
      !Array.isArray(policy.repositoryAllowlist) ||
      policy.repositoryAllowlist.length === 0 ||
      policy.repositoryAllowlist.some(repo => !isValidRepoName(repo)) ||
      !isUnique(policy.repositoryAllowlist) ||
      !policy.repositoryAllowlist.includes(policy.repository)
    ) {
      errors.push('INVALID_REPOSITORY_ALLOWLIST');
    }
  }

  if (Object.hasOwn(policy, 'maxSpendUsd')) {
    // Shadow pilot enforces $0 incremental spend; non-zero spend fails closed.
    if (!Number.isFinite(policy.maxSpendUsd) || policy.maxSpendUsd !== 0) {
      errors.push('INVALID_MAX_SPEND_USD');
    }
  }

  if (Object.hasOwn(policy, 'priorities')) {
    if (
      !hasExactKeys(policy.priorities, ['min', 'max']) ||
      !Number.isSafeInteger(policy.priorities.min) ||
      !Number.isSafeInteger(policy.priorities.max) ||
      policy.priorities.min < 0 ||
      policy.priorities.max < policy.priorities.min
    ) {
      errors.push('INVALID_PRIORITIES');
    }
  }

  return Object.freeze({ ok: errors.length === 0, errors: Object.freeze(errors) });
}

export function validPolicy(policy) {
  return validatePolicy(policy).ok;
}

export function loadTrustedPolicy({
  policy,
  policySource,
  expectedRepository,
  repositoryAllowlist,
  isFork = false
} = {}) {
  if (policySource !== 'trusted-default-branch' || isFork === true) {
    return Object.freeze({ ok: false, reason: 'UNTRUSTED_POLICY', errors: Object.freeze(['UNTRUSTED_POLICY_SOURCE']) });
  }

  const validation = validatePolicy(policy);
  if (!validation.ok) {
    return Object.freeze({ ok: false, reason: 'INVALID_POLICY', errors: validation.errors });
  }

  if (!isValidRepoName(expectedRepository) || policy.repository !== expectedRepository) {
    return Object.freeze({ ok: false, reason: 'UNTRUSTED_POLICY', errors: Object.freeze(['REPOSITORY_MISMATCH']) });
  }

  if (repositoryAllowlist !== undefined) {
    if (
      !Array.isArray(repositoryAllowlist) ||
      repositoryAllowlist.length === 0 ||
      !repositoryAllowlist.every(isValidRepoName) ||
      !repositoryAllowlist.includes(policy.repository)
    ) {
      return Object.freeze({
        ok: false,
        reason: 'REPOSITORY_NOT_ALLOWLISTED',
        errors: Object.freeze(['REPOSITORY_NOT_ALLOWLISTED'])
      });
    }
  }

  return Object.freeze({ ok: true, reason: 'POLICY_TRUSTED', policy: Object.freeze({ ...policy }) });
}
