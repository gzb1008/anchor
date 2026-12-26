const API = 'http://127.0.0.1:18731';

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
