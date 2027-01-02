// Shared request/response signing for the Anchor browser extension. This file is loaded by the
// MV3 service worker (importScripts) and by the popup (<script>). The long-term secret never
// leaves chrome.storage.local; each request carries a fresh nonce and an HMAC signature.
(function (root) {
  'use strict';
  const encoder = new TextEncoder();

  function base64Url(bytes) {
    let binary = '';
    for (let i = 0; i < bytes.length; i++) binary += String.fromCharCode(bytes[i]);
    return btoa(binary).replace(/=+$/g, '').replace(/\+/g, '-').replace(/\//g, '_');
  }

  function randomToken(byteCount) {
    const bytes = new Uint8Array(byteCount);
    crypto.getRandomValues(bytes);
    return base64Url(bytes);
  }

  async function sha256Base64Url(bytes) {
    const digest = await crypto.subtle.digest('SHA-256', bytes);
    return base64Url(new Uint8Array(digest));
  }

  async function hmac(secret, message) {
    const key = await crypto.subtle.importKey(
      'raw', encoder.encode(secret), { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
    const signature = await crypto.subtle.sign('HMAC', key, encoder.encode(message));
    return base64Url(new Uint8Array(signature));
  }

  function constantTimeEqual(a, b) {
    if (typeof a !== 'string' || typeof b !== 'string' || a.length !== b.length) return false;
    let diff = 0;
    for (let i = 0; i < a.length; i++) diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
    return diff === 0;
  }

  async function signRequest(secret, method, path, body, timestamp, nonce) {
    const bodyHash = await sha256Base64Url(encoder.encode(body || ''));
    const canonical = [String(method || 'GET').toUpperCase(), path, String(timestamp), nonce, bodyHash].join('\n');
    return hmac(secret, canonical);
  }

  async function verifyResponse(secret, requestNonce, status, text, signature) {
    const bodyHash = await sha256Base64Url(encoder.encode(text || ''));
    const canonical = ['response', requestNonce, String(status), bodyHash].join('\n');
    return constantTimeEqual(await hmac(secret, canonical), signature);
  }

  async function verifyPairingResponse(secret, status, text, signature) {
    const bodyHash = await sha256Base64Url(encoder.encode(text || ''));
    const canonical = ['pair', String(status), bodyHash].join('\n');
    return constantTimeEqual(await hmac(secret, canonical), signature);
  }

  root.AnchorAuth = {
    randomToken,
    signRequest,
    verifyResponse,
    verifyPairingResponse,
  };
})(globalThis);
