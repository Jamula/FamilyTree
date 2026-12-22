'use strict';

// FamilyTree v0.1.0 audited static public shell service worker (#17).
// Strict zero-private-cache invariant:
// - Caches ONLY explicit static, non-personal public shell assets.
// - NEVER caches /api/*, /auth/*, /private*, /demo/workbench, query strings,
//   non-GET requests, cookies, Authorization headers, navigation/document
//   requests, only-if-cached/force-cache requests, or no-store/private responses.
// - Rejects trailing-dot prefix bypasses (/private./tree, /api./v1) and Vary: Origin.
// - Never uses IndexedDB, localStorage, sessionStorage, or Background Sync.
// - Purges stale caches on activate and purges all caches on sign-out/revocation.

const SHELL_CACHE_NAME = 'familytree-public-shell-v0.1.0-2';
const SHELL_CACHE_PREFIX = 'familytree-public-shell-';
const SHELL_LOCK_NAME = 'familytree-public-shell-mutations';
const CACHE_WRITE_TIMEOUT_MS = 2000;

const PUBLIC_SHELL_ASSETS = Object.freeze([
  '/manifest.webmanifest',
  '/icons/familytree.svg',
  '/icons/familytree-192.png',
  '/icons/familytree-512.png',
  '/icons/apple-touch-icon.png',
]);

const SHELL_CONTENT_TYPES_BY_PATH = Object.freeze({
  '/manifest.webmanifest': 'application/manifest+json',
  '/icons/familytree.svg': 'image/svg+xml',
  '/icons/familytree-192.png': 'image/png',
  '/icons/familytree-512.png': 'image/png',
  '/icons/apple-touch-icon.png': 'image/png',
});

const BLOCKED_PATH_PREFIXES = Object.freeze([
  '/api',
  '/auth',
  '/private',
  '/demo/workbench',
  '/signout',
  '/logout',
]);

const SIGN_OUT_PATHS = Object.freeze([
  '/auth/logout',
  '/auth/signout',
  '/private/signout',
  '/signout',
  '/logout',
]);

const ALLOWED_SHELL_CONTENT_TYPES = Object.freeze([
  'application/manifest+json',
  'image/svg+xml',
  'image/png',
]);

const PURGE_MESSAGE_TYPES = Object.freeze([
  'FAMILYTREE_PURGE_CACHES',
  'FAMILYTREE_SIGN_OUT',
  'FAMILYTREE_REVOKE_SESSION',
  'FAMILYTREE_SWITCH_FAMILY',
]);

let cacheGeneration = 0;
let cacheMutationQueue = Promise.resolve();

function normalizePathname(rawPathname) {
  if (typeof rawPathname !== 'string' || !rawPathname.startsWith('/')) {
    return '';
  }
  try {
    return decodeURIComponent(rawPathname).toLowerCase();
  } catch {
    return rawPathname.toLowerCase();
  }
}

function matchesPrefix(pathname, prefix) {
  return pathname === prefix || pathname.startsWith(prefix + '/');
}

function matchesBlockedPrefix(pathname) {
  return BLOCKED_PATH_PREFIXES.some((prefix) => {
    if (prefix === '/private') {
      return pathname === '/private' || pathname.startsWith('/private/') || pathname.startsWith('/private-');
    }
    return matchesPrefix(pathname, prefix);
  });
}

function stripTrailingDots(segment) {
  let end = segment.length;
  while (end > 0 && segment.charCodeAt(end - 1) === 46) {
    end -= 1;
  }
  return segment.slice(0, end);
}

function canonicalizeBlockedPathname(pathname) {
  const segments = pathname.split('/');
  let changed = false;
  for (let index = 0; index < segments.length; index += 1) {
    const stripped = stripTrailingDots(segments[index]);
    if (stripped !== segments[index]) {
      segments[index] = stripped;
      changed = true;
    }
  }
  return changed ? segments.join('/') : pathname;
}

function isBlockedPath(rawPathname) {
  const pathname = normalizePathname(rawPathname);
  if (!pathname) {
    return true;
  }
  if (matchesBlockedPrefix(pathname)) {
    return true;
  }
  // /private./tree and /api./v1 are the same blocked prefixes after trailing-dot
  // removal. Trailing slashes (/private/, /api/) already match the prefix.
  const canonical = canonicalizeBlockedPathname(pathname);
  return canonical !== pathname && matchesBlockedPrefix(canonical);
}

