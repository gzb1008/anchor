const API = 'http://127.0.0.1:18731';
const PAIRING_ID_KEY = 'anchorClientId';
const PAIRING_SECRET_KEY = 'anchorClientSecret';
const INSTALL_ID_KEY = 'anchorInstallId';
const FETCH_TIMEOUT_MS = 4000;
const trackCheckbox = document.getElementById('trackUntracked');
const trackHint = document.getElementById('trackHint');
const TRACK_OFF_HINT = '默认关闭：只上报已启用网站规则匹配到的网站，以及已归入分类总限额或夜间范围的已知站点。开启后，没有启用规则的网站也会计入今日用量（只保存在本机）；已启用的规则和拦截不受影响。';
const TRACK_ON_HINT = '已开启：没有启用规则的网站也会计入今日用量（只保存在本机）；已启用的网站规则和拦截不受影响。若未设限网站归在设有总限额的分类里，分类额度用完时也会按分类规则拦截。';
let pairingBusy = false;
let loadSeq = 0;

function $id(id) { return document.getElementById(id); }

function parsePairingInvite(raw) {
  const match = /^ANCHORPAIR1\.([A-Za-z0-9_-]{8,64})\.([A-Za-z0-9_=-]{32,128})$/.exec(String(raw || '').trim());
  return match ? { clientId: match[1], secret: match[2] } : null;
}

function pairingError(message, code) {
  const error = new Error(message);
  error.code = code;
  return error;
}

async function fetchTextWithTimeout(url, options = {}) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), FETCH_TIMEOUT_MS);
  try {
    const response = await fetch(url, { ...options, signal: controller.signal });
    const text = await response.text();
    return { response, text };
  } finally {
    clearTimeout(timer);
  }
}

async function loadStoredPairing() {
  try {
    const stored = await chrome.storage.local.get([PAIRING_ID_KEY, PAIRING_SECRET_KEY, INSTALL_ID_KEY]);
    const id = stored[PAIRING_ID_KEY];
    const secret = stored[PAIRING_SECRET_KEY];
    let installId = stored[INSTALL_ID_KEY];
    if (typeof id === 'string' && id.length >= 8 && typeof secret === 'string' && secret.length >= 32) {
      if (typeof installId !== 'string' || installId.length < 8) {
        installId = AnchorAuth.randomToken(16);
        try { await chrome.storage.local.set({ [INSTALL_ID_KEY]: installId }); }
        catch (_) { installId = ''; }
      }
      return { clientId: id, secret, installId };
    }
  } catch (_) {}
  return null;
}

async function signedRulesRequest(pairing, includeInstallId = true) {
  const path = '/api/rules';
  const timestamp = String(Date.now());
  const nonce = AnchorAuth.randomToken(16);
  const signature = await AnchorAuth.signRequest(pairing.secret, 'GET', path, '', timestamp, nonce);
  const { response, text } = await fetchTextWithTimeout(API + path, {
    cache: 'no-store',
    headers: {
      'X-Anchor-Client-Id': pairing.clientId,
      'X-Anchor-Timestamp': timestamp,
      'X-Anchor-Nonce': nonce,
      'X-Anchor-Signature': signature,
      ...(includeInstallId && pairing.installId ? { 'X-Anchor-Install-Id': pairing.installId } : {}),
    },
  });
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
  const inviteInput = $id('pairInvite');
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
    pairHint.textContent = hint || '请到桌面端「设置 → 本机接口与浏览器配对」重新生成配对串，再点「重新配对」。';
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
    pairHint.textContent = hint || '打开桌面端「设置 → 本机接口与浏览器配对」，点「生成配对串」后复制，在这里粘贴导入。首次认证成功后绑定当前浏览器配置；换浏览器请重新生成。';
    form.hidden = false;
    repair.hidden = true;
    if (inviteInput) inviteInput.disabled = false;
  }
}

function showPairForm() {
  $id('pairForm').hidden = false;
  $id('repairBtn').hidden = true;
  $id('pairError').textContent = '';
  $id('pairInvite').focus();
}

