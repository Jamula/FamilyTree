'use strict';

// FamilyTree v0.1.0 audited static public shell service worker (#17).
// Strict zero-private-cache invariant:
// - Caches ONLY explicit static, non-personal public shell assets.
// - NEVER caches /api/*, /auth/*, /private*, /demo/workbench, query strings,
//   non-GET requests, cookies, Authorization headers, or no-store/private responses.
// - Never uses IndexedDB, localStorage, sessionStorage, or Background Sync.
// - Purges stale caches on activate and purges all caches on sign-out/revocation.

const SHELL_CACHE_NAME = 'familytree-public-shell-v0.1.0';

const PUBLIC_SHELL_ASSETS = Object.freeze([
  '/manifest.webmanifest',
  '/icons/familytree.svg',
  '/icons/apple-touch-icon.png',
]);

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

function isBlockedPath(rawPathname) {
  const pathname = normalizePathname(rawPathname);
  if (!pathname) {
    return true;
  }
  return BLOCKED_PATH_PREFIXES.some((prefix) => {
    if (prefix === '/private') {
      return pathname === '/private' || pathname.startsWith('/private/') || pathname.startsWith('/private-');
    }
    return matchesPrefix(pathname, prefix);
  });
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

  return tokens.includes('*') || tokens.includes('cookie') || tokens.includes('authorization');
}

function isCacheableRequest(request, expectedOrigin) {
  if (!request || request.method !== 'GET') {
    return false;
  }
  if (request.credentials === 'include') {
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
  if (parsedUrl.search !== '') {
    return false;
  }
  if (isBlockedPath(parsedUrl.pathname)) {
    return false;
  }

  return PUBLIC_SHELL_ASSETS.includes(parsedUrl.pathname);
}

function isCacheableResponse(response, expectedOrigin, expectedPathname) {
  if (!response || response.status !== 200 || response.ok !== true) {
    return false;
  }
  if (response.redirected === true) {
    return false;
  }
  if (response.type !== 'basic') {
    return false;
  }
  if (response.url) {
    let responseUrl;
    try {
      responseUrl = new URL(response.url, expectedOrigin);
    } catch {
      return false;
    }
    if (
      (expectedOrigin && responseUrl.origin !== expectedOrigin) ||
      (expectedPathname && responseUrl.pathname !== expectedPathname) ||
      responseUrl.search !== ''
    ) {
      return false;
    }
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
  return ALLOWED_SHELL_CONTENT_TYPES.includes(contentType);
}

async function purgeAllCaches(cacheStorage) {
  const keys = await cacheStorage.keys();
  await Promise.all(keys.map((key) => cacheStorage.delete(key)));
}

async function purgeStaleCaches(cacheStorage) {
  const keys = await cacheStorage.keys();
  await Promise.all(
    keys
      .filter((key) => key !== SHELL_CACHE_NAME)
      .map((key) => cacheStorage.delete(key)),
  );
}

async function precachePublicShell(cacheStorage, fetchImpl, origin) {
  const cache = await cacheStorage.open(SHELL_CACHE_NAME);
  for (const assetPath of PUBLIC_SHELL_ASSETS) {
    const assetRequest = new Request(new URL(assetPath, origin).toString(), {
      method: 'GET',
      credentials: 'omit',
      cache: 'no-store',
      redirect: 'error',
    });
    const response = await fetchImpl(assetRequest);
    if (isCacheableResponse(response, origin, assetPath)) {
      await cache.put(assetPath, response.clone());
    }
  }
}

async function handlePublicShellFetch(request, cacheStorage, fetchImpl, origin) {
  const parsedUrl = new URL(request.url, origin);
  const cache = await cacheStorage.open(SHELL_CACHE_NAME);
  const cached = await cache.match(parsedUrl.pathname);
  if (cached) {
    if (isCacheableResponse(cached, origin, parsedUrl.pathname)) {
      return cached;
    }
    await cache.delete(parsedUrl.pathname);
  }

  const networkRequest = new Request(parsedUrl.toString(), {
    method: 'GET',
    credentials: 'omit',
    redirect: 'error',
  });
  const response = await fetchImpl(networkRequest);
  if (isCacheableResponse(response, origin, parsedUrl.pathname)) {
    await cache.put(parsedUrl.pathname, response.clone());
  }
  return response;
}

if (typeof self !== 'undefined' && typeof self.addEventListener === 'function') {
  self.addEventListener('install', (event) => {
    event.waitUntil(
      precachePublicShell(self.caches, self.fetch.bind(self), self.location.origin)
        .then(() => self.skipWaiting()),
    );
  });

  self.addEventListener('activate', (event) => {
    event.waitUntil(
      purgeStaleCaches(self.caches).then(() => self.clients.claim()),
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
      event.waitUntil(purgeAllCaches(self.caches));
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
      event.waitUntil(purgeAllCaches(self.caches));
      return;
    }

    if (!isCacheableRequest(event.request, self.location.origin)) {
      // Strictly network-only: private routes, APIs, auth flows, cookies,
      // Authorization headers, and dynamic HTML never enter Cache Storage.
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
    purgeAllCaches,
    purgeStaleCaches,
    precachePublicShell,
    handlePublicShellFetch,
  };
}
