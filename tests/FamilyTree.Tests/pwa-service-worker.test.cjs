'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');
const vm = require('node:vm');
const fs = require('node:fs');
const sw = require('../../src/FamilyTree.Web/wwwroot/sw.js');

const origin = 'https://familytree.example';
const manifest = '/manifest.webmanifest';
const svg = '/icons/familytree.svg';
const png192 = '/icons/familytree-192.png';
const png512 = '/icons/familytree-512.png';
const apple = '/icons/apple-touch-icon.png';

function request(path, options = {}) {
  return new Request(new URL(path, origin), options);
}

function withOverride(value, key, prop) {
  Object.defineProperty(value, key, { configurable: true, value: prop });
  return value;
}

function response(path, options = {}) {
  const headers = new Headers(options.headers || {});
  if (!headers.has('content-type')) {
    headers.set('content-type', path.endsWith('.png') ? 'image/png'
      : path.endsWith('.svg') ? 'image/svg+xml' : 'application/manifest+json');
  }
  return {
    headers,
    status: options.status ?? 200,
    ok: options.ok ?? (options.status ?? 200) === 200,
    type: options.type ?? 'basic',
    redirected: options.redirected ?? false,
    url: options.url === undefined ? new URL(path, origin).href : options.url,
    clone() { return response(path, { ...options, headers }); },
  };
}

function deferred() {
  let resolve;
  const promise = new Promise((done) => { resolve = done; });
  return { promise, resolve };
}

function locks() {
  let queue = Promise.resolve();
  return {
    request(_name, operation) {
      const result = queue.then(operation);
      queue = result.then(() => undefined, () => undefined);
      return result;
    },
  };
}

function storage(sharedLocks = locks()) {
  const buckets = new Map();
  const puts = [];
  const hook = {};
  const open = async (key) => {
    if (hook.openStarted) hook.openStarted.resolve();
    if (hook.openGate) await hook.openGate.promise;
    if (!buckets.has(key)) {
      const entries = new Map();
      buckets.set(key, {
        entries,
        async match(path) { return entries.get(path); },
        async delete(path) { return entries.delete(path); },
        async put(path, value) {
          puts.push(path);
          if (hook.putStarted) hook.putStarted.resolve();
          if (hook.putGate) await hook.putGate.promise;
          entries.set(path, value);
        },
      });
    }
    return buckets.get(key);
  };
  return {
    hook, puts, open, locks: sharedLocks,
    async keys() { return [...buckets.keys()]; },
    async delete(key) { return buckets.delete(key); },
  };
}

function worker(caches, options = {}) {
  const handlers = new Map();
  const self = {
    location: { origin }, caches,
    registration: options.registration || {},
    fetch: options.fetch || (async (req) => response(new URL(req.url).pathname)),
    skipWaiting: options.skipWaiting || (async () => {}),
    clients: { claim: options.claim || (async () => {}) },
    addEventListener(name, handler) { handlers.set(name, handler); },
  };
  const module = { exports: {} };
  const filename = require.resolve('../../src/FamilyTree.Web/wwwroot/sw.js');
  const code = fs.readFileSync(filename, 'utf8');
  vm.runInNewContext(code, { self, navigator: options.navigator === undefined ? { locks: caches.locks } : options.navigator, module, Request, URL, Headers,
    setTimeout, clearTimeout, console }, { filename });
  return { handlers, worker: module.exports };
}

function event(requestValue, data, eventOrigin, source = null) {
  const promises = [];
  return {
    request: requestValue, data, origin: eventOrigin, source,
    waitUntil(value) { promises.push(value); },
    respondWith(value) { this.response = value; },
    promises,
  };
}

