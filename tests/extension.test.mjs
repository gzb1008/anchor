// Behavioural tests for extension/background.js using a fake chrome API surface,
// a fake clock and a tiny local HTTP stand-in for the Anchor desktop app.
// Run: node tests/extension.test.mjs  (from the repository root)
import assert from 'node:assert/strict';
import http from 'node:http';
import { createHash, createHmac } from 'node:crypto';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../extension/background.js', import.meta.url), 'utf8');
const authSource = readFileSync(new URL('../extension/auth.js', import.meta.url), 'utf8');
const popupSource = readFileSync(new URL('../extension/popup.js', import.meta.url), 'utf8');
const offlineSource = readFileSync(new URL('../extension/offline.js', import.meta.url), 'utf8');
const API_PREFIX = 'http://127.0.0.1:18731';
const TEST_CLIENT_ID = 'test-client-0001';
const TEST_SECRET = 'A'.repeat(43);
const tests = [];
const test = (name, fn) => tests.push({ name, fn });

async function waitFor(predicate, timeoutMs = 1500) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (predicate()) return true;
    await new Promise((resolve) => setTimeout(resolve, 10));
  }
  return Boolean(predicate());
}

function sha256Base64Url(text) {
  return createHash('sha256').update(text || '').digest('base64url');
}

function hmacBase64Url(secret, canonical) {
  return createHmac('sha256', secret).update(canonical).digest('base64url');
}

async function startServer() {
  const state = {
    mode: 'healthy',
    blocked: false,
    requests: [],
    heartbeats: [],
    idleThresholdSeconds: 60,
    rules: [{ domain: 'youtube.com', displayName: 'YouTube', enabled: true, dailyLimitMinutes: 1 }],
    categorySites: [],
    secrets: new Map([[TEST_CLIENT_ID, TEST_SECRET]]),
    pairingCode: '123456',
    authFailures: 0,
    badResponseSignature: false,
    forceUnauthorized: false,
    bodyHangRules: false,
  };
  const server = http.createServer((req, res) => {
    const chunks = [];
    req.on('data', (chunk) => { chunks.push(chunk); });
    req.on('end', () => {
      const raw = Buffer.concat(chunks).toString('utf8');
      state.requests.push({ method: req.method, url: req.url });
      if (state.mode === 'offline') {
        req.socket.destroy();
        return;
      }
      if (state.bodyHangRules && req.url === '/api/rules') {
        // Headers arrive, body never finishes. The extension must abort the whole operation and
        // release its in-flight guard instead of hanging forever on response.text().
        res.writeHead(200, { 'Content-Type': 'application/json', 'X-Anchor-Response-Signature': 'AAAA' });
        res.flushHeaders();
        return;
      }
      const sendJson = (status, payload, auth = null, pairing = false) => {
        const body = JSON.stringify(payload);
        const headers = { 'Content-Type': 'application/json' };
        if (auth) {
          const canonical = pairing
            ? ['pair', String(status), sha256Base64Url(body)].join('\n')
            : ['response', String(req.headers['x-anchor-nonce'] || ''), String(status), sha256Base64Url(body)].join('\n');
          headers['X-Anchor-Response-Signature'] = state.badResponseSignature ? 'AAAA' : hmacBase64Url(auth, canonical);
        }
        res.writeHead(status, headers);
        res.end(body);
      };
      const verifySignedRequest = () => {
        const clientId = String(req.headers['x-anchor-client-id'] || '');
        const timestamp = String(req.headers['x-anchor-timestamp'] || '');
        const nonce = String(req.headers['x-anchor-nonce'] || '');
        const signature = String(req.headers['x-anchor-signature'] || '');
        const secret = state.secrets.get(clientId);
        if (!secret || !timestamp || !nonce || !signature) return null;
        const canonical = [req.method, req.url, timestamp, nonce, sha256Base64Url(raw)].join('\n');
        return hmacBase64Url(secret, canonical) === signature ? secret : null;
      };
      if (req.method === 'POST' && req.url === '/api/pair') {
        let data = {};
        try { data = JSON.parse(raw); } catch (_) {}
        if (data.code !== state.pairingCode || !data.clientId || !data.secret) {
          state.authFailures++;
          sendJson(400, { success: false, error: '配对码不正确或已失效，请在锚点设置页确认后重试。' });
          return;
        }
        state.secrets.set(data.clientId, data.secret);
        state.pairingCode = null;
        sendJson(200, { success: true, clientId: data.clientId, name: data.name || '浏览器扩展' }, data.secret, true);
        return;
      }
      if (req.method === 'GET' && req.url === '/api/health') {
        sendJson(200, { ok: true, version: '0.14.1', ticketsRemaining: 2 });
        return;
      }
      const protectedPath = req.url === '/api/rules' || req.url === '/api/site/heartbeat' || req.url === '/api/unlock/page';
      if (!protectedPath) {
        sendJson(404, { error: 'not found' });
        return;
      }
      if (state.forceUnauthorized) {
        state.authFailures++;
        sendJson(401, { error: 'pairing required', code: 'pairing_required' });
        return;
      }
      const secret = verifySignedRequest();
      if (!secret) {
        state.authFailures++;
        sendJson(401, { error: 'pairing required', code: 'pairing_required' });
        return;
      }
      if (req.url === '/api/rules') {
        sendJson(200, {
          siteRules: state.rules, categorySites: state.categorySites, ticketsRemaining: 2,
          idleThresholdSeconds: state.idleThresholdSeconds,
        }, secret);
        return;
      }
      if (req.url === '/api/unlock/page') {
        sendJson(200, { success: true, token: 'page-token-123' }, secret);
        return;
      }
      if (req.url === '/api/site/heartbeat') {
        let data = {};
        try { data = JSON.parse(raw); } catch (_) {}
        state.heartbeats.push(data);
        if (state.mode === 'hang') return; // deliberately never answer; the client timeout must recover
        if (state.blocked) {
          sendJson(200, {
            allowed: false, code: 'limit', target: 'site:youtube.com', ruleName: 'YouTube',
            message: '今天的额度已经用完', usedSeconds: 60, limitSeconds: 60, ticketsRemaining: 2,
          }, secret);
        } else {
          sendJson(200, {
            allowed: true, code: 'allowed', target: 'site:youtube.com', ruleName: 'YouTube', ticketsRemaining: 2,
          }, secret);
        }
        return;
      }
    });
  });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const port = server.address().port;
  return {
    state,
    base: `http://127.0.0.1:${port}`,
    async close() {
      server.closeAllConnections?.();
      await new Promise((resolve) => server.close(resolve));
    },
  };
}