function hasMalformedPercentEncoding(rawPathname) {
  try {
    decodeURIComponent(rawPathname);
    return false;
  } catch {
    return true;
  }
}

function isSignOutPath(rawPathname) {
  const pathname = normalizePathname(rawPathname);
  return SIGN_OUT_PATHS.some((path) => matchesPrefix(pathname, path));
}

function hasHeader(headers, name) {
  return Boolean(headers && typeof headers.has === 'function' && headers.has(name));
}

function getHeader(headers, name) {
  if (!headers || typeof headers.get !== 'function') {
    return '';
  }
  return (headers.get(name) || '').trim();
}

function hasSensitiveRequestHeaders(headers) {
  return (
    hasHeader(headers, 'authorization') ||
    hasHeader(headers, 'proxy-authorization') ||
    hasHeader(headers, 'cookie') ||
    hasHeader(headers, 'x-csrf-token')
  );
}

function hasForbiddenCacheDirective(cacheControlValue, pragmaValue) {
  const tokens = (cacheControlValue || '')
    .toLowerCase()
    .split(',')
    .map((part) => part.trim().split('=')[0].trim())
    .filter(Boolean);

  if (
    tokens.includes('no-store') ||
    tokens.includes('no-cache') ||
    tokens.includes('private') ||
    tokens.includes('must-revalidate')
  ) {
    return true;
  }

  const pragma = (pragmaValue || '').toLowerCase();
  return pragma.includes('no-cache');
}

function hasSensitiveVaryHeader(varyValue) {
  const tokens = (varyValue || '')
    .toLowerCase()
    .split(',')
    .map((part) => part.trim())
    .filter(Boolean);

  return tokens.some((token) =>
    token === '*' || token === 'cookie' || token === 'authorization'
    || token === 'proxy-authorization' || token === 'x-csrf-token'
    || token === 'origin');
}

function isCacheableRequest(request, expectedOrigin) {
  if (!request || request.method !== 'GET') {
    return false;
  }
  if (request.credentials === 'include') {
    return false;
  }
  // A shared HTTP cache must not satisfy or store these shell requests.
  if (request.cache === 'only-if-cached' || request.cache === 'force-cache') {
    return false;
  }
  if (request.mode === 'navigate' || request.destination === 'document') {
    return false;
  }
  if (hasSensitiveRequestHeaders(request.headers)) {
    return false;
  }

  let parsedUrl;
  try {
    parsedUrl = new URL(request.url, expectedOrigin);
  } catch {
    return false;
  }

  if (parsedUrl.origin !== expectedOrigin) {
    return false;
  }
  if (parsedUrl.href.includes('?') || parsedUrl.href.includes('#')) {
    return false;
  }
  if (isBlockedPath(parsedUrl.pathname)) {
    return false;
  }
  // Malformed percent-encoding stays non-blocked and is also not allowlisted.
  if (hasMalformedPercentEncoding(parsedUrl.pathname)) {
    return false;
  }

  return PUBLIC_SHELL_ASSETS.includes(parsedUrl.pathname);
}

function isCacheableResponse(response, expectedOrigin, expectedPathname) {
  if (!response || response.status !== 200 || response.ok !== true) {
    return false;
  }
  if (!Object.prototype.hasOwnProperty.call(SHELL_CONTENT_TYPES_BY_PATH, expectedPathname)) {
    return false;
  }
  if (response.redirected === true) {
    return false;
  }
  if (response.type !== 'basic') {
    return false;
  }
  if (!response.url) {
    return false;
  }
  let responseUrl;
  try {
    responseUrl = new URL(response.url);
  } catch {
    return false;
  }
  if (
    responseUrl.origin !== expectedOrigin ||
    responseUrl.pathname !== expectedPathname ||
    responseUrl.href.includes('?') ||
    responseUrl.href.includes('#')
  ) {
    return false;
  }
  // Note: Per the Fetch Standard, Set-Cookie is a forbidden response-header name
  // hidden from browser Service Worker JS on `basic` responses. Checking it here
  // is defense-in-depth for non-browser harnesses only; primary enforcement relies
  // on `credentials: 'omit'` and a server-side cookie-free static-asset contract.
  if (
    hasHeader(response.headers, 'set-cookie') ||
    hasHeader(response.headers, 'www-authenticate')
  ) {
    return false;
  }

  const cacheControl = getHeader(response.headers, 'cache-control');
  const pragma = getHeader(response.headers, 'pragma');
  if (hasForbiddenCacheDirective(cacheControl, pragma)) {
    return false;
  }

  const vary = getHeader(response.headers, 'vary');
  if (hasSensitiveVaryHeader(vary)) {
    return false;
  }

  const contentType = getHeader(response.headers, 'content-type')
    .toLowerCase()
    .split(';')[0]
    .trim();
  return ALLOWED_SHELL_CONTENT_TYPES.includes(contentType)
    && SHELL_CONTENT_TYPES_BY_PATH[expectedPathname] === contentType;
}