test('only public shell assets with no credentials or query are cacheable', () => {
  assert.deepEqual(sw.PUBLIC_SHELL_ASSETS, [manifest, svg, png192, png512, apple]);
  for (const path of sw.PUBLIC_SHELL_ASSETS) {
    assert.equal(sw.isCacheableRequest(request(path), origin), true, path);
    assert.equal(sw.isCacheableRequest(request(path, { credentials: 'omit' }), origin), true, path);
    assert.equal(sw.isCacheableRequest(request(path, { credentials: 'include' }), origin), false, path);
    assert.equal(sw.isCacheableRequest(request(path, { method: 'POST' }), origin), false, path);
    assert.equal(sw.isCacheableRequest(request(`${path}?token=synthetic`), origin), false, path);
    assert.equal(sw.isCacheableRequest(request(`${path}?`), origin), false, path);
    assert.equal(sw.isCacheableRequest(request(`${path}#fragment`), origin), false, path);
    assert.equal(sw.isCacheableRequest(request(`${path}#`), origin), false, path);
  }
  for (const path of ['/', '/api', '/api/v1/people', '/auth/callback', '/private', '/private/tree',
    '/private-tree', '/demo/workbench', '/demo/workbench/child', '/signout', '/logout', '/icons/secret.png']) {
    assert.equal(sw.isCacheableRequest(request(path), origin), false, path);
  }
  assert.equal(sw.isCacheableRequest(request('/%70rivate%2Ftree'), origin), false);
  assert.equal(sw.isCacheableRequest(new Request(`https://other.example${manifest}`), origin), false);
  assert.equal(sw.isCacheableRequest({ method: 'GET', url: 'http://[' }, origin), false);
  assert.equal(sw.isCacheableRequest(null, origin), false);
  assert.equal(sw.isCacheableRequest({ method: 'POST' }, origin), false);
  assert.equal(sw.isBlockedPath('/%E0%A4%A'), false);
  assert.equal(sw.isCacheableRequest(request('/%E0%A4%A'), origin), false);
  assert.equal(sw.isBlockedPath(null), true);
  assert.equal(sw.hasSensitiveRequestHeaders(null), false);
  assert.equal(sw.hasSensitiveRequestHeaders({ get: () => '' }), false);
  for (const header of ['authorization', 'proxy-authorization', 'cookie', 'x-csrf-token']) {
    assert.equal(sw.isCacheableRequest(request(manifest, { headers: { [header]: 'synthetic' } }), origin), false, header);
  }
  for (const path of ['/private./tree', '/api./v1', '/api../v1', '/auth./callback', '/private./',
    '/api./', '/demo./workbench', '/demo/workbench./child', '/signout.', '/logout./',
    '/private/', '/api/', '/auth/', '/demo/workbench/', '/private./tree/', '/api./v1/',
    '/private%2e/tree', '/api%2E/v1', '/PRIVATE./tree']) {
    assert.equal(sw.isBlockedPath(path), true, path);
    assert.equal(sw.isCacheableRequest(request(path), origin), false, path);
  }
  assert.equal(sw.isBlockedPath('/icons/familytree.svg.'), false);
  assert.equal(sw.isCacheableRequest(request('/icons/familytree.svg.'), origin), false);
  const defaults = request(manifest);
  assert.equal(defaults.cache, 'default');
  assert.equal(defaults.mode, 'cors');
  assert.equal(sw.isCacheableRequest(defaults, origin), true);
  assert.equal(sw.isCacheableRequest(request(manifest, { mode: 'same-origin' }), origin), true);
  assert.equal(sw.isCacheableRequest(request(manifest, { cache: 'reload' }), origin), true);
  assert.equal(sw.isCacheableRequest(withOverride(request(svg), 'destination', 'image'), origin), true);
  assert.equal(sw.isCacheableRequest(request(manifest, { cache: 'force-cache' }), origin), false);
  assert.equal(sw.isCacheableRequest(request(manifest, { cache: 'only-if-cached', mode: 'same-origin' }), origin), false);
  assert.equal(sw.isCacheableRequest(withOverride(request(svg), 'mode', 'navigate'), origin), false);
  assert.equal(sw.isCacheableRequest(withOverride(request(svg), 'destination', 'document'), origin), false);
});