function loadBackground(server, options = {}) {
  const state = {
    now: 10_000_000,
    tab: options.tab ?? { id: 7, url: 'https://www.youtube.com/watch?v=abc' },
    win: options.win ?? { id: 1, type: 'normal', focused: true },
    idle: options.idle ?? 'active',
    extraWindows: options.extraWindows ?? [],
    idleThresholdQuery: null,
  };
  const updates = [];
  const warnings = [];
  const alarms = [];
  const storage = {
    anchorClientId: TEST_CLIENT_ID,
    anchorClientSecret: TEST_SECRET,
    ...(options.storage ?? {}),
  };
  const listeners = {
    installed: [], startup: [], alarm: [], activated: [], updated: [], removed: [], focus: [], idle: [], message: [],
  };
  let intervalCallback = null;

  const chrome = {
    runtime: {
      onInstalled: { addListener: (fn) => listeners.installed.push(fn) },
      onStartup: { addListener: (fn) => listeners.startup.push(fn) },
      onMessage: { addListener: (fn) => listeners.message.push(fn) },
      getURL: (path) => 'chrome-extension://testid/' + path,
    },
    alarms: {
      create: (name, info) => alarms.push({ name, ...info }),
      onAlarm: { addListener: (fn) => listeners.alarm.push(fn) },
    },
    tabs: {
      get: async (id) => {
        if (id === state.tab.id) return { ...state.tab };
        const extra = state.extraWindows.find((entry) => entry.tab.id === id);
        if (extra) return { ...extra.tab };
        throw new Error('tab not found');
      },
      query: async (query = {}) => {
        if (query.windowId === undefined || query.windowId === state.win.id) return [{ ...state.tab }];
        const extra = state.extraWindows.find((entry) => entry.win.id === query.windowId);
        return extra ? [{ ...extra.tab }] : [];
      },
      update: async (id, props) => {
        updates.push({ id, ...props });
        if (id === state.tab.id) state.tab = { ...state.tab, url: props.url };
        const extra = state.extraWindows.find((entry) => entry.tab.id === id);
        if (extra) extra.tab = { ...extra.tab, url: props.url };
        return {};
      },
      onActivated: { addListener: (fn) => listeners.activated.push(fn) },
      onUpdated: { addListener: (fn) => listeners.updated.push(fn) },
      onRemoved: { addListener: (fn) => listeners.removed.push(fn) },
    },
    windows: {
      WINDOW_ID_NONE: -1,
      getLastFocused: async () => state.win,
      getAll: async () => [state.win, ...state.extraWindows.map((entry) => entry.win)],
      onFocusChanged: { addListener: (fn) => listeners.focus.push(fn) },
    },
    idle: {
      queryState: async (threshold) => { state.idleThresholdQuery = threshold; return state.idle; },
      onStateChanged: { addListener: (fn) => listeners.idle.push(fn) },
    },
    storage: {
      local: {
        get: async (keys) => {
          const out = {};
          for (const key of keys) if (key in storage) out[key] = storage[key];
          return out;
        },
        set: async (obj) => { Object.assign(storage, obj); },
      },
    },
  };

  class FakeDate extends Date {
    static now() { return state.now; }
  }

  const sandbox = {
    chrome,
    URL,
    Date: FakeDate,
    AbortController,
    crypto: globalThis.crypto,
    btoa,
    TextEncoder,
    console: { warn: (...args) => warnings.push(args.join(' ')) },
    fetch: (input, init) => fetch(String(input).replace(API_PREFIX, server.base), init),
    setInterval: (callback) => { intervalCallback = callback; return 1; },
    clearInterval: () => {},
    setTimeout,
    clearTimeout,
  };
  const backgroundSource = source.replace("importScripts('auth.js');", '');
  vm.runInNewContext(authSource + '\n' + backgroundSource, sandbox, { filename: 'background.js' });
  assert.equal(typeof intervalCallback, 'function', 'background script must install its tick interval');
  return {
    state, updates, warnings, alarms, storage, listeners, server: server.state,
    tick: () => intervalCallback(),
  };
}

