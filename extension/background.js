// Anchor browser companion (Manifest V3).
// Reports active http(s) tab seconds to the Anchor desktop app on loopback and
// swaps a tab to the local unlock page when the app answers "blocked".
//
// Counting and enforcement are deliberately separate:
//  - only the active tab of the focused normal/PWA window accumulates real elapsed seconds;
//  - every active tab of every normal/PWA window still gets a heartbeat with seconds=0 when
//    idle/unfocused, so an already-exhausted rule or night lock is still enforced.

importScripts('auth.js');

const API = 'http://127.0.0.1:18731';
const HEARTBEAT_SECONDS = 5;
const MIN_TICK_GAP_MS = 4000;
const RULES_MAX_AGE_MS = 60000;
const FETCH_TIMEOUT_MS = 4000;
const MAX_SEND_SECONDS = 120;
// Per-tab (host, timestamp, fractional remainder) accounts survive MV3 service-worker
// suspension and keep one tab's elapsed time from being credited to another tab.
const TAB_ACCOUNTS_KEY = 'anchorTabAccounts';
const MAX_ACCRUAL_MS = 120000;
const DEFAULT_IDLE_THRESHOLD_SECONDS = 60;
const NORMAL_WINDOW_TYPES = ['normal', 'popup', 'app'];
const PAIRING_ID_KEY = 'anchorClientId';
const PAIRING_SECRET_KEY = 'anchorClientSecret';
const INSTALL_ID_KEY = 'anchorInstallId';
let inflight = false;
let lastTickStarted = 0;
let rulesCache = [];
let categorySites = [];
let rulesFetchedAt = 0;
let idleThresholdSeconds = DEFAULT_IDLE_THRESHOLD_SECONDS;
let tabAccounts = {};
let tabAccountsLoaded = false;
let pairing = null;
let lastPairingFingerprint = '';
let pairingRejected = false;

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
  // URL changes (including the browser back button) bypass the 4-second heartbeat throttle so a
  // user cannot return to a blocked site for several seconds before the next normal tick.
  if (changeInfo.status === 'complete' || changeInfo.url) tick(true);
});
chrome.tabs.onRemoved.addListener((tabId) => {
  if (!tabAccounts[tabId]) return;
  delete tabAccounts[tabId];
  void saveTabAccounts();
});
chrome.windows.onFocusChanged.addListener((windowId) => {
  if (windowId !== chrome.windows.WINDOW_ID_NONE) tick();
});
chrome.idle.onStateChanged.addListener(() => tick());
chrome.runtime.onMessage.addListener((message, _sender, sendResponse) => {
  if (!message || message.type !== 'anchor-pairing-changed') return false;
  // The popup has just imported a desktop-generated pairing string. Drop the in-memory pairing
  // and rules caches and refresh immediately instead of waiting for the 30-second alarm.
  pairing = null;
  lastPairingFingerprint = '';
  pairingRejected = false;
  rulesCache = [];
  categorySites = [];
  rulesFetchedAt = 0;
  tabAccounts = {};
  tabAccountsLoaded = true;
  lastTickStarted = 0;
  (async () => {
    try { await tick(); } catch (_) {}
  })();
  try { sendResponse({ ok: true }); } catch (_) {}
  return false;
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

async function fetchTextWithTimeout(url, options = {}) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), FETCH_TIMEOUT_MS);
  try {
    const response = await fetch(url, { ...options, signal: controller.signal });
    // Keep the timeout armed while reading the body. Clearing it right after the headers arrive
    // would let a listener that sends headers and then hangs the body freeze the whole guard.
    const text = await response.text();
    return { response, text };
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

// A paired browser profile holds a random per-profile secret. The pairing code is only used
// once to enroll it; every API request is then signed with HMAC and its response is verified.
async function loadPairing() {
  let next = null;
  try {
    const stored = await chrome.storage.local.get([PAIRING_ID_KEY, PAIRING_SECRET_KEY, INSTALL_ID_KEY]);
    const id = stored[PAIRING_ID_KEY];
    const secret = stored[PAIRING_SECRET_KEY];
    let installId = stored[INSTALL_ID_KEY];
    if (typeof id === 'string' && id.length >= 8 && typeof secret === 'string' && secret.length >= 32) {
      if (typeof installId !== 'string' || installId.length < 8) {
        installId = AnchorAuth.randomToken(16);
        try { await chrome.storage.local.set({ [INSTALL_ID_KEY]: installId }); }
        catch (_) { installId = ''; } // never bind a server-side id that this browser cannot remember
      }
      next = { clientId: id, secret, installId };
    }
  } catch (_) {
    next = null;
  }
  const fingerprint = next ? next.clientId + ':' + next.secret + ':' + next.installId : '';
  if (fingerprint !== lastPairingFingerprint) {
    lastPairingFingerprint = fingerprint;
    pairingRejected = false;
    rulesFetchedAt = 0; // the next tick refreshes with the new identity
  }
  pairing = next;
  return pairing;
}

async function signedJson(path, options = {}) {
  if (!pairing) {
    const error = new Error('pairing required');
    error.code = 'PAIRING_REQUIRED';
    throw error;
  }
  const method = (options.method || 'GET').toUpperCase();
  const body = typeof options.body === 'string' ? options.body : '';
  const timestamp = String(Date.now());
  const nonce = AnchorAuth.randomToken(16);
  const signature = await AnchorAuth.signRequest(pairing.secret, method, path, body, timestamp, nonce);
  const headers = {
    ...(options.headers || {}),
    'X-Anchor-Client-Id': pairing.clientId,
    'X-Anchor-Timestamp': timestamp,
    'X-Anchor-Nonce': nonce,
    'X-Anchor-Signature': signature,
  };
  if (pairing.installId) headers['X-Anchor-Install-Id'] = pairing.installId;
  const { response, text } = await fetchTextWithTimeout(API + path, { ...options, method, headers });
  if (response.status === 401) {
    const error = new Error('pairing required');
    error.code = 'PAIRING_REQUIRED';
    throw error;
  }
  const responseSignature = response.headers.get('X-Anchor-Response-Signature');
  if (!responseSignature
      || !(await AnchorAuth.verifyResponse(pairing.secret, nonce, response.status, text, responseSignature))) {
    const error = new Error('invalid response signature');
    error.code = 'BAD_RESPONSE';
    throw error;
  }
  let data = null;
  if (text) {
    try { data = JSON.parse(text); }
    catch (_) {
      const error = new Error('invalid response');
      error.code = 'BAD_RESPONSE';
      throw error;
    }
  }
  return { response, data };
}

async function refreshRules() {
  await loadPairing();
  try {
    const { response, data } = await signedJson('/api/rules', { cache: 'no-store' });
    if (!response.ok || !data) return false;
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
    pairingRejected = false;
    return true;
  } catch (error) {
    if (error && error.code === 'PAIRING_REQUIRED') {
      pairingRejected = true;
      rulesFetchedAt = Date.now();
      await loadCachedRules();
      return false;
    }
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

async function loadTabAccounts() {
  if (tabAccountsLoaded) return;
  tabAccountsLoaded = true;
  try {
    const stored = await chrome.storage.local.get([TAB_ACCOUNTS_KEY]);
    const list = stored[TAB_ACCOUNTS_KEY];
    if (!Array.isArray(list)) return;
    const next = {};
    for (const value of list) {
      if (value && typeof value.tabId === 'number' && typeof value.host === 'string' && Number.isFinite(value.at)) {
        next[value.tabId] = value;
      }
    }
    tabAccounts = next;
  } catch (_) {}
}

async function saveTabAccounts() {
  try { await chrome.storage.local.set({ [TAB_ACCOUNTS_KEY]: Object.values(tabAccounts) }); } catch (_) {}
}

// Returns whole seconds and the fractional millisecond remainder for one active tab. A tab that
// was not observed in the immediately preceding tick starts a fresh account; time spent while it
// was not the observed active tab is never silently credited to it.
function accrueActiveTab(now, tab, host, countable) {
  const existing = tabAccounts[tab.id];
  const continuing = existing && existing.host === host && Number.isFinite(existing.at);
  let seconds = 0;
  let carryMs = 0;
  if (countable && continuing) {
    const delta = now - existing.at;
    if (Number.isFinite(delta) && delta > 0 && delta <= MAX_ACCRUAL_MS) {
      const totalMs = (Number.isFinite(existing.carryMs) ? existing.carryMs : 0) + delta;
      seconds = Math.min(MAX_SEND_SECONDS, Math.floor(totalMs / 1000));
      carryMs = Math.max(0, totalMs - seconds * 1000);
    }
  }
  tabAccounts[tab.id] = { tabId: tab.id, host, at: now, carryMs };
  return seconds;
}

async function handleOffline(tab, hostname, href, force = false) {
  await loadCachedRules();
  const rule = matchCachedRule(hostname);
  const category = matchCategorySite(hostname);
  // Normally only enabled rules fail closed offline. When the server answers 401/fails while
  // issuing a page token, known category-scoped sites also fail closed instead of silently opening.
  if (!rule && !(force && category)) return;
  const destination = chrome.runtime.getURL('offline.html')
    + '?return=' + encodeURIComponent(href)
    + '&host=' + encodeURIComponent(hostname)
    + '&name=' + encodeURIComponent(rule ? (rule.displayName || rule.domain) : (category.categoryName || hostname));
  if (!(await isStillOnTabUrl(tab.id, href))) return;
  try { await chrome.tabs.update(tab.id, { url: destination }); } catch (_) {}
}

// The token request / offline decision is asynchronous. Only redirect if the user is still on the
// restricted page; otherwise a late response would yank a page they navigated to back to the wall.
async function isStillOnTabUrl(tabId, href) {
  try {
    const current = await chrome.tabs.get(tabId);
    return Boolean(current && current.url === href);
  } catch (_) {
    return false;
  }
}

async function openUnlockPage(tab, data, hostname, href) {
  let pageToken = '';
  let failure = null;
  try {
    const { response, data: pageData } = await signedJson('/api/unlock/page', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ target: data.target, name: data.ruleName || '这个网站' }),
      cache: 'no-store',
    });
    if (response.ok && pageData && typeof pageData.token === 'string') pageToken = pageData.token;
  } catch (error) {
    failure = error;
    if (error && error.code === 'PAIRING_REQUIRED') {
      pairingRejected = true;
      rulesFetchedAt = Date.now();
    }
  }
  if (!pageToken && failure && failure.code !== 'PAIRING_REQUIRED' && failure.code !== 'BAD_RESPONSE') {
    // Network failure while minting the page token: show the offline page rather than a dead link.
    await handleOffline(tab, hostname, href, true);
    return;
  }
  // A token failure with a valid-looking error response falls back to /unlock without a token;
  // the desktop answers 403 and never issues a token anonymously.
  const destination = API + '/unlock'
    + '?target=' + encodeURIComponent(data.target)
    + '&name=' + encodeURIComponent(data.ruleName || '这个网站')
    + '&return=' + encodeURIComponent(href)
    + (pageToken ? '&pt=' + encodeURIComponent(pageToken) : '');
  if (!(await isStillOnTabUrl(tab.id, href))) return;
  try { await chrome.tabs.update(tab.id, { url: destination }); } catch (_) {}
}