async function pair() {
  if (pairingBusy) return;
  const inviteInput = $id('pairInvite');
  const pairButton = $id('pairBtn');
  const pairError = $id('pairError');
  const parsed = parsePairingInvite(inviteInput.value);
  pairError.textContent = '';
  if (!parsed) {
    pairError.textContent = '请粘贴桌面端生成的完整配对串（以 ANCHORPAIR1. 开头）。';
    inviteInput.focus();
    return;
  }
  pairingBusy = true;
  pairButton.disabled = true;
  inviteInput.disabled = true;
  try {
    const existing = await loadStoredPairing();
    if (existing && existing.clientId !== parsed.clientId && typeof window !== 'undefined'
        && typeof window.confirm === 'function'
        && !window.confirm('当前已经保存了一个浏览器配对。导入新配对串会替换它，确定继续吗？')) {
      return;
    }
    const samePairing = Boolean(existing && existing.clientId === parsed.clientId && existing.secret === parsed.secret);
    const installId = existing && existing.installId ? existing.installId : AnchorAuth.randomToken(16);
    const candidate = { clientId: parsed.clientId, secret: parsed.secret, installId };
    try {
      // Verify with the candidate secret in memory before touching storage. For a new pairing
      // string, do not send the install id yet: the actual /api/rules load after saving binds it.
      await signedRulesRequest(candidate, samePairing);
    } catch (error) {
      if (error && error.code === 'PAIRING_REQUIRED') {
        pairError.textContent = '配对串无效、已过期或已被其他浏览器使用；原来的配对没有改动。请在桌面端重新生成配对串。';
      } else if (error && error.code === 'BAD_RESPONSE') {
        pairError.textContent = '本机接口响应校验失败，可能被其他程序占用；原来的配对没有改动。';
      } else {
        pairError.textContent = '无法连接锚点主程序，配对尚未保存；请确认它正在运行后重试。';
      }
      return;
    }
    // The pairing string is generated by the desktop app and imported locally. No part of the
    // long-term secret is ever sent to 127.0.0.1:18731 during pairing, so a port squatter cannot
    // learn it and sign responses. The next signed /api/rules request proves the peer has it.
    await chrome.storage.local.set({
      [PAIRING_ID_KEY]: parsed.clientId, [PAIRING_SECRET_KEY]: parsed.secret, [INSTALL_ID_KEY]: installId,
    });
    inviteInput.value = '';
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
    pairError.textContent = '保存配对串失败，请检查浏览器的扩展存储权限后重试。';
  } finally {
    pairingBusy = false;
    pairButton.disabled = false;
    inviteInput.disabled = false;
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
  const seq = ++loadSeq;
  const stale = () => seq !== loadSeq;
  const statusEl = $id('status');
  const statusText = $id('statusText');
  const hint = $id('hint');
  const tickets = $id('tickets');
  const rules = $id('rules');
  const night = $id('night');
  statusEl.classList.remove('offline', 'warn');
  let health = null;
  try {
    const healthResult = await fetchTextWithTimeout(API + '/api/health', { cache: 'no-store' });
    if (healthResult.response.ok) health = JSON.parse(healthResult.text);
  } catch (_) {}
  if (stale()) return;
  const pairing = await loadStoredPairing();
  if (stale()) return;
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
      hint.textContent = '请确认系统托盘里的锚点正在运行，再生成配对串。';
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
    if (stale()) return;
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
    if (stale()) return;
    if (error && error.code === 'PAIRING_REQUIRED') {
      setPairingUi('invalid');
      showUnavailable(false, '配对已失效。扩展会用上次缓存的规则把已知受限站点留在离线提示页，直到重新配对通过签名校验；请在桌面端重新生成配对串并导入。');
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

async function loadIncognitoHint() {
  const hint = $id('incognitoHint');
  if (!hint) return;
  let allowed = null;
  try {
    if (chrome.extension && typeof chrome.extension.isAllowedIncognitoAccess === 'function') {
      allowed = await chrome.extension.isAllowedIncognitoAccess();
    }
  } catch (_) {}
  if (allowed === false) {
    hint.hidden = false;
    hint.textContent = '无痕 / InPrivate 窗口目前未允许扩展运行，这些窗口里的网站不会被计时或拦截。要开启：扩展管理页 → 本扩展详情 → 打开「允许在无痕模式下运行」，然后重新加载扩展。';
  } else if (allowed === true) {
    hint.hidden = false;
    hint.textContent = '无痕 / InPrivate 窗口已允许扩展运行。';
  } else {
    hint.hidden = true;
  }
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
$id('pairInvite').addEventListener('keydown', (event) => {
  if (event.key === 'Enter' && !event.shiftKey) {
    event.preventDefault();
    pair();
  }
});
load();
loadTrackingSetting();
loadIncognitoHint();