test('response guards reject redirects, mismatched origins and wrong asset MIME types', () => {
  for (const path of sw.PUBLIC_SHELL_ASSETS) {
    assert.equal(sw.isCacheableResponse(response(path), origin, path), true, path);
  }
  for (const options of [
    { status: 404 }, { status: 206 }, { ok: false }, { type: 'cors' }, { type: 'opaque' },
    { redirected: true }, { url: '' }, { url: '/relative' }, { url: 'http://[' },
    { url: `https://other.example${manifest}` }, { url: `${origin}${svg}` },
    { url: `${origin}${manifest}?token=synthetic` }, { url: `${origin}${manifest}#fragment` },
    { url: `${origin}${manifest}?` }, { url: `${origin}${manifest}#` },
    { headers: { 'content-type': 'text/html' } }, { headers: { 'content-type': 'image/png' } },
    { headers: { 'www-authenticate': 'synthetic' } }, { headers: { 'set-cookie': 'synthetic=1' } },
    { headers: { 'cache-control': 'public, no-store' } }, { headers: { 'cache-control': 'No-Cache' } },
    { headers: { 'cache-control': 'private="field"' } }, { headers: { 'cache-control': 'must-revalidate' } },
    { headers: { pragma: 'no-cache' } }, { headers: { vary: 'Accept, Cookie' } },
    { headers: { vary: 'Authorization' } }, { headers: { vary: 'Proxy-Authorization' } },
    { headers: { vary: 'X-CSRF-TOKEN' } }, { headers: { vary: '*' } },
    { headers: { vary: 'Origin' } }, { headers: { vary: 'Accept-Encoding, Origin' } },
  ]) {
    assert.equal(sw.isCacheableResponse(response(manifest, options), origin, manifest), false, JSON.stringify(options));
  }
  assert.equal(sw.isCacheableResponse(response(svg, { headers: { 'content-type': 'image/png' } }), origin, svg), false);
  assert.equal(sw.isCacheableResponse(response(png192, { headers: { 'content-type': 'image/svg+xml' } }), origin, png192), false);
  assert.equal(sw.isCacheableResponse(response(manifest, { headers: { vary: 'Accept-Encoding', 'cache-control': 'public, max-age=60' } }), origin, manifest), true);
  assert.equal(sw.isCacheableResponse(response(manifest), origin, '/private'), false);
  assert.equal(sw.isCacheableResponse(null, origin, manifest), false);
  assert.equal(sw.isCacheableResponse({ status: 200, ok: true, type: 'basic', url: `${origin}${manifest}` },
    origin, manifest), false);
});

test('precache stores only approved static assets and forces cookie-free, redirect-rejecting fetches', async () => {
  const caches = storage();
  const requests = [];
  await sw.precachePublicShell(caches, async (req) => {
    requests.push(req);
    const path = new URL(req.url).pathname;
    return response(path, path === png512 ? { headers: { 'cache-control': 'private' } } : {});
  }, origin);
  assert.deepEqual(caches.puts, [manifest, svg, png192, apple]);
  assert.deepEqual(requests.map((req) => new URL(req.url).pathname), sw.PUBLIC_SHELL_ASSETS);
  for (const req of requests) {
    assert.equal(req.credentials, 'omit');
    assert.equal(req.cache, 'no-store');
    assert.equal(req.redirect, 'error');
    assert.equal(req.method, 'GET');
  }
});

test('cache hits and network misses use the same approved cache and never expose a stale response', async () => {
  const caches = storage();
  const bucket = await caches.open(sw.SHELL_CACHE_NAME);
  await bucket.put(svg, response(svg, { headers: { 'cache-control': 'no-store' } }));
  const seen = [];
  const fetched = response(svg);
  const result = await sw.handlePublicShellFetch(request(svg), caches, async (req) => {
    seen.push(req);
    return fetched;
  }, origin);
  assert.equal(result, fetched);
  assert.equal(seen.length, 1);
  assert.equal(seen[0].credentials, 'omit');
  assert.equal(seen[0].cache, 'no-store');
  assert.equal(seen[0].redirect, 'error');
  assert.equal(await bucket.match(svg) !== undefined, true);
  const cached = await sw.handlePublicShellFetch(request(svg), caches, async () => {
    assert.fail('cache hit must not fetch');
  }, origin);
  assert.equal(cached.url, `${origin}${svg}`);
});

