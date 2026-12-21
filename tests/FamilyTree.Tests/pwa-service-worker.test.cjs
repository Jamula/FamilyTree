'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');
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

function storage() {
  const buckets = new Map();
  const puts = [];
  const hook = {};
  const open = async (key) => {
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
    hook, puts, open,
    async keys() { return [...buckets.keys()]; },
    async delete(key) { return buckets.delete(key); },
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
  for (const header of ['authorization', 'proxy-authorization', 'cookie', 'x-csrf-token']) {
    assert.equal(sw.isCacheableRequest(request(manifest, { headers: { [header]: 'synthetic' } }), origin), false, header);
  }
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
  ]) {
    assert.equal(sw.isCacheableResponse(response(manifest, options), origin, manifest), false, JSON.stringify(options));
  }
  assert.equal(sw.isCacheableResponse(response(svg, { headers: { 'content-type': 'image/png' } }), origin, svg), false);
  assert.equal(sw.isCacheableResponse(response(png192, { headers: { 'content-type': 'image/svg+xml' } }), origin, png192), false);
  assert.equal(sw.isCacheableResponse(response(manifest, { headers: { vary: 'Accept-Encoding', 'cache-control': 'public, max-age=60' } }), origin, manifest), true);
  assert.equal(sw.isCacheableResponse(response(manifest), origin, '/private'), false);
  assert.equal(sw.isCacheableResponse(null, origin, manifest), false);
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
    function event(requestValue, data, eventOrigin) {
      const promises = [];
      return {
        request: requestValue, data, origin: eventOrigin, source: null,
        waitUntil(value) { promises.push(value); },
        respondWith(value) { this.response = value; },
        promises,
      };
    }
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
    const publicFetch = event(request(svg));
    handlers.get('fetch')(publicFetch);
    assert.equal((await publicFetch.response).url, `${origin}${svg}`);
    assert.deepEqual(caches.puts, [svg]);
  } finally {
    delete global.self;
    delete require.cache[workerPath];
  }
});
