// Behavioural tests for extension/background.js using a fake chrome API surface,
// a fake clock and a tiny local HTTP stand-in for the Anchor desktop app.
// Run: node tests/extension.test.mjs  (from the repository root)
import assert from 'node:assert/strict';
import http from 'node:http';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../extension/background.js', import.meta.url), 'utf8');
const popupSource = readFileSync(new URL('../extension/popup.js', import.meta.url), 'utf8');
const API_PREFIX = 'http://127.0.0.1:18731';
const tests = [];
const test = (name, fn) => tests.push({ name, fn });

async function startServer() {
  const state = {
    mode: 'healthy',
    blocked: false,
    requests: [],
    heartbeats: [],
    rules: [{ domain: 'youtube.com', displayName: 'YouTube', enabled: true, dailyLimitMinutes: 1 }],
  };
  const server = http.createServer((req, res) => {
    let raw = '';
    req.on('data', (chunk) => { raw += chunk; });
    req.on('end', () => {
      state.requests.push({ method: req.method, url: req.url });
      if (state.mode === 'offline') {
        req.socket.destroy();
        return;
      }
      res.setHeader('Content-Type', 'application/json');
      if (req.url === '/api/rules') {
        res.end(JSON.stringify({ siteRules: state.rules, ticketsRemaining: 2 }));
        return;
      }
      if (req.url === '/api/site/heartbeat') {
        let data = {};
        try { data = JSON.parse(raw); } catch (_) {}
        state.heartbeats.push(data);
        if (state.blocked) {
          res.end(JSON.stringify({
            allowed: false, code: 'limit', target: 'site:youtube.com', ruleName: 'YouTube',
            message: '今天的额度已经用完', usedSeconds: 60, limitSeconds: 60, ticketsRemaining: 2,
          }));
        } else {
          res.end(JSON.stringify({
            allowed: true, code: 'allowed', target: 'site:youtube.com', ruleName: 'YouTube', ticketsRemaining: 2,
          }));
        }
        return;
      }
      res.statusCode = 404;
      res.end('{}');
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
  };
  const updates = [];
  const warnings = [];
  const alarms = [];
  const storage = { ...(options.storage ?? {}) };
  const listeners = {
    installed: [], startup: [], alarm: [], activated: [], updated: [], focus: [], idle: [],
  };
  let intervalCallback = null;

  const chrome = {
    runtime: {
      onInstalled: { addListener: (fn) => listeners.installed.push(fn) },
      onStartup: { addListener: (fn) => listeners.startup.push(fn) },
      getURL: (path) => 'chrome-extension://testid/' + path,
    },
    alarms: {
      create: (name, info) => alarms.push({ name, ...info }),
      onAlarm: { addListener: (fn) => listeners.alarm.push(fn) },
    },
    tabs: {
      query: async () => [{ ...state.tab }],
      update: async (id, props) => {
        updates.push({ id, ...props });
        state.tab = { ...state.tab, url: props.url };
        return {};
      },
      onActivated: { addListener: (fn) => listeners.activated.push(fn) },
      onUpdated: { addListener: (fn) => listeners.updated.push(fn) },
    },
    windows: {
      WINDOW_ID_NONE: -1,
      getLastFocused: async () => state.win,
      onFocusChanged: { addListener: (fn) => listeners.focus.push(fn) },
    },
    idle: {
      queryState: async () => state.idle,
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
    console: { warn: (...args) => warnings.push(args.join(' ')) },
    fetch: (input, init) => fetch(String(input).replace(API_PREFIX, server.base), init),
    setInterval: (callback) => { intervalCallback = callback; return 1; },
    clearInterval: () => {},
    setTimeout,
    clearTimeout,
  };
  vm.runInNewContext(source, sandbox, { filename: 'background.js' });
  assert.equal(typeof intervalCallback, 'function', 'background script must install its tick interval');
  return {
    state, updates, warnings, alarms, storage, listeners, server: server.state,
    tick: () => intervalCallback(),
  };
}

function loadPopup(options = {}) {
  const storage = { ...(options.storage ?? {}) };
  const elements = {};
  for (const id of ['status', 'statusText', 'hint', 'tickets', 'rules', 'night', 'refreshBtn', 'trackUntracked', 'trackHint']) {
    elements[id] = {
      id, checked: false, textContent: '', innerHTML: '',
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
  const fetch = async (input) => ({
    ok: true,
    json: async () => (String(input).includes('/api/health')
      ? { version: '0.7.0', ticketsRemaining: 2 }
      : { siteRules: [{ enabled: true }], nightLock: { enabled: true, start: '00:00', end: '07:00' } }),
  });
  vm.runInNewContext(popupSource, { chrome, document, fetch, console });
  return { storage, elements };
}

test('active tab heartbeats, blocks, redirects, then skips the local unlock page', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server);
    await bg.tick();
    assert.deepEqual(server.state.heartbeats, [{ domain: 'www.youtube.com', seconds: 5 }]);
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
    assert.equal(bg.updates[0].id, 7);

    // Once the tab is the local unlock page, the extension must neither count it nor redirect it again.
    bg.state.now += 5000;
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 2);
    assert.equal(bg.updates.length, 1);
    assert.equal(bg.warnings.length, 0);
  } finally {
    await server.close();
  }
});

test('idle, unfocused, non-normal windows and non-web tabs are never counted', async () => {
  const server = await startServer();
  try {
    const bg = loadBackground(server);
    bg.state.idle = 'idle';
    await bg.tick();
    bg.state.idle = 'locked';
    await bg.tick();
    bg.state.idle = 'active';
    bg.state.win = { id: 1, type: 'normal', focused: false };
    await bg.tick();
    bg.state.win = { id: 1, type: 'popup', focused: true };
    await bg.tick();
    bg.state.win = { id: 1, type: 'normal', focused: true };
    bg.state.tab = { id: 7, url: 'edge://extensions/' };
    await bg.tick();
    bg.state.tab = { id: 7, url: 'http://127.0.0.1:18731/unlock?target=site:youtube.com' };
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 0);
    assert.equal(server.state.requests.length, 0);
    assert.equal(bg.updates.length, 0);

    bg.state.tab = { id: 7, url: 'https://www.youtube.com/' };
    await bg.tick();
    assert.equal(server.state.heartbeats.length, 1);
    assert.equal(server.state.heartbeats[0].domain, 'www.youtube.com');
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
    assert.deepEqual(server.state.heartbeats, [{ domain: 'example.org', seconds: 5 }]);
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
    assert.deepEqual(server.state.heartbeats, [{ domain: 'www.youtube.com', seconds: 5 }]);
    assert.equal(bg.updates.length, 0, 'tracking an unmanaged site must not redirect it');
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