function loadPopup(options = {}) {
  const storage = { ...(options.storage ?? {}) };
  const elements = {};
  for (const id of [
    'status', 'statusText', 'hint', 'tickets', 'rules', 'night', 'refreshBtn', 'trackUntracked', 'trackHint',
    'pairTitle', 'pairBadge', 'pairHint', 'pairForm', 'pairInvite', 'pairBtn', 'repairBtn', 'pairError',
  ]) {
    elements[id] = {
      id, checked: false, textContent: '', innerHTML: '', value: '', disabled: false,
      hidden: id === 'repairBtn',
      focus() {},
      classList: { add() {}, remove() {} },
      append() {},
      listeners: {},
      addEventListener(type, fn) { this.listeners[type] = fn; },
      async fire(type) { if (this.listeners[type]) await this.listeners[type](); },
    };
  }
  const document = {
    getElementById: (id) => elements[id],
    createElement: () => ({ textContent: '' }),
  };
  const chrome = {
    storage: {
      local: {
        get: async (keys) => {
          const out = {};
          for (const key of keys) if (key in storage) out[key] = storage[key];
          return out;
        },
        set: async (obj) => {
          if (options.failSet) throw new Error('storage unavailable');
          Object.assign(storage, obj);
        },
      },
    },
  };
  const fakeFetch = async (input) => ({
    status: 200,
    headers: { get() { return null; } },
    text: async () => JSON.stringify(String(input).includes('/api/health')
      ? { version: '0.7.0', ticketsRemaining: 2 }
      : { siteRules: [{ enabled: true }], nightLock: { enabled: true, start: '00:00', end: '07:00' } }),
    ok: true,
    json: async () => (String(input).includes('/api/health')
      ? { version: '0.7.0', ticketsRemaining: 2 }
      : { siteRules: [{ enabled: true }], nightLock: { enabled: true, start: '00:00', end: '07:00' } }),
  });
  const fetchImpl = options.useServer
    ? (input, init) => globalThis.fetch(String(input).replace(API_PREFIX, options.useServer.base), init)
    : fakeFetch;
  vm.runInNewContext(authSource + '\n' + popupSource, {
    chrome, document, fetch: fetchImpl, console, AbortController, crypto: globalThis.crypto,
    btoa, TextEncoder, setTimeout, clearTimeout, navigator: { userAgent: 'Mozilla/5.0 Edg/130.0' },
  });
  return { storage, elements };
}

function loadOfflinePage(server, options = {}) {
  const storage = { anchorClientId: TEST_CLIENT_ID, anchorClientSecret: TEST_SECRET, ...(options.storage ?? {}) };
  const elements = {
    hostName: { textContent: '' },
    retryLink: { href: '', hidden: false, listeners: {}, addEventListener(type, fn) { this.listeners[type] = fn; } },
    checkBtn: { listeners: {}, addEventListener(type, fn) { this.listeners[type] = fn; } },
  };
  let replaced = null;
  const intervals = [];
  const location = {
    search: '?return=' + encodeURIComponent('https://www.youtube.com/watch?v=abc')
      + '&host=www.youtube.com&name=YouTube',
    replace(url) { replaced = url; },
  };
  const sandbox = {
    chrome: {
      storage: {
        local: {
          get: async (keys) => {
            const out = {};
            for (const key of keys) if (key in storage) out[key] = storage[key];
            return out;
          },
        },
      },
    },
    document: { getElementById: (id) => elements[id] },
    location,
    URLSearchParams,
    AbortController,
    crypto: globalThis.crypto,
    btoa,
    TextEncoder,
    fetch: (input, init) => globalThis.fetch(String(input).replace(API_PREFIX, server.base), init),
    setTimeout,
    clearTimeout,
    setInterval: (fn) => { intervals.push(fn); return intervals.length; },
    console,
  };
  vm.runInNewContext(authSource + '\n' + offlineSource, sandbox, { filename: 'offline.js' });
  return {
    elements,
    get replaced() { return replaced; },
    interval: () => intervals[0](),
  };
}

