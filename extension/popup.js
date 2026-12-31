const API = 'http://127.0.0.1:18731';
const trackCheckbox = document.getElementById('trackUntracked');
const trackHint = document.getElementById('trackHint');
const TRACK_OFF_HINT = '默认关闭：只统计已启用网站规则匹配到的网站。开启后，没有启用规则的网站也会计入今日用量（只保存在本机）；已启用的规则和拦截不受影响。';
const TRACK_ON_HINT = '已开启：没有启用规则的网站也会计入今日用量（只保存在本机）；已启用的网站规则和拦截不受影响。若未设限网站归在设有总限额的分类里，分类额度用完时也会按分类规则拦截。';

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

async function load() {
  const statusEl = document.getElementById('status');
  const statusText = document.getElementById('statusText');
  const hint = document.getElementById('hint');
  const tickets = document.getElementById('tickets');
  const rules = document.getElementById('rules');
  const night = document.getElementById('night');
  try {
    const [healthResponse, rulesResponse] = await Promise.all([
      fetch(API + '/api/health', { cache: 'no-store' }),
      fetch(API + '/api/rules', { cache: 'no-store' }),
    ]);
    if (!healthResponse.ok || !rulesResponse.ok) throw new Error('bad response');
    const health = await healthResponse.json();
    const ruleData = await rulesResponse.json();
    statusEl.classList.remove('offline');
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
  } catch (_) {
    statusEl.classList.add('offline');
    statusText.textContent = '未连接到锚点主程序';
    hint.textContent = '请确认系统托盘里的锚点正在运行。主程序未运行时，已启用的网站规则会暂时显示为拦截提示页。';
    tickets.textContent = '—';
    rules.textContent = '—';
    night.textContent = '—';
  }
}

document.getElementById('refreshBtn').addEventListener('click', () => {
  document.getElementById('statusText').textContent = '正在连接本机锚点…';
  load();
});
load();
loadTrackingSetting();
