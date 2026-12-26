const API = 'http://127.0.0.1:18731';
const params = new URLSearchParams(location.search);
const returnUrl = params.get('return') || '';
const name = params.get('name') || params.get('host') || '这个网站';
const host = params.get('host') || '';
const safeReturn = /^https?:\/\//i.test(returnUrl) ? returnUrl : '';

const hostEl = document.getElementById('hostName');
const retryLink = document.getElementById('retryLink');
let checking = false;
let recovered = false;

hostEl.textContent = '「' + name + '」' + (host ? '（' + host + '）' : '');
if (safeReturn) retryLink.href = safeReturn;
else retryLink.hidden = true;

async function check() {
  if (checking || recovered) return;
  checking = true;
  try {
    const response = await fetch(API + '/api/health', { cache: 'no-store' });
    if (!response.ok) throw new Error('bad status');
    const health = await response.json();
    if (!health.ok) throw new Error('not ready');
    recovered = true;
    hostEl.textContent = '「' + name + '」已重新连接锚点，正在返回…';
    if (safeReturn) location.replace(safeReturn);
  } catch (_) {
    // Still offline; the next poll or the retry button will try again.
  } finally {
    checking = false;
  }
}

document.getElementById('checkBtn').addEventListener('click', () => {
  hostEl.textContent = '正在检查锚点主程序…';
  check().then(() => {
    if (!recovered) hostEl.textContent = '「' + name + '」' + (host ? '（' + host + '）' : '');
  });
});

check();
setInterval(check, 3000);
