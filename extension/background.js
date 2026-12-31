// Anchor browser companion (Manifest V3).
// Reports active http(s) tab seconds to the Anchor desktop app on loopback and
// swaps a tab to the local unlock page when the app answers "blocked".

const API = 'http://127.0.0.1:18731';
const HEARTBEAT_SECONDS = 5;
const MIN_TICK_GAP_MS = 4000;
const RULES_MAX_AGE_MS = 60000;

let inflight = false;
let lastTickStarted = 0;
let rulesCache = [];
let rulesFetchedAt = 0;

chrome.runtime.onInstalled.addListener(() => {
  chrome.alarms.create('anchor-tick', { periodInMinutes: 0.5 });
  refreshRules();
});
chrome.runtime.onStartup.addListener(() => {
  chrome.alarms.create('anchor-tick', { periodInMinutes: 0.5 });
  refreshRules();
});
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === 'anchor-tick') tick();
});
chrome.tabs.onActivated.addListener(() => tick());
chrome.tabs.onUpdated.addListener((_id, changeInfo) => {
  if (changeInfo.status === 'complete' || changeInfo.url) tick();
});
chrome.windows.onFocusChanged.addListener((windowId) => {
  if (windowId !== chrome.windows.WINDOW_ID_NONE) tick();
});
chrome.idle.onStateChanged.addListener((state) => {
  if (state === 'active') tick();
});

// While the worker stays alive, keep the heartbeat cadence at five seconds.
setInterval(() => tick(), HEARTBEAT_SECONDS * 1000);

function normalizeDomain(raw) {
  let value = String(raw || '').trim().toLowerCase();
  value = value.replace(/^https?:\/\//, '');
  const cut = value.search(/[\/?#:]/);
  if (cut >= 0) value = value.slice(0, cut);
  if (value.startsWith('www.')) value = value.slice(4);
  return value;
}

function hostOf(hostname) {
  let host = String(hostname || '').toLowerCase().replace(/\.$/, '');
  if (host.startsWith('www.')) host = host.slice(4);
  return host;
}

function matchCachedRule(hostname) {
  const host = hostOf(hostname);
  let best = null;
  let bestLength = -1;
  for (const rule of rulesCache) {
    if (!rule.enabled) continue;
    const domain = normalizeDomain(rule.domain);
    if (!domain) continue;
    if (host === domain || host.endsWith('.' + domain)) {
      if (domain.length > bestLength) {
        best = rule;
        bestLength = domain.length;
      }
    }
  }
  return best;
}

async function loadCachedRules() {
  if (rulesCache.length > 0) return;
  try {
    const stored = await chrome.storage.local.get(['anchorRules']);
    if (Array.isArray(stored.anchorRules)) rulesCache = stored.anchorRules;
  } catch (_) {
    // Storage unavailable: keep the empty cache.
  }
}

async function refreshRules() {
  try {
    const response = await fetch(API + '/api/rules', { cache: 'no-store' });
    if (!response.ok) return false;
    const data = await response.json();
    rulesCache = Array.isArray(data.siteRules) ? data.siteRules : [];
    rulesFetchedAt = Date.now();
    try { await chrome.storage.local.set({ anchorRules: rulesCache, anchorRulesAt: rulesFetchedAt }); } catch (_) {}
    return true;
  } catch (_) {
    await loadCachedRules();
    return false;
  }
}

// Opt-in setting (stored by the popup): report time for sites that have no enabled rule.
async function untrackedTrackingEnabled() {
  try {
    const stored = await chrome.storage.local.get(['anchorTrackUntracked']);
    return stored.anchorTrackUntracked === true;
  } catch (_) {
    return false;
  }
}

async function handleOffline(tab, hostname, href) {
  await loadCachedRules();
  const rule = matchCachedRule(hostname);
  if (!rule) return; // No known enforced rule for this host: never break unrelated browsing.
  const destination = chrome.runtime.getURL('offline.html')
    + '?return=' + encodeURIComponent(href)
    + '&host=' + encodeURIComponent(hostname)
    + '&name=' + encodeURIComponent(rule.displayName || rule.domain);
  try { await chrome.tabs.update(tab.id, { url: destination }); } catch (_) {}
}

async function tick() {
  if (inflight) return;
  const now = Date.now();
  if (now - lastTickStarted < MIN_TICK_GAP_MS) return;
  inflight = true;
  try {
    const idleState = await chrome.idle.queryState(60);
    if (idleState !== 'active') return;

    const win = await chrome.windows.getLastFocused({ populate: false });
    if (!win || win.type !== 'normal' || win.focused === false) return;

    const tabs = await chrome.tabs.query({ active: true, windowId: win.id });
    const tab = tabs && tabs[0];
    if (!tab || !tab.url) return;

    let url;
    try { url = new URL(tab.url); } catch (_) { return; }
    if (url.protocol !== 'http:' && url.protocol !== 'https:') return;
    if ((url.hostname === '127.0.0.1' || url.hostname === 'localhost') && url.port === '18731') return;

    lastTickStarted = now;
    const hostname = url.hostname.toLowerCase();

    if (rulesCache.length === 0 && rulesFetchedAt === 0) await loadCachedRules();
    if (Date.now() - rulesFetchedAt > RULES_MAX_AGE_MS) await refreshRules();

    // Sites covered by an enabled rule always report (blocking must never weaken). Unmanaged sites
    // (no rule, or only a disabled rule) only report after the user turns on the popup setting.
    const tracked = matchCachedRule(hostname) !== null;
    if (!tracked && !(await untrackedTrackingEnabled())) return;

    let data;
    try {
      const response = await fetch(API + '/api/site/heartbeat', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ domain: hostname, seconds: HEARTBEAT_SECONDS }),
        cache: 'no-store',
      });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      data = await response.json();
    } catch (_) {
      await handleOffline(tab, hostname, tab.url);
      return;
    }

    if (!data.allowed && data.target) {
      const destination = API + '/unlock'
        + '?target=' + encodeURIComponent(data.target)
        + '&name=' + encodeURIComponent(data.ruleName || '这个网站')
        + '&return=' + encodeURIComponent(tab.url);
      try { await chrome.tabs.update(tab.id, { url: destination }); } catch (_) {}
    }
  } catch (error) {
    console.warn('anchor tick failed', error);
  } finally {
    inflight = false;
  }
}
