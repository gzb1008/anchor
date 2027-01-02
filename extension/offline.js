const API = 'http://127.0.0.1:18731';
const FETCH_TIMEOUT_MS = 4000;
const PAIRING_ID_KEY = 'anchorClientId';
const PAIRING_SECRET_KEY = 'anchorClientSecret';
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

async function canReconnect() {
  const healthResult = await fetchTextWithTimeout(API + '/api/health', { cache: 'no-store' });
  if (!healthResult.response.ok) return false;
  const health = JSON.parse(healthResult.text);
  if (!health.ok) return false;
  let pairing = null;
  try {
    const stored = await chrome.storage.local.get([PAIRING_ID_KEY, PAIRING_SECRET_KEY, 'anchorInstallId']);
    const id = stored[PAIRING_ID_KEY];
    const secret = stored[PAIRING_SECRET_KEY];
    const installId = typeof stored.anchorInstallId === 'string' ? stored.anchorInstallId : '';
    if (typeof id === 'string' && id.length >= 8 && typeof secret === 'string' && secret.length >= 32) {
      pairing = { clientId: id, secret, installId };
    }
  } catch (_) {}
  if (!pairing) return false;

  // A public health response is not enough: a port squatter or a revoked pairing can answer it.
  // Only a correctly signed /api/rules request with a valid response MAC proves we can return.
  const timestamp = String(Date.now());
  const nonce = AnchorAuth.randomToken(16);
  const signature = await AnchorAuth.signRequest(pairing.secret, 'GET', '/api/rules', '', timestamp, nonce);
  const { response, text } = await fetchTextWithTimeout(API + '/api/rules', {
    cache: 'no-store',
    headers: {
      'X-Anchor-Client-Id': pairing.clientId,
      'X-Anchor-Timestamp': timestamp,
      'X-Anchor-Nonce': nonce,
      'X-Anchor-Signature': signature,
      ...(pairing.installId ? { 'X-Anchor-Install-Id': pairing.installId } : {}),
    },
  });
  if (response.status === 401) return false;
  if (!response.ok) return false;
  const responseSignature = response.headers.get('X-Anchor-Response-Signature');
  return Boolean(responseSignature)
    && AnchorAuth.verifyResponse(pairing.secret, nonce, response.status, text, responseSignature);
}

async function check() {
  if (checking || recovered) return;
  checking = true;
  try {
    if (!(await canReconnect())) throw new Error('not ready');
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

retryLink.addEventListener('click', (event) => {
  event.preventDefault();
  hostEl.textContent = '正在检查锚点与配对…';
  check().then(() => {
    if (!recovered) hostEl.textContent = '「' + name + '」' + (host ? '（' + host + '）' : '');
  });
});

check();
setInterval(check, 3000);