test('active tab heartbeats, blocks, redirects, then skips the local unlock page', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server);
    await bg.tick();
    assert.deepEqual(server.state.heartbeats, [{ domain: 'www.youtube.com', seconds: 0 }]);
    assert.equal(bg.updates.length, 0);
    assert.equal(bg.storage.anchorRules.length, 1);
    assert.equal(bg.storage.anchorRules[0].domain, 'youtube.com');
    assert.equal(server.state.requests[0].url, '/api/rules');

    bg.state.now += 5000;
    server.state.blocked = true;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 2);
    assert.equal(bg.updates.length, 1);
    const dest = new URL(bg.updates[0].url);
    assert.equal(dest.origin, API_PREFIX);
    assert.equal(dest.pathname, '/unlock');
    assert.equal(dest.searchParams.get('target'), 'site:youtube.com');
    assert.equal(dest.searchParams.get('name'), 'YouTube');
    assert.equal(dest.searchParams.get('return'), 'https://www.youtube.com/watch?v=abc');
    assert.equal(dest.searchParams.get('pt'), 'page-token-123');
    assert.equal(bg.updates[0].id, 7);

    // Once the tab is the local unlock page, the extension must neither count it nor redirect it again.
    bg.state.now += 5000;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 2);
    assert.equal(bg.updates.length, 1);
    assert.equal(bg.warnings.length, 0);
    assert.equal(server.state.authFailures, 0);
  } finally {
    await server.close();
  }
});

test('idle and unfocused windows still check for blocks but never accrue time; local/non-web tabs are skipped', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server);
    bg.state.idle = 'idle';
    await bg.tick();
    assert.deepEqual(server.state.heartbeats, [{ domain: 'www.youtube.com', seconds: 0 }]);
    bg.state.idle = 'locked';
    bg.state.now += 5000;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 2);
    assert.equal(server.state.heartbeats[1].seconds, 0);
    bg.state.idle = 'active';
    bg.state.win = { id: 1, type: 'normal', focused: false };
    bg.state.now += 5000;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 3);
    assert.equal(server.state.heartbeats[2].seconds, 0);
    bg.state.win = { id: 1, type: 'normal', focused: true };
    bg.state.tab = { id: 7, url: 'edge://extensions/' };
    bg.state.now += 5000;
    await bg.tick();
    bg.state.tab = { id: 7, url: 'http://127.0.0.1:18731/unlock?target=site:youtube.com' };
    bg.state.now += 5000;
    await bg.tick();
    bg.state.tab = { id: 7, url: 'https://www.youtube.com/' };
    bg.state.win = { id: 1, type: 'devtools', focused: true };
    bg.state.now += 5000;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 3);
    assert.equal(bg.updates.length, 0);

    bg.state.win = { id: 1, type: 'normal', focused: true };
    bg.state.tab = { id: 7, url: 'https://www.youtube.com/' };
    bg.state.now += 5000;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 4);
    assert.equal(server.state.heartbeats[3].domain, 'www.youtube.com');
    assert.equal(server.state.heartbeats[3].seconds, 0, 'focus returning starts a fresh accrual');
    bg.state.now += 5000;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 5);
    assert.equal(server.state.heartbeats[4].seconds, 5);
  } finally {
    await server.close();
  }
});

test('a focused tab playing audio (long video) keeps counting while the system is idle', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server, {
      tab: { id: 7, url: 'https://www.youtube.com/watch?v=long', audible: true },
    });
    bg.state.idle = 'idle';
    await bg.tick();
    assert.deepEqual(server.state.heartbeats, [{ domain: 'www.youtube.com', seconds: 0, audible: true }]);
    bg.state.now += 5000;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 2);
    assert.equal(server.state.heartbeats[1].seconds, 5);
    assert.equal(server.state.heartbeats[1].audible, true);
  } finally {
    await server.close();
  }
});

test('ticks are throttled and rules are refreshed after a minute', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server);
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 1);
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 1, 'same-millisecond tick must be throttled');
    bg.state.now += 3999;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 1, 'still inside the 4s gap');
    bg.state.now += 2;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 2);
    assert.equal(server.state.heartbeats[1].seconds, 4, 'real elapsed time is reported, not a fixed 5s');
    assert.equal(server.state.requests.filter((r) => r.url === '/api/rules').length, 1);

    server.state.rules = [
      { domain: 'youtube.com', displayName: 'YouTube', enabled: true },
      { domain: 'bilibili.com', displayName: '哔哩哔哩', enabled: true },
    ];
    bg.state.now += 61_000;
    await bg.tick();
    assert.equal(server.state.requests.filter((r) => r.url === '/api/rules').length, 2);
    assert.equal(bg.storage.anchorRules.length, 2);
    assert.equal(server.state.heartbeats.length, 3);
    assert.equal(server.state.heartbeats[2].seconds, 61, 'a delayed alarm beyond 30s still reports real elapsed time (capped at 120s)');
  } finally {
    await server.close();
  }
});

test('fractional seconds are carried between heartbeats instead of being dropped', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server);
    await bg.tick();                       // establishes the account at t0
    bg.state.now += 4600;
    await bg.tick();
    bg.state.now += 4400;
    await bg.tick();
    assert.deepEqual(server.state.heartbeats.map((h) => h.seconds), [0, 4, 5]);
  } finally {
    await server.close();
  }
});