test('navigation and document requests for allowlisted icons are not served from Cache Storage', async () => {
  const caches = storage();
  const bucket = await caches.open(sw.SHELL_CACHE_NAME);
  await bucket.put(svg, response(svg));
  caches.puts.length = 0;
  const cases = [
    request(svg, { cache: 'force-cache' }),
    request(svg, { cache: 'only-if-cached', mode: 'same-origin' }),
    withOverride(request(svg), 'mode', 'navigate'),
    withOverride(request(png192), 'destination', 'document'),
  ];
  for (const unsafe of cases) {
    const result = await sw.handlePublicShellFetch(unsafe, caches, async (actual) => {
      assert.equal(actual, unsafe);
      return 'network-only';
    }, origin);
    assert.equal(result, 'network-only');
  }
  assert.deepEqual(caches.puts, []);
  assert.equal((await bucket.match(svg)).url, `${origin}${svg}`);
});

test('fetch events do not intercept navigation or document requests for shell assets', async () => {
  const caches = storage();
  await caches.open(sw.SHELL_CACHE_NAME);
  const active = worker(caches, {
    fetch: async () => { throw new Error('must not intercept navigation or document fetches'); },
  });
  for (const unsafe of [
    withOverride(request(svg), 'mode', 'navigate'),
    withOverride(request(png512), 'destination', 'document'),
    request(apple, { cache: 'force-cache' }),
    request(manifest, { cache: 'only-if-cached', mode: 'same-origin' }),
  ]) {
    const fetchEvent = event(unsafe);
    active.handlers.get('fetch')(fetchEvent);
    assert.equal(fetchEvent.response, undefined);
    assert.equal(fetchEvent.promises.length, 0);
  }
  assert.deepEqual(caches.puts, []);
});

test('unsafe requests are network-only even when the helper is called directly', async () => {
  const caches = storage();
  for (const unsafe of [request('/api/v1/people'), request(`${svg}?token=synthetic`),
    request(svg, { method: 'POST' }), request(svg, { credentials: 'include' }),
    request(svg, { headers: { authorization: 'synthetic' } })]) {
    const result = await sw.handlePublicShellFetch(unsafe, caches, async (actual) => {
      assert.equal(actual, unsafe);
      return 'network';
    }, origin);
    assert.equal(result, 'network');
  }
  assert.deepEqual(caches.puts, []);
  assert.deepEqual(await caches.keys(), []);
});

test('network responses rejected by the privacy policy are returned but not cached', async () => {
  const caches = storage();
  await caches.open(sw.SHELL_CACHE_NAME);
  const unsafe = response(svg, { headers: { vary: 'Cookie' } });
  const result = await sw.handlePublicShellFetch(request(svg), caches, async () => unsafe, origin);
  assert.equal(result, unsafe);
  assert.deepEqual(caches.puts, []);
});

test('revocation prevents an in-flight public fetch from repopulating a purged cache', async () => {
  const caches = storage();
  const bucket = await caches.open(sw.SHELL_CACHE_NAME);
  await bucket.put(svg, response(svg));
  const other = await caches.open('other-origin-or-old-cache');
  await other.put('/old', response('/old'));
  const started = deferred();
  const gate = deferred();
  const inFlight = sw.handlePublicShellFetch(request(manifest), caches, async () => {
    started.resolve();
    await gate.promise;
    return response(manifest);
  }, origin);
  await started.promise;
  await sw.invalidateShellCache(caches);
  assert.deepEqual(await caches.keys(), []);
  gate.resolve();
  await inFlight;
  assert.deepEqual(await caches.keys(), []);
  assert.deepEqual(caches.puts, [svg, '/old']);
});

