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
    idleThresholdSeconds: 60,
    rules: [{ domain: 'youtube.com', displayName: 'YouTube', enabled: true, dailyLimitMinutes: 1 }],
    categorySites: [],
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
        res.end(JSON.stringify({
          siteRules: state.rules, categorySites: state.categorySites, ticketsRemaining: 2,
          idleThresholdSeconds: state.idleThresholdSeconds,
        }));
        return;
      }
      if (req.url === '/api/site/heartbeat') {
        let data = {};
        try { data = JSON.parse(raw); } catch (_) {}
        state.heartbeats.push(data);
        if (state.mode === 'hang') return; // deliberately never answer; the client timeout must recover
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
    extraWindows: options.extraWindows ?? [],
    idleThresholdQuery: null,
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
    assert.equal(server.state.heartbeats[2].seconds, 30, 'suspended/long gaps are capped at 30s per heartbeat');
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