test('offline fails closed only for remembered enabled rules', async () => {
  const server = await startServer();
  try {
    const remembered = {
      anchorRules: [{ domain: 'youtube.com', displayName: 'YouTube', enabled: true, dailyLimitMinutes: 1 }],
    };
    server.state.mode = 'offline';
    const bg = loadBackground(server, { storage: remembered });
    await bg.tick();
    assert.equal(bg.updates.length, 1);
    const offline = new URL(bg.updates[0].url);
    assert.equal(offline.protocol, 'chrome-extension:');
    assert.equal(offline.pathname, '/offline.html');
    assert.equal(offline.searchParams.get('host'), 'www.youtube.com');
    assert.equal(offline.searchParams.get('name'), 'YouTube');
    assert.equal(offline.searchParams.get('return'), 'https://www.youtube.com/watch?v=abc');

    const unrelated = loadBackground(server, { storage: remembered, tab: { id: 8, url: 'https://example.org/article' } });
    await unrelated.tick();
    assert.equal(unrelated.updates.length, 0, 'a site without a remembered rule must keep working');

    const disabled = loadBackground(server, {
      storage: { anchorRules: [{ domain: 'youtube.com', displayName: 'YouTube', enabled: false }] },
    });
    await disabled.tick();
    assert.equal(disabled.updates.length, 0, 'disabled rules are ignored offline');

    const neverCached = loadBackground(server, { storage: {} });
    await neverCached.tick();
    assert.equal(neverCached.updates.length, 0, 'without any cached rule there is nothing to enforce');
    assert.equal(neverCached.updates.length + unrelated.updates.length, 0);
  } finally {
    await server.close();
  }
});

test('install/startup register the 30s alarm and all listeners are wired', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server);
    assert.equal(bg.alarms.length, 0, 'alarms are created from lifecycle events, not at module load');
    for (const key of Object.keys(bg.listeners)) {
      assert.ok(bg.listeners[key].length >= 1, `listener for ${key} should be registered`);
    }
    bg.listeners.installed[0]();
    bg.listeners.startup[0]();
    assert.deepEqual(bg.alarms[0], { name: 'anchor-tick', periodInMinutes: 0.5 });
    assert.deepEqual(bg.alarms[1], { name: 'anchor-tick', periodInMinutes: 0.5 });
    await new Promise((resolve) => setTimeout(resolve, 30));
    assert.equal(bg.storage.anchorRules.length, 1);
    assert.equal(server.state.requests.some((r) => r.url === '/api/rules'), true);
  } finally {
    await server.close();
  }
});

test('unmanaged sites are skipped by default and reported only after opting in', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server, { tab: { id: 9, url: 'https://example.org/article' } });
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 0, 'no heartbeat for an unmanaged site by default');
    assert.equal(bg.updates.length, 0);
    assert.equal(server.state.requests.some((r) => r.url === '/api/rules'), true, 'rules are still refreshed');

    // The popup writes this key; the next tick must pick it up without reloading the extension.
    bg.storage.anchorTrackUntracked = true;
    bg.state.now += 5000;
    await bg.tick();
    assert.deepEqual(server.state.heartbeats, [{ domain: 'example.org', seconds: 0 }]);
    assert.equal(bg.updates.length, 0, 'an allowed untracked site is never redirected');

    // A site matched by an enabled rule is still reported with the opt-in off, and blocking still works.
    const managed = loadBackground(server, { storage: { anchorTrackUntracked: false } });
    await managed.tick();
    assert.equal(server.state.heartbeats.length, 2);
    server.state.blocked = true;
    managed.state.now += 5000;
    await managed.tick();
    assert.equal(managed.updates.length, 1);
    assert.equal(new URL(managed.updates[0].url).searchParams.get('target'), 'site:youtube.com');
  } finally {
    await server.close();
  }
});

test('disabled rules count as unmanaged for the opt-in and tracking alone never redirects', async () => {
  const server = await startServer();
  try {
    server.state.rules = [{ domain: 'youtube.com', displayName: 'YouTube', enabled: false, dailyLimitMinutes: 1 }];
    const bg = loadBackground(server); // default tab: https://www.youtube.com/watch?v=abc
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 0, 'a disabled rule does not trigger heartbeats by default');

    bg.storage.anchorTrackUntracked = true;
    bg.state.now += 5000;
    await bg.tick();
    assert.deepEqual(server.state.heartbeats, [{ domain: 'www.youtube.com', seconds: 0 }]);
    assert.equal(bg.updates.length, 0, 'tracking an unmanaged site must not redirect it');
  } finally {
    await server.close();
  }
});