test('revocation also invalidates an in-flight precache install', async () => {
  const caches = storage();
  const started = deferred();
  const gate = deferred();
  const inFlight = sw.precachePublicShell(caches, async (req) => {
    const path = new URL(req.url).pathname;
    if (path === manifest) {
      started.resolve();
      await gate.promise;
    }
    return response(path);
  }, origin);
  await started.promise;
  await sw.invalidateShellCache(caches);
  gate.resolve();
  await inFlight;
  assert.deepEqual(await caches.keys(), []);
  assert.deepEqual(caches.puts, []);
});

test('purge waits for an already-started cache write, then deletes every cache', async () => {
  const caches = storage();
  await caches.open(sw.SHELL_CACHE_NAME);
  caches.hook.putStarted = deferred();
  caches.hook.putGate = deferred();
  const inFlight = sw.handlePublicShellFetch(request(svg), caches, async () => response(svg), origin);
  await caches.hook.putStarted.promise;
  const purge = sw.invalidateShellCache(caches);
  await new Promise((done) => setImmediate(done));
  assert.deepEqual(await caches.keys(), [sw.SHELL_CACHE_NAME]);
  caches.hook.putGate.resolve();
  await Promise.all([inFlight, purge]);
  assert.deepEqual(await caches.keys(), []);
});

test('stale cache removal preserves only the current shell cache', async () => {
  const caches = storage();
  await caches.open(sw.SHELL_CACHE_NAME);
  await caches.open('familytree-public-shell-v0.1.0');
  await caches.open('another-cache');
  await sw.purgeStaleCaches(caches);
  assert.deepEqual(await caches.keys(), [sw.SHELL_CACHE_NAME]);
});

test('a rejected cache write reaches its caller and does not poison a later invalidation', async () => {
  const caches = storage();
  const bucket = await caches.open(sw.SHELL_CACHE_NAME);
  await caches.open('other');
  const failure = new Error('synthetic cache rejection');
  bucket.put = async () => { throw failure; };
  await assert.rejects(sw.handlePublicShellFetch(request(svg), caches, async () => response(svg), origin),
    (error) => error === failure);
  await sw.invalidateShellCache(caches);
  assert.deepEqual(await caches.keys(), []);
});

test('a stalled cache body times out, releases the mutation lock, and cleans a late write', async () => {
  const caches = storage();
  const bucket = await caches.open(sw.SHELL_CACHE_NAME);
  let cancelled = false;
  const fakeResponse = response(svg);
  fakeResponse.clone = () => ({ body: { locked: false, cancel: async () => { cancelled = true; } } });
  const late = deferred();
  bucket.put = async (path) => {
    await late.promise;
    bucket.entries.set(path, fakeResponse);
  };
  const isolated = worker(caches);
  const failed = isolated.worker.putShellAsset(caches, bucket, svg, fakeResponse, 0, 10);
  await assert.rejects(failed, /timed out/);
  assert.equal(cancelled, true);
  await isolated.worker.invalidateShellCache(caches);
  assert.deepEqual(await caches.keys(), []);
  late.resolve();
  await new Promise((done) => setImmediate(done));
  assert.equal(await bucket.match(svg), undefined);
});

test('installation and sign-out share a cross-worker lock, including a pending cache open', async () => {
  const shared = locks();
  const caches = storage(shared);
  const active = worker(caches);
  const installer = worker(caches, { registration: { active: {} } });
  await caches.open('familytree-public-shell-older');
  caches.hook.openStarted = deferred();
  caches.hook.openGate = deferred();
  const install = event();
  installer.handlers.get('install')(install);
  await caches.hook.openStarted.promise;
  const signout = event(null, { type: 'FAMILYTREE_SIGN_OUT' }, origin);
  active.handlers.get('message')(signout);
  await new Promise((done) => setImmediate(done));
  assert.deepEqual(await caches.keys(), ['familytree-public-shell-older']);
  caches.hook.openGate.resolve();
  await Promise.all([...install.promises, ...signout.promises]);
  assert.deepEqual(await caches.keys(), []);
});