async function tick(force = false) {
  if (inflight) return;
  const now = Date.now();
  if (!force && now - lastTickStarted < MIN_TICK_GAP_MS) return;
  lastTickStarted = now;
  inflight = true;
  const seenTabs = new Set();
  try {
    await loadTabAccounts();
    await loadPairing();
    await loadCachedRules();
    const hasPairing = Boolean(pairing);
    if (!hasPairing) {
      // Without keys we cannot send heartbeats, but we still must not let cached restricted
      // sites open freely. They go to the offline page and stay there until pairing is restored.
      pairingRejected = true;
      rulesFetchedAt = Date.now();
    } else if (pairingRejected) {
      // An unverifiable 401 can be a squatter or a revoked pairing. Back off to one refresh per
      // minute but keep using the cached rules so remembered enabled rules fail closed.
      if (now - rulesFetchedAt > RULES_MAX_AGE_MS) await refreshRules();
    } else if (rulesFetchedAt === 0 || now - rulesFetchedAt > RULES_MAX_AGE_MS) await refreshRules();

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
      seenTabs.add(tab.id);

      // A focused tab that is actually producing audio (e.g. a long video) keeps counting even
      // when no mouse/keyboard input has arrived for a while. Otherwise 60 s of watching would
      // silently stop the clock and long videos would never consume their quota.
      const countable = hasPairing && win.focused === true && (idleActive || tab.audible === true);
      const seconds = accrueActiveTab(now, tab, hostname, countable);
      const audible = win.focused === true && tab.audible === true;

      let data;
      try {
        const { response, data: heartbeatData } = await signedJson('/api/site/heartbeat', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(audible ? { domain: hostname, seconds, audible: true } : { domain: hostname, seconds }),
          cache: 'no-store',
        });
        if (!response.ok) throw new Error('HTTP ' + response.status);
        data = heartbeatData;
      } catch (error) {
        if (error && error.code === 'PAIRING_REQUIRED') {
          pairingRejected = true;
          rulesFetchedAt = Date.now();
          // A 401 response is not signed, so it cannot be trusted as a real "you are unpaired".
          // Fail closed with the cached rules/category sites instead of silently letting the site through.
          await handleOffline(tab, hostname, tab.url, true);
          continue;
        }
        // A timeout or unreachable app must not leave the tick stuck. Fail closed only for a
        // remembered enabled rule, and do not bank elapsed time across an unreachable interval.
        await handleOffline(tab, hostname, tab.url);
        continue;
      }

      if (!data.allowed && data.target) {
        await openUnlockPage(tab, data, hostname, tab.url);
      }
    }
    // Any tab that was not the observed active tab in this tick must not bank time while the
    // user is elsewhere (including untracked tabs or a minimized/unfocused window).
    for (const key of Object.keys(tabAccounts)) {
      if (!seenTabs.has(Number(key))) delete tabAccounts[key];
    }
  } catch (error) {
    console.warn('anchor tick failed', error);
  } finally {
    await saveTabAccounts();
    inflight = false;
  }
}