test('sites in a category with a shared limit report even without an enabled rule', async () => {
  const server = await startServer();
  try {
    server.state.rules = [];
    server.state.categorySites = [{ domain: 'example.org', categoryName: '娱乐' }];
    const bg = loadBackground(server, {
      tab: { id: 12, url: 'https://live.example.org/watch' },
      storage: { anchorTrackUntracked: false },
    });
    await bg.tick();
    assert.deepEqual(server.state.heartbeats, [{ domain: 'live.example.org', seconds: 0 }]);
    assert.equal(bg.storage.anchorCategorySites.length, 1);
  } finally {
    await server.close();
  }
});

test('idle still enforces a block, and the server-provided idle threshold is used', async () => {
  const server = await startServer();
  try {
    server.state.idleThresholdSeconds = 90;
    const bg = loadBackground(server);
    await bg.tick();
    assert.equal(bg.state.idleThresholdQuery, 90);
    assert.deepEqual(server.state.heartbeats, [{ domain: 'www.youtube.com', seconds: 0 }]);

    bg.state.idle = 'idle';
    server.state.blocked = true;
    bg.state.now += 5000;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 2);
    assert.equal(server.state.heartbeats[1].seconds, 0, 'idle time must not accrue');
    assert.equal(bg.updates.length, 1, 'an already exhausted limit is still enforced while idle');
    assert.equal(bg.updates[0].id, 7);
  } finally {
    await server.close();
  }
});

test('unfocused browser windows are still checked and blocked', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server, {
      tab: { id: 9, url: 'https://example.org/article' },
      win: { id: 1, type: 'normal', focused: true },
      extraWindows: [{
        win: { id: 2, type: 'normal', focused: false },
        tab: { id: 8, url: 'https://www.youtube.com/live/abc' },
      }],
    });
    server.state.blocked = true;
    await bg.tick();
    assert.deepEqual(server.state.heartbeats, [{ domain: 'www.youtube.com', seconds: 0 }]);
    assert.equal(bg.updates.length, 1);
    assert.equal(bg.updates[0].id, 8, 'the blocked unfocused tab is redirected');
    const dest = new URL(bg.updates[0].url);
    assert.equal(dest.pathname, '/unlock');
    assert.equal(dest.searchParams.get('return'), 'https://www.youtube.com/live/abc');
  } finally {
    await server.close();
  }
});

test('PWA-like popup windows are included and count time while focused', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server, {
      win: { id: 3, type: 'popup', focused: true },
      tab: { id: 11, url: 'https://www.youtube.com/watch?v=pwa' },
    });
    await bg.tick();
    assert.deepEqual(server.state.heartbeats, [{ domain: 'www.youtube.com', seconds: 0 }]);
    bg.state.now += 5000;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 2);
    assert.equal(server.state.heartbeats[1].seconds, 5);
    assert.equal(bg.updates.length, 0);
  } finally {
    await server.close();
  }
});

test('time accounting survives a simulated MV3 service-worker restart', async () => {
  const server = await startServer();
  try {
    const first = loadBackground(server);
    await first.tick();
    assert.deepEqual(server.state.heartbeats, [{ domain: 'www.youtube.com', seconds: 0 }]);

    const restarted = loadBackground(server, { storage: { ...first.storage } });
    restarted.state.now = first.state.now + 30_000;
    await restarted.tick();
    assert.equal(server.state.heartbeats.length, 2);
    assert.equal(server.state.heartbeats[1].seconds, 30,
      'the last active timestamp is restored so worker suspension does not erase time');
  } finally {
    await server.close();
  }
});

test('a hanging heartbeat times out and releases the in-flight lock', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server);
    server.state.mode = 'hang';
    const started = Date.now();
    await bg.tick();
    assert.ok(Date.now() - started >= 3800, 'the heartbeat should be aborted by the client timeout');
    assert.equal(server.state.heartbeats.length, 1);
    assert.equal(bg.updates.length, 1, 'a timed-out tracked tab goes to the offline page');
    assert.equal(new URL(bg.updates[0].url).pathname, '/offline.html');

    // Returning to the site must not be stuck behind a permanent inflight=true.
    server.state.mode = 'healthy';
    bg.state.tab = { id: 7, url: 'https://www.youtube.com/watch?v=abc' };
    bg.state.now += 5000;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 2);
    assert.equal(bg.warnings.length, 0);
  } finally {
    await server.close();
  }
});

test('a response whose headers arrive but body hangs also times out and releases the guard', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server);
    server.state.bodyHangRules = true;
    const started = Date.now();
    await bg.tick();
    assert.ok(Date.now() - started >= 3800, 'the body read must stay under the same timeout');
    server.state.bodyHangRules = false;
    bg.state.now += 5000;
    await bg.tick();
    assert.equal(server.state.requests.filter((r) => r.url === '/api/rules').length >= 2, true,
      'the next tick must be able to fetch rules instead of being stuck at inflight=true');
    assert.equal(server.state.heartbeats.length >= 1, true);
    assert.equal(bg.warnings.length, 0);
  } finally {
    await server.close();
  }
});

