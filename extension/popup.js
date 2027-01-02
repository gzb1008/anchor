const API = 'http://127.0.0.1:18731';
const PAIRING_ID_KEY = 'anchorClientId';
const PAIRING_SECRET_KEY = 'anchorClientSecret';
const FETCH_TIMEOUT_MS = 4000;
const trackCheckbox = document.getElementById('trackUntracked');
const trackHint = document.getElementById('trackHint');
const TRACK_OFF_HINT = '默认关闭：只上报已启用网站规则匹配到的网站，以及已归入分类总限额或夜间范围的已知站点。开启后，没有启用规则的网站也会计入今日用量（只保存在本机）；已启用的规则和拦截不受影响。';
const TRACK_ON_HINT = '已开启：没有启用规则的网站也会计入今日用量（只保存在本机）；已启用的网站规则和拦截不受影响。若未设限网站归在设有总限额的分类里，分类额度用完时也会按分类规则拦截。';
let pairingBusy = false;

function $id(id) { return document.getElementById(id); }

function pairingError(message, code) {
  const error = new Error(message);
  error.code = code;
  return error;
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

async function loadStoredPairing() {
  try {
    const stored = await chrome.storage.local.get([PAIRING_ID_KEY, PAIRING_SECRET_KEY]);
    const id = stored[PAIRING_ID_KEY];
    const secret = stored[PAIRING_SECRET_KEY];
    if (typeof id === 'string' && id.length >= 8 && typeof secret === 'string' && secret.length >= 32) {
      return { clientId: id, secret };
    }
  } catch (_) {}
  return null;
}

async function signedRulesRequest(pairing) {
  const path = '/api/rules';
  const timestamp = String(Date.now());
  const nonce = AnchorAuth.randomToken(16);
  const signature = await AnchorAuth.signRequest(pairing.secret, 'GET', path, '', timestamp, nonce);
  const response = await fetchWithTimeout(API + path, {
    cache: 'no-store',
    headers: {
      'X-Anchor-Client-Id': pairing.clientId,
      'X-Anchor-Timestamp': timestamp,
      'X-Anchor-Nonce': nonce,
      'X-Anchor-Signature': signature,
    },
  });
  const text = await response.text();
  if (response.status === 401) throw pairingError('pairing required', 'PAIRING_REQUIRED');
  const responseSignature = response.headers.get('X-Anchor-Response-Signature');
  if (!responseSignature
      || !(await AnchorAuth.verifyResponse(pairing.secret, nonce, response.status, text, responseSignature))) {
    throw pairingError('invalid response signature', 'BAD_RESPONSE');
  }
  if (!response.ok) throw pairingError('HTTP ' + response.status, 'BAD_RESPONSE');
  try { return JSON.parse(text); }
  catch (_) { throw pairingError('invalid response', 'BAD_RESPONSE'); }
}

function setPairingUi(mode, hint) {
  const title = $id('pairTitle');
  const badge = $id('pairBadge');
  const pairHint = $id('pairHint');
  const form = $id('pairForm');
  const repair = $id('repairBtn');
  const code = $id('pairCode');
  badge.classList.remove('invalid');
  if (mode === 'connected') {
    title.textContent = '已配对';
    badge.textContent = '已连接';
    pairHint.textContent = hint || '本机接口请求已签名校验；可在桌面设置里撤销这个浏览器。';
    form.hidden = true;
    repair.hidden = false;
  } else if (mode === 'invalid') {
    title.textContent = '配对已失效';
    badge.textContent = '需重新配对';
    badge.classList.add('invalid');
    pairHint.textContent = hint || '请到桌面端「设置 → 本机接口与浏览器配对」重新生成配对码，再点「重新配对」。';
    form.hidden = true;
    repair.hidden = false;
  } else if (mode === 'offline') {
    title.textContent = '已配对 · 未连接';
    badge.textContent = '未连接';
    badge.classList.add('invalid');
    pairHint.textContent = hint || '没有连上桌面端锚点；请确认它正在运行。';
    form.hidden = true;
    repair.hidden = false;
  } else {
    title.textContent = '浏览器尚未配对';
    badge.textContent = '未配对';
    badge.classList.add('invalid');
    pairHint.textContent = hint || '打开桌面端「设置 → 本机接口与浏览器配对」，生成 6 位配对码后在这里输入。';
    form.hidden = false;
    repair.hidden = true;
    if (code) code.disabled = false;
  }
}

function showPairForm() {
  $id('pairForm').hidden = false;
  $id('repairBtn').hidden = true;
  $id('pairError').textContent = '';
  $id('pairCode').focus();
}

function detectBrowserName() {
  const ua = (typeof navigator !== 'undefined' && navigator.userAgent) ? navigator.userAgent : '';
  if (/Edg\//.test(ua)) return 'Microsoft Edge 扩展';
  if (/Chrome\//.test(ua)) return 'Chrome 扩展';
  if (/Firefox\//.test(ua)) return 'Firefox 扩展';
  return '浏览器扩展';
}

async function pair() {
  if (pairingBusy) return;
  const codeInput = $id('pairCode');
  const pairButton = $id('pairBtn');
  const pairError = $id('pairError');
  const code = codeInput.value.trim();
  pairError.textContent = '';
  if (!/^\d{6}$/.test(code)) {
    pairError.textContent = '请输入桌面端显示的 6 位数字配对码。';
    codeInput.focus();
    return;
  }
  pairingBusy = true;
  pairButton.disabled = true;
  codeInput.disabled = true;
  const clientId = AnchorAuth.randomToken(16);
  const secret = AnchorAuth.randomToken(32);
  try {
    const body = JSON.stringify({ code, clientId, secret, name: detectBrowserName() });
    const response = await fetchWithTimeout(API + '/api/pair', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body,
      cache: 'no-store',
    });
    const text = await response.text();
    let data = null;
    try { data = JSON.parse(text); } catch (_) {}
    if (!response.ok || !data || !data.success) {
      pairError.textContent = (data && data.error) ? data.error : '配对失败，请确认锚点正在运行并重新生成配对码。';
      return;
    }
    const signature = response.headers.get('X-Anchor-Response-Signature');
    if (!signature
        || !(await AnchorAuth.verifyPairingResponse(secret, response.status, text, signature))) {
      pairError.textContent = '配对响应校验失败，可能被其他本机程序冒充；未保存配对信息。';
      return;
    }
    await chrome.storage.local.set({ [PAIRING_ID_KEY]: clientId, [PAIRING_SECRET_KEY]: secret });
    codeInput.value = '';
    $id('pairForm').hidden = true;
    $id('repairBtn').hidden = false;
    try {
      if (chrome.runtime && chrome.runtime.sendMessage) {
        const sent = chrome.runtime.sendMessage({ type: 'anchor-pairing-changed' });
        if (sent && typeof sent.catch === 'function') sent.catch(() => {});
      }
    } catch (_) {}
    await load();
  } catch (_) {
    pairError.textContent = '无法连接锚点主程序；请确认它正在运行后重试。';
  } finally {
    pairingBusy = false;
    pairButton.disabled = false;
    codeInput.disabled = false;
  }
}

function clearStats() {
  $id('tickets').textContent = '—';
  $id('rules').textContent = '—';
  $id('night').textContent = '—';
}

function showUnavailable(offline, hint) {
  const statusEl = $id('status');
  statusEl.classList.remove('offline');
  statusEl.classList.add('offline');
  $id('statusText').textContent = offline ? '未连接到锚点主程序' : '锚点正在运行，但需要完成配对';
  $id('hint').textContent = hint;
  clearStats();
}

async function load() {
  const statusEl = $id('status');
  const statusText = $id('statusText');
  const hint = $id('hint');
  const tickets = $id('tickets');
  const rules = $id('rules');
  const night = $id('night');
  statusEl.classList.remove('offline', 'warn');
  let health = null;
  try {
    const healthResponse = await fetchWithTimeout(API + '/api/health', { cache: 'no-store' });
    if (healthResponse.ok) health = await healthResponse.json();
  } catch (_) {}
  const pairing = await loadStoredPairing();
  if (!health) {
    if (pairing) {
      setPairingUi('offline');
      statusEl.classList.add('offline');
      statusText.textContent = '未连接到锚点主程序';
      hint.textContent = '请确认系统托盘里的锚点正在运行。主程序未运行时，已启用的网站规则会暂时显示为拦截提示页。';
    } else {
      setPairingUi('unpaired', '未能连接桌面端；配对前请先确认锚点正在运行。');
      statusEl.classList.add('offline');
      statusText.textContent = '未连接到锚点主程序';
      hint.textContent = '请确认系统托盘里的锚点正在运行，再生成配对码。';
    }
    clearStats();
    return;
  }
  if (!pairing) {
    setPairingUi('unpaired');
    showUnavailable(false, '完成配对后，网站时长才会同步到本机锚点。数据只保存在这台电脑上。');
    return;
  }
  try {
    const ruleData = await signedRulesRequest(pairing);
    setPairingUi('connected');
    statusEl.classList.remove('offline', 'warn');
    statusText.textContent = '锚点正在守护 · v' + health.version;
    hint.textContent = '网站时长只在浏览器窗口活跃且未空闲时累计，数据只保存在本机。';
    tickets.innerHTML = '';
    tickets.append(String(health.ticketsRemaining));
    const unit = document.createElement('small');
    unit.textContent = '张';
    tickets.append(unit);
    const enabled = (ruleData.siteRules || []).filter((r) => r.enabled).length;
    rules.textContent = enabled + ' 条';
    const nl = ruleData.nightLock;
    night.textContent = nl ? (nl.enabled ? '已开启 ' + nl.start + '–' + nl.end : '已关闭') : '—';
  } catch (error) {
    if (error && error.code === 'PAIRING_REQUIRED') {
      setPairingUi('invalid');
      showUnavailable(false, '配对已失效。扩展会用上次缓存的规则把已知受限站点留在离线提示页，直到重新配对通过签名校验；请在桌面端重新生成配对码并重新配对。');
    } else if (error && error.code === 'BAD_RESPONSE') {
      setPairingUi('offline', '本机接口的响应没有通过校验，可能被其他程序占用；请确认 18731 端口上运行的是锚点。');
      statusEl.classList.add('offline');
      statusText.textContent = '本机接口响应校验失败';
      hint.textContent = '可能被其他程序占用。请关闭占用 127.0.0.1:18731 的程序并重启锚点。';
      clearStats();
    } else {
      setPairingUi('offline');
      statusEl.classList.add('offline');
      statusText.textContent = '未连接到锚点主程序';
      hint.textContent = '请确认系统托盘里的锚点正在运行。主程序未运行时，已启用的网站规则会暂时显示为拦截提示页。';
      clearStats();
    }
  }
}

async function loadTrackingSetting() {
  try {
    const stored = await chrome.storage.local.get(['anchorTrackUntracked']);
    trackCheckbox.checked = stored.anchorTrackUntracked === true;
  } catch (_) {
    trackCheckbox.checked = false;
  }
  trackHint.textContent = trackCheckbox.checked ? TRACK_ON_HINT : TRACK_OFF_HINT;
}

trackCheckbox.addEventListener('change', async () => {
  const want = trackCheckbox.checked;
  try {
    await chrome.storage.local.set({ anchorTrackUntracked: want });
    trackHint.textContent = want ? TRACK_ON_HINT : TRACK_OFF_HINT;
  } catch (_) {
    trackCheckbox.checked = !want;
    trackHint.textContent = '保存设置失败，请再试一次。';
  }
});

$id('refreshBtn').addEventListener('click', () => {
  $id('statusText').textContent = '正在连接本机锚点…';
  load();
});
$id('repairBtn').addEventListener('click', showPairForm);
$id('pairBtn').addEventListener('click', pair);
$id('pairCode').addEventListener('keydown', (event) => {
  if (event.key === 'Enter') pair();
});
load();
loadTrackingSetting();