test('an updating worker never recreates a purged cache or lets a late asset repopulate it', async () => {
  const shared = locks();
  const caches = storage(shared);
  const active = worker(caches);
  const installer = worker(caches, { registration: { active: {} } });
  await installer.worker.precachePublicShell(caches, async () => { assert.fail('must not fetch'); }, origin, true);
  assert.deepEqual(await caches.keys(), []);
  await caches.open(sw.SHELL_CACHE_NAME);
  const started = deferred();
  const gate = deferred();
  const fetch = async (req) => {
    const path = new URL(req.url).pathname;
    if (path === manifest) {
      started.resolve();
      await gate.promise;
    }
    return response(path);
  };
  const install = installer.worker.precachePublicShell(caches, fetch, origin, true);
  await started.promise;
  const signout = event(null, { type: 'FAMILYTREE_SIGN_OUT' }, origin);
  active.handlers.get('message')(signout);
  await Promise.all(signout.promises);
  gate.resolve();
  await install;
  assert.deepEqual(await caches.keys(), []);
  assert.deepEqual(caches.puts, []);
});

test('install waits for precaching and activation waits for pending writes before claiming clients', async () => {
  const caches = storage();
  await caches.open('familytree-public-shell-older');
  const calls = [];
  const started = deferred();
  const gate = deferred();
  const installing = worker(caches, {
    fetch: async (req) => {
      const path = new URL(req.url).pathname;
      if (path === apple) { started.resolve(); await gate.promise; }
      return response(path);
    },
    skipWaiting: async () => { calls.push('skip'); },
    claim: async () => { calls.push('claim'); },
  });
  const install = event();
  installing.handlers.get('install')(install);
  await started.promise;
  assert.deepEqual(calls, []);
  gate.resolve();
  await Promise.all(install.promises);
  assert.deepEqual(calls, ['skip']);
  assert.deepEqual(caches.puts, sw.PUBLIC_SHELL_ASSETS);

  const writeStarted = deferred();
  const writeGate = deferred();
  caches.hook.putStarted = writeStarted;
  caches.hook.putGate = writeGate;
  const inFlight = installing.worker.putShellAsset(caches, await caches.open(sw.SHELL_CACHE_NAME), svg, response(svg), 0);
  await writeStarted.promise;
  const activation = event();
  installing.handlers.get('activate')(activation);
  await new Promise((done) => setImmediate(done));
  assert.deepEqual(calls, ['skip']);
  assert.deepEqual(await caches.keys(), ['familytree-public-shell-older', sw.SHELL_CACHE_NAME]);
  writeGate.resolve();
  await Promise.all([inFlight, ...activation.promises]);
  assert.deepEqual(calls, ['skip', 'claim']);
  assert.deepEqual(await caches.keys(), [sw.SHELL_CACHE_NAME]);
});

test('without Web Locks, cache writes fail closed while sign-out still purges', async () => {
  const caches = storage();
  caches.locks = null;
  const active = worker(caches);
  await active.worker.precachePublicShell(caches, async () => { assert.fail('no uncoordinated writes'); }, origin);
  await caches.open('old');
  const signout = event(null, { type: 'FAMILYTREE_SIGN_OUT' }, origin);
  active.handlers.get('message')(signout);
  await Promise.all(signout.promises);
  assert.deepEqual(await caches.keys(), []);
});

test('cross-worker lock discovery and absent cache fall back safely', async () => {
  const caches = storage();
  const native = locks();
  const noNavigator = worker(caches, { navigator: null });
  assert.equal(noNavigator.worker.shellLocks({}), undefined);
  const withNavigator = worker(caches, { navigator: { locks: native } });
  assert.equal(withNavigator.worker.shellLocks({}), native);
  assert.equal(withNavigator.worker.shellLocks({ locks: {} }), undefined);
  assert.equal(withNavigator.worker.shellLocks({ locks: null }), undefined);
  assert.equal(withNavigator.worker.shellLocks({}), native);
  const noLockManager = worker(caches, { navigator: {} });
  assert.equal(noLockManager.worker.shellLocks({}), undefined);
  const requested = [];
  const result = await sw.handlePublicShellFetch(request(svg), caches, async (req) => {
    requested.push(req);
    return response(svg);
  }, origin);
  assert.equal(result.url, `${origin}${svg}`);
  assert.equal(requested[0].credentials, 'omit');
  assert.deepEqual(caches.puts, []);
});