test('popup tracking switch defaults off, persists the opt-in and reverts on storage failure', async () => {
  const off = loadPopup();
  await new Promise((resolve) => setTimeout(resolve, 20));
  assert.equal(off.elements.trackUntracked.checked, false);
  assert.ok(off.elements.trackHint.textContent.startsWith('默认关闭'));

  off.elements.trackUntracked.checked = true;
  await off.elements.trackUntracked.fire('change');
  assert.equal(off.storage.anchorTrackUntracked, true);
  assert.ok(off.elements.trackHint.textContent.startsWith('已开启'));

  const on = loadPopup({ storage: { anchorTrackUntracked: true } });
  await new Promise((resolve) => setTimeout(resolve, 20));
  assert.equal(on.elements.trackUntracked.checked, true);
  assert.ok(on.elements.trackHint.textContent.startsWith('已开启'));

  const failing = loadPopup({ failSet: true });
  await new Promise((resolve) => setTimeout(resolve, 20));
  failing.elements.trackUntracked.checked = true;
  await failing.elements.trackUntracked.fire('change');
  assert.equal(failing.elements.trackUntracked.checked, false);
  assert.equal(failing.storage.anchorTrackUntracked, undefined);
  assert.ok(failing.elements.trackHint.textContent.includes('保存设置失败'));
});

test('loopback API rejects unsigned requests and rejects tampered response signatures', async () => {
  const server = await startServer();
  try {
    const unsigned = await fetch(server.base + '/api/rules');
    assert.equal(unsigned.status, 401);
    assert.equal(server.state.authFailures, 1);

    // A valid signature from the extension still works after the rejection.
    const bg = loadBackground(server);
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 1);
    assert.equal(server.state.authFailures, 1);

    // If a port squatter cannot sign the response, the extension must not trust its rules.
    server.state.badResponseSignature = true;
    server.state.rules = [{ domain: 'evil.example', displayName: '假规则', enabled: true, dailyLimitMinutes: 1 }];
    const bg2 = loadBackground(server, { storage: {} });
    await bg2.tick();
    assert.equal(bg2.storage.anchorRules, undefined, 'unverified rules must not be stored');
  } finally {
    await server.close();
  }
});

test('a browser without a pairing secret sends no protected requests', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server, { storage: { anchorClientId: '', anchorClientSecret: '' } });
    await bg.tick();
    assert.equal(server.state.requests.length, 0);
    assert.equal(server.state.authFailures, 0);
    assert.equal(bg.updates.length, 0);
  } finally {
    await server.close();
  }
});

test('a browser without a pairing secret still fails closed for cached enabled rules', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server, {
      storage: {
        anchorClientId: '',
        anchorClientSecret: '',
        anchorRules: [{ domain: 'youtube.com', displayName: 'YouTube', enabled: true, dailyLimitMinutes: 1 }],
      },
    });
    await bg.tick();
    assert.equal(server.state.requests.length, 0, 'an unpaired extension must not send protected requests');
    assert.equal(bg.updates.length, 1);
    assert.equal(new URL(bg.updates[0].url).pathname, '/offline.html');
  } finally {
    await server.close();
  }
});

test('an unsigned 401 cannot silently disable remembered rules; it fails closed and can recover', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server);
    await bg.tick();
    assert.equal(bg.storage.anchorRules.length, 1);
    assert.equal(server.state.heartbeats.length, 1);

    // A port squatter can answer 401 without knowing the pairing secret. That response cannot be
    // trusted as a real revocation, so remembered enabled rules must continue to fail closed.
    server.state.forceUnauthorized = true;
    bg.state.now += 5000;
    await bg.tick();
    assert.equal(bg.updates.length, 1);
    assert.equal(new URL(bg.updates[0].url).pathname, '/offline.html');
    assert.equal(bg.storage.anchorRules.length, 1, 'cached rules must not be erased on an unverifiable 401');

    // Once a signed rules request succeeds again, the same warning flag clears and heartbeats resume.
    server.state.forceUnauthorized = false;
    bg.state.tab = { id: 7, url: 'https://www.youtube.com/watch?v=abc' };
    bg.state.now += 61000;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 2);
    assert.equal(bg.storage.anchorRules.length, 1);
  } finally {
    await server.close();
  }
});

