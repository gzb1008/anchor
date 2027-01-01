// Anchor browser companion (Manifest V3).
// Reports active http(s) tab seconds to the Anchor desktop app on loopback and
// swaps a tab to the local unlock page when the app answers "blocked".
//
// Counting and enforcement are deliberately separate:
//  - only the active tab of the focused normal/PWA window accumulates real elapsed seconds;
//  - every active tab of every normal/PWA window still gets a heartbeat with seconds=0 when
//    idle/unfocused, so an already-exhausted rule or night lock is still enforced.

const API = 'http://127.0.0.1:18731';
const HEARTBEAT_SECONDS = 5;
const MIN_TICK_GAP_MS = 4000;
const RULES_MAX_AGE_MS = 60000;
const FETCH_TIMEOUT_MS = 4000;
const MAX_SEND_SECONDS = 30;
// Persisted (tab id, host, timestamp) lets time survive MV3 service-worker suspension.
const ACTIVE_ACCOUNT_KEY = 'anchorActiveAccount';
const MAX_ACCRUAL_MS = 90000;
const DEFAULT_IDLE_THRESHOLD_SECONDS = 60;
const NORMAL_WINDOW_TYPES = ['normal', 'popup', 'app'];
let inflight = false;
let lastTickStarted = 0;
let rulesCache = [];
let categorySites = [];
let rulesFetchedAt = 0;
let idleThresholdSeconds = DEFAULT_IDLE_THRESHOLD_SECONDS;
let activeAccount = null;
let activeAccountLoaded = false;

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
chrome.idle.onStateChanged.addListener(() => tick());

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

// A site assigned to a category with a shared limit must report even when its own rule is
// disabled (or it has no rule), otherwise the desktop app can never enforce that category limit.
function matchCategorySite(hostname) {
  const host = hostOf(hostname);
  let best = null;
  let bestLength = -1;
  for (const entry of categorySites) {
    const domain = normalizeDomain(entry && entry.domain);
    if (!domain) continue;
    if (host === domain || host.endsWith('.' + domain)) {
      if (domain.length > bestLength) {
        best = entry;
        bestLength = domain.length;
      }
    }
  }
  return best;
}

async function fetchWithTimeout(url, options = {}) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), FETCH_TIMEOUT_MS);
  try {
    return await fetch(url, { ...options, signal: controller.signal });
  } finally {
    clearTimeout(timer);
  }
}

async function loadCachedRules() {
  if (rulesCache.length > 0) return;
  try {
    const stored = await chrome.storage.local.get([
      'anchorRules', 'anchorRulesAt', 'anchorIdleThresholdSeconds', 'anchorCategorySites',
    ]);
    if (Array.isArray(stored.anchorRules)) rulesCache = stored.anchorRules;
    if (Array.isArray(stored.anchorCategorySites)) categorySites = stored.anchorCategorySites;
    if (Number.isFinite(stored.anchorRulesAt)) rulesFetchedAt = stored.anchorRulesAt;
    if (Number.isFinite(stored.anchorIdleThresholdSeconds) && stored.anchorIdleThresholdSeconds > 0) {
      idleThresholdSeconds = stored.anchorIdleThresholdSeconds;
    }
  } catch (_) {
    // Storage unavailable: keep the empty cache.
  }
}