test('timed out locked bodies are not cancelled and cache failures are not mistaken for timeouts', async () => {
  const caches = storage();
  const bucket = await caches.open(sw.SHELL_CACHE_NAME);
  const isolated = worker(caches);
  const fake = response(svg);
  fake.clone = () => ({ body: { locked: true, cancel: async () => { assert.fail('locked body'); } } });
  const late = deferred();
  bucket.put = async () => { await late.promise; };
  await assert.rejects(isolated.worker.putShellAsset(caches, bucket, svg, fake, 0, 10), /timed out/);
  late.resolve();
  await new Promise((done) => setImmediate(done));
  const failure = new Error('synthetic immediate rejection');
  bucket.put = () => { throw failure; };
  await assert.rejects(isolated.worker.putShellAsset(caches, bucket, svg, fake, 0), (error) => error === failure);
});

test('browser message origin fallbacks and malformed input are handled without cache mutations', async () => {
  const caches = storage();
  const active = worker(caches);
  const valid = event(null, { type: 'FAMILYTREE_PURGE_CACHES' }, '', { url: `${origin}/page` });
  active.handlers.get('message')(valid);
  await Promise.all(valid.promises);
  const bad = event(null, { type: 'FAMILYTREE_SIGN_OUT' }, '', { url: 'http://[' });
  active.handlers.get('message')(bad);
  assert.deepEqual(bad.promises, []);
  const missing = event(null, {}, '', {});
  active.handlers.get('message')(missing);
  assert.deepEqual(missing.promises, []);
  const other = event(null, null, origin);
  active.handlers.get('message')(other);
  assert.deepEqual(other.promises, []);
  const malformed = event({ url: 'http://[' });
  active.handlers.get('fetch')(malformed);
  assert.deepEqual(malformed.promises, []);
});

test('browser events purge sign-out paths and same-origin transitions but leave private fetches network-only', async () => {
  const handlers = new Map();
  const caches = storage();
  await caches.open('before-event');
  global.self = {
    location: { origin },
    caches,
    fetch: async (req) => response(new URL(req.url).pathname),
    skipWaiting: async () => {},
    clients: { claim: async () => {} },
    addEventListener(name, handler) { handlers.set(name, handler); },
  };
  const workerPath = require.resolve('../../src/FamilyTree.Web/wwwroot/sw.js');
  delete require.cache[workerPath];
  try {
    require(workerPath);
    const foreign = event(null, { type: 'FAMILYTREE_SIGN_OUT' }, 'https://foreign.example');
    handlers.get('message')(foreign);
    assert.equal(foreign.promises.length, 0);
    assert.deepEqual(await caches.keys(), ['before-event']);
    for (const type of sw.PURGE_MESSAGE_TYPES) {
      await caches.open('before-event');
      const transition = event(null, { type }, origin);
      handlers.get('message')(transition);
      await Promise.all(transition.promises);
      assert.deepEqual(await caches.keys(), [], type);
    }
    for (const path of sw.SIGN_OUT_PATHS) {
      await caches.open('before-event');
      const signout = event(request(`${path}?synthetic=1`));
      handlers.get('fetch')(signout);
      await Promise.all(signout.promises);
      assert.deepEqual(await caches.keys(), [], path);
      assert.equal(signout.response, undefined);
    }
    for (const path of ['/private/tree', '/api/v1/people', '/auth/callback', '/demo/workbench', '/']) {
      const privateFetch = event(request(path));
      handlers.get('fetch')(privateFetch);
      assert.equal(privateFetch.response, undefined, path);
      assert.equal(privateFetch.promises.length, 0, path);
    }
    await caches.open(sw.SHELL_CACHE_NAME);
    const publicFetch = event(request(svg));
    handlers.get('fetch')(publicFetch);
    assert.equal((await publicFetch.response).url, `${origin}${svg}`);
    assert.deepEqual(caches.puts, [svg]);
  } finally {
    delete global.self;
    delete require.cache[workerPath];
  }
});