test('popup imports a desktop-generated pairing string without uploading the secret', async () => {
  const server = await startServer();
  try {
    const clientId = 'client-test-000001';
    const secret = 'testSecret-testSecret-testSecret-1234567890';
    server.state.secrets.set(clientId, secret);
    const popup = loadPopup({ useServer: server, storage: {} });
    assert.equal(await waitFor(() => popup.elements.pairForm.hidden === false
      && /需要完成配对/.test(popup.elements.statusText.textContent)), true);

    popup.elements.pairInvite.value = '000000';
    await popup.elements.pairBtn.fire('click');
    assert.equal(popup.storage.anchorClientId, undefined);
    assert.match(popup.elements.pairError.textContent, /配对串/);

    const before = server.state.requests.length;
    popup.elements.pairInvite.value = `ANCHORPAIR1.${clientId}.${secret}`;
    await popup.elements.pairBtn.fire('click');
    assert.equal(popup.storage.anchorClientId, clientId);
    assert.equal(popup.storage.anchorClientSecret, secret);
    assert.equal(await waitFor(() => popup.elements.pairTitle.textContent === '已配对'), true);
    assert.equal(popup.elements.pairForm.hidden, true);
    assert.match(popup.elements.statusText.textContent, /锚点正在守护/);
    assert.equal(popup.elements.rules.textContent, '1 条');
    // Importing must never POST the long-term secret to a loopback listener.
    assert.equal(server.state.requests.slice(before).some((entry) => entry.url === '/api/pair'), false);
    assert.equal(server.state.requests.slice(before).some((entry) => entry.method === 'POST'), false);
  } finally {
    await server.close();
  }
});

test('the background worker reacts immediately to a pairing-changed message', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server, { storage: { anchorClientId: '', anchorClientSecret: '' } });
    await bg.tick();
    bg.storage.anchorClientId = TEST_CLIENT_ID;
    bg.storage.anchorClientSecret = TEST_SECRET;
    const before = server.state.requests.length;
    assert.equal(typeof bg.listeners.message[0], 'function');
    bg.listeners.message[0]({ type: 'anchor-pairing-changed' }, {}, () => {});
    assert.equal(await waitFor(() => server.state.requests.slice(before).some((entry) => entry.url === '/api/rules')), true);
  } finally {
    await server.close();
  }
});

test('popup with a stored pairing signs its rules request and shows connected state', async () => {
  const server = await startServer();
  try {
    const popup = loadPopup({
      useServer: server,
      storage: { anchorClientId: TEST_CLIENT_ID, anchorClientSecret: TEST_SECRET },
    });
    assert.equal(await waitFor(() => popup.elements.pairTitle.textContent === '已配对'), true);
    assert.match(popup.elements.statusText.textContent, /锚点正在守护/);
    assert.equal(popup.elements.rules.textContent, '1 条');
    assert.equal(server.state.authFailures, 0);
  } finally {
    await server.close();
  }
});

test('a failed pairing import leaves the existing working pairing untouched', async () => {
  const server = await startServer();
  try {
    const popup = loadPopup({
      useServer: server,
      storage: { anchorClientId: TEST_CLIENT_ID, anchorClientSecret: TEST_SECRET },
    });
    assert.equal(await waitFor(() => popup.elements.pairTitle.textContent === '已配对'), true);
    const beforeId = popup.storage.anchorClientId;
    const beforeSecret = popup.storage.anchorClientSecret;
    const beforeInstall = popup.storage.anchorInstallId;
    popup.elements.pairInvite.value = 'ANCHORPAIR1.client-new-000001.wrongSecret-wrongSecret-wrongSecret-1234';
    await popup.elements.pairBtn.fire('click');
    assert.equal(popup.storage.anchorClientId, beforeId);
    assert.equal(popup.storage.anchorClientSecret, beforeSecret);
    assert.equal(popup.storage.anchorInstallId, beforeInstall);
    assert.match(popup.elements.pairError.textContent, /原来的配对没有改动/);
  } finally {
    await server.close();
  }
});

test('offline page waits for signed rules, not a public health response, before auto-returning', async () => {
  const server = await startServer();
  try {
    // A revoked pairing (or a port squatter answering health) must not bounce the tab back to the
    // site every few seconds. Only a correctly signed /api/rules request may trigger the return.
    server.state.forceUnauthorized = true;
    const page = loadOfflinePage(server);
    await new Promise((resolve) => setTimeout(resolve, 100));
    assert.equal(page.replaced, null);
    await page.interval();
    assert.equal(page.replaced, null);

    server.state.forceUnauthorized = false;
    await page.interval();
    assert.equal(page.replaced, 'https://www.youtube.com/watch?v=abc');
  } finally {
    await server.close();
  }
});

test('auth.js request signature matches the fixed C#/cross-language vector', async () => {
  const auth = vm.runInNewContext(authSource + '\n;AnchorAuth', {
    crypto: globalThis.crypto,
    btoa,
    TextEncoder,
  });
  const signature = await auth.signRequest(
    'test-secret', 'POST', '/api/site/heartbeat',
    '{"domain":"youtube.com","seconds":5}', '1700000000000', 'nonce-123');
  assert.equal(signature, 'OgXwjd4yPlz628cUXoiFoCqXXPIZS5fufR1PUhTBBvQ');
});

let passed = 0;
let failed = 0;
for (const { name, fn } of tests) {
  try {
    await fn();
    passed++;
    console.log(`  PASS  ${name}`);
  } catch (error) {
    failed++;
    console.log(`  FAIL  ${name}`);
    console.log('        ' + (error && error.message ? error.message : String(error)));
  }
}
console.log(`\n  ${passed} passed, ${failed} failed, ${tests.length} total`);
process.exitCode = failed === 0 ? 0 : 1;