async function refreshRules() {
  try {
    const response = await fetchWithTimeout(API + '/api/rules', { cache: 'no-store' });
    if (!response.ok) return false;
    const data = await response.json();
    rulesCache = Array.isArray(data.siteRules) ? data.siteRules : [];
    categorySites = Array.isArray(data.categorySites) ? data.categorySites : [];
    const threshold = Number(data.idleThresholdSeconds);
    if (Number.isFinite(threshold) && threshold > 0) idleThresholdSeconds = threshold;
    rulesFetchedAt = Date.now();
    try {
      await chrome.storage.local.set({
        anchorRules: rulesCache,
        anchorCategorySites: categorySites,
        anchorRulesAt: rulesFetchedAt,
        anchorIdleThresholdSeconds: idleThresholdSeconds,
      });
    } catch (_) {}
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

async function loadActiveAccount() {
  if (activeAccountLoaded) return;
  activeAccountLoaded = true;
  try {
    const stored = await chrome.storage.local.get([ACTIVE_ACCOUNT_KEY]);
    const value = stored[ACTIVE_ACCOUNT_KEY];
    if (value && typeof value.tabId === 'number' && typeof value.host === 'string' && Number.isFinite(value.at)) {
      activeAccount = value;
    }
  } catch (_) {}
}

async function saveActiveAccount(value) {
  activeAccount = value;
  activeAccountLoaded = true;
  try { await chrome.storage.local.set({ [ACTIVE_ACCOUNT_KEY]: value }); } catch (_) {}
}

function elapsedSeconds(now, tabId, host) {
  if (!activeAccount) return 0;
  if (activeAccount.tabId !== tabId || activeAccount.host !== host) return 0;
  const delta = now - activeAccount.at;
  if (!Number.isFinite(delta) || delta <= 0 || delta > MAX_ACCRUAL_MS) return 0;
  // Floor: never report more whole seconds than actually elapsed. The server still caps to 30.
  return Math.min(MAX_SEND_SECONDS, Math.max(0, Math.floor(delta / 1000)));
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
  lastTickStarted = now;
  inflight = true;
  let nextActiveAccount = null;
  try {
    await loadActiveAccount();
    await loadCachedRules();
    if (rulesFetchedAt === 0 || now - rulesFetchedAt > RULES_MAX_AGE_MS) await refreshRules();

    const idleThreshold = Math.max(15, Math.min(3600, Number(idleThresholdSeconds) || DEFAULT_IDLE_THRESHOLD_SECONDS));
    const idleState = await chrome.idle.queryState(idleThreshold);
    const idleActive = idleState === 'active';
    const windows = await chrome.windows.getAll({ populate: false, windowTypes: NORMAL_WINDOW_TYPES });
    if (!Array.isArray(windows)) return;
    const untracked = await untrackedTrackingEnabled();

    for (const win of windows) {
      if (!win || !NORMAL_WINDOW_TYPES.includes(win.type)) continue;
      let tabs = [];
      try { tabs = await chrome.tabs.query({ active: true, windowId: win.id }); } catch (_) { continue; }
      const tab = tabs && tabs[0];
      if (!tab || !tab.url) continue;
      let url;
      try { url = new URL(tab.url); } catch (_) { continue; }
      if (url.protocol !== 'http:' && url.protocol !== 'https:') continue;
      if ((url.hostname === '127.0.0.1' || url.hostname === 'localhost') && url.port === '18731') continue;

      const hostname = url.hostname.toLowerCase();
      const tracked = matchCachedRule(hostname) !== null || matchCategorySite(hostname) !== null;
      if (!tracked && !untracked) continue;

      const countable = idleActive && win.focused === true;
      const seconds = countable ? elapsedSeconds(now, tab.id, hostname) : 0;

      let data;
      try {
        const response = await fetchWithTimeout(API + '/api/site/heartbeat', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ domain: hostname, seconds }),
          cache: 'no-store',
        });
        if (!response.ok) throw new Error('HTTP ' + response.status);
        data = await response.json();
      } catch (_) {
        // A timeout or unreachable app must not leave the tick stuck. Fail closed only for a
        // remembered enabled rule, and do not bank elapsed time across an unreachable interval.
        await handleOffline(tab, hostname, tab.url);
        continue;
      }

      if (countable) nextActiveAccount = { tabId: tab.id, host: hostname, at: now };

      if (!data.allowed && data.target) {
        const destination = API + '/unlock'
          + '?target=' + encodeURIComponent(data.target)
          + '&name=' + encodeURIComponent(data.ruleName || '这个网站')
          + '&return=' + encodeURIComponent(tab.url);
        try { await chrome.tabs.update(tab.id, { url: destination }); } catch (_) {}
      }
    }
  } catch (error) {
    console.warn('anchor tick failed', error);
  } finally {
    await saveActiveAccount(nextActiveAccount);
    inflight = false;
  }
}
