// Tiny loopback OpenAI-compatible endpoint used only by scripts/e2e-local.ps1.
// Usage: node scripts/mock-openai.mjs [port]
// It never contacts the network. The judge always offers one minute; a review request gets a
// fixed, schema-valid review with no suggestions.
import http from 'node:http';

const port = Number(process.argv[2] || 18999);
let requests = 0;

function reply(content, model) {
  return JSON.stringify({
    id: 'chatcmpl-anchor-mock',
    object: 'chat.completion',
    created: Math.floor(Date.now() / 1000),
    model,
    choices: [{ index: 0, message: { role: 'assistant', content }, finish_reason: 'stop' }],
    usage: { prompt_tokens: 1, completion_tokens: 1, total_tokens: 2 },
  });
}

function contentFor(body) {
  const messages = Array.isArray(body.messages) ? body.messages : [];
  const system = messages.filter((m) => m && m.role === 'system').map((m) => String(m.content || '')).join('\n');
  if (system.includes('连接测试')) return '正常';
  if (system.includes('复盘助理') || system.includes('review_kind')) {
    return JSON.stringify({
      summary: '这是本地模拟复盘：本周记录完整，前台时间主要花在课程与游戏上。',
      highlights: ['按计划完成了学习任务。', '有记录的日期保持稳定。'],
      improvements: ['夜间仍出现一次游戏启动，可以提前收尾。'],
      unlock_reasons: '模拟数据：有一次夜间解锁用于查资料。',
      suggestions: [],
    });
  }
  return JSON.stringify({ approved: true, minutes: 1, comment: '模拟接口同意，给 1 分钟。' });
}

const server = http.createServer((req, res) => {
  if (req.method !== 'POST') {
    res.writeHead(405, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ error: 'POST only' }));
    return;
  }
  const chunks = [];
  req.on('data', (chunk) => chunks.push(chunk));
  req.on('end', () => {
    requests++;
    let body = {};
    try { body = JSON.parse(Buffer.concat(chunks).toString('utf8') || '{}'); } catch (_) {}
    const model = typeof body.model === 'string' ? body.model : 'mock-model';
    const payload = reply(contentFor(body), model);
    res.writeHead(200, { 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(payload) });
    res.end(payload);
    console.log(`request ${requests}: model=${model}`);
  });
});

server.listen(port, '127.0.0.1', () => {
  console.log(`READY ${port}`);
});