function enqueueCacheMutation(operation) {
  const result = cacheMutationQueue.then(operation);
  // Keep later mutations runnable without hiding an earlier operation's rejection.
  cacheMutationQueue = result.then(() => undefined, () => undefined);
  return result;
}

function shellLocks(cacheStorage) {
  if ('locks' in cacheStorage) {
    return cacheStorage.locks && typeof cacheStorage.locks.request === 'function'
      ? cacheStorage.locks : undefined;
  }
  return typeof navigator !== 'undefined' && navigator && navigator.locks
    && typeof navigator.locks.request === 'function' ? navigator.locks : undefined;
}

function withShellLock(cacheStorage, operation, allowWithoutLock = false) {
  const locks = shellLocks(cacheStorage);
  if (locks) {
    return locks.request(SHELL_LOCK_NAME, operation);
  }
  return allowWithoutLock ? operation() : Promise.resolve();
}

async function openInitialShellCache(cacheStorage, updating) {
  return withShellLock(cacheStorage, async () => {
    const keys = await cacheStorage.keys();
    if (keys.includes(SHELL_CACHE_NAME)) {
      return cacheStorage.open(SHELL_CACHE_NAME);
    }
    if (updating && !keys.some((key) => key.startsWith(SHELL_CACHE_PREFIX))) {
      return undefined;
    }
    return cacheStorage.open(SHELL_CACHE_NAME);
  });
}

async function existingShellCache(cacheStorage) {
  return withShellLock(cacheStorage, async () => {
    const keys = await cacheStorage.keys();
    return keys.includes(SHELL_CACHE_NAME) ? cacheStorage.open(SHELL_CACHE_NAME) : undefined;
  });
}

async function boundedCachePut(cache, pathname, response, timeoutMs) {
  const copy = response.clone();
  let timer;
  const timedOut = new Error('FamilyTree shell cache write timed out');
  const timeout = new Promise((_, reject) => {
    timer = setTimeout(() => reject(timedOut), timeoutMs);
  });
  const write = Promise.resolve().then(() => cache.put(pathname, copy));
  try {
    await Promise.race([write, timeout]);
  } catch (error) {
    if (error === timedOut) {
      if (copy.body && !copy.body.locked) {
        copy.body.cancel().catch(() => undefined);
      }
      // A late Cache API completion must not resurrect an entry after revocation.
      write.then(() => cache.delete(pathname), () => undefined);
    }
    throw error;
  } finally {
    clearTimeout(timer);
  }
}

function putShellAsset(cacheStorage, cache, pathname, response, generation, timeoutMs = CACHE_WRITE_TIMEOUT_MS) {
  return enqueueCacheMutation(() => withShellLock(cacheStorage, async () => {
    if (generation === cacheGeneration && (await cacheStorage.keys()).includes(SHELL_CACHE_NAME)) {
      await boundedCachePut(cache, pathname, response, timeoutMs);
    }
  }));
}

async function purgeAllCaches(cacheStorage) {
  const keys = await cacheStorage.keys();
  await Promise.all(keys.map((key) => cacheStorage.delete(key)));
}

function invalidateShellCache(cacheStorage) {
  cacheGeneration++;
  return enqueueCacheMutation(() => withShellLock(cacheStorage, () => purgeAllCaches(cacheStorage), true));
}

async function purgeStaleCaches(cacheStorage) {
  const keys = await cacheStorage.keys();
  await Promise.all(
    keys
      .filter((key) => key !== SHELL_CACHE_NAME)
      .map((key) => cacheStorage.delete(key)),
  );
}

async function precachePublicShell(cacheStorage, fetchImpl, origin, updating = false) {
  const generation = cacheGeneration;
  const cache = await openInitialShellCache(cacheStorage, updating);
  if (!cache) {
    return;
  }
  for (const assetPath of PUBLIC_SHELL_ASSETS) {
    const assetRequest = new Request(new URL(assetPath, origin).toString(), {
      method: 'GET',
      credentials: 'omit',
      cache: 'no-store',
      redirect: 'error',
    });
    const response = await fetchImpl(assetRequest);
    if (isCacheableResponse(response, origin, assetPath)) {
      await putShellAsset(cacheStorage, cache, assetPath, response, generation);
    }
  }
}

async function handlePublicShellFetch(request, cacheStorage, fetchImpl, origin) {
  const generation = cacheGeneration;
  if (!isCacheableRequest(request, origin)) {
    return fetchImpl(request);
  }
  const parsedUrl = new URL(request.url, origin);
  const cache = await existingShellCache(cacheStorage);
  if (!cache) {
    return fetchImpl(new Request(parsedUrl.toString(), {
      method: 'GET', credentials: 'omit', cache: 'no-store', redirect: 'error',
    }));
  }
  const cached = await withShellLock(cacheStorage, () => cache.match(parsedUrl.pathname));
  if (cached) {
    if (isCacheableResponse(cached, origin, parsedUrl.pathname)) {
      return cached;
    }
    await withShellLock(cacheStorage, () => cache.delete(parsedUrl.pathname));
  }

  const networkRequest = new Request(parsedUrl.toString(), {
    method: 'GET',
    credentials: 'omit',
    cache: 'no-store',
    redirect: 'error',
  });
  const response = await fetchImpl(networkRequest);
  if (isCacheableResponse(response, origin, parsedUrl.pathname)) {
    await putShellAsset(cacheStorage, cache, parsedUrl.pathname, response, generation);
  }
  return response;
}

if (typeof self !== 'undefined' && typeof self.addEventListener === 'function') {
  self.addEventListener('install', (event) => {
    event.waitUntil(
      precachePublicShell(self.caches, self.fetch.bind(self), self.location.origin,
        Boolean(self.registration && self.registration.active))
        .then(() => self.skipWaiting()),
    );
  });

  self.addEventListener('activate', (event) => {
    event.waitUntil(
      enqueueCacheMutation(() => withShellLock(self.caches, () => purgeStaleCaches(self.caches), true))
        .then(() => self.clients.claim()),
    );
  });

  self.addEventListener('message', (event) => {
    let sourceOrigin = event.origin || '';
    if (!sourceOrigin && event.source && typeof event.source.url === 'string') {
      try {
        sourceOrigin = new URL(event.source.url).origin;
      } catch {
        return;
      }
    }
    if (sourceOrigin !== self.location.origin) {
      return;
    }
    const messageType = event.data && typeof event.data.type === 'string'
      ? event.data.type
      : '';
    if (PURGE_MESSAGE_TYPES.includes(messageType)) {
      event.waitUntil(invalidateShellCache(self.caches));
    }
  });

  self.addEventListener('fetch', (event) => {
    let parsedUrl;
    try {
      parsedUrl = new URL(event.request.url, self.location.origin);
    } catch {
      return;
    }

    if (parsedUrl.origin === self.location.origin && isSignOutPath(parsedUrl.pathname)) {
      event.waitUntil(invalidateShellCache(self.caches));
      return;
    }

    if (!isCacheableRequest(event.request, self.location.origin)) {
      // Strictly network-only: private routes, APIs, auth flows, cookies,
      // Authorization headers, navigation/document requests, and dynamic HTML
      // never enter Cache Storage.
      return;
    }

    event.respondWith(
      handlePublicShellFetch(
        event.request,
        self.caches,
        self.fetch.bind(self),
        self.location.origin,
      ),
    );
  });
}

if (typeof module !== 'undefined' && module.exports) {
  module.exports = {
    SHELL_CACHE_NAME,
    PUBLIC_SHELL_ASSETS,
    BLOCKED_PATH_PREFIXES,
    SIGN_OUT_PATHS,
    ALLOWED_SHELL_CONTENT_TYPES,
    PURGE_MESSAGE_TYPES,
    isBlockedPath,
    isSignOutPath,
    hasSensitiveRequestHeaders,
    hasForbiddenCacheDirective,
    hasSensitiveVaryHeader,
    isCacheableRequest,
    isCacheableResponse,
    shellLocks,
    purgeAllCaches,
    invalidateShellCache,
    purgeStaleCaches,
    precachePublicShell,
    handlePublicShellFetch,
    putShellAsset,
  };
}
