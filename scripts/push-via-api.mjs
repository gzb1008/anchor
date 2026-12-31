// Push the current HEAD to GitHub when a normal `git push` cannot authenticate on this machine.
// Uses the GitHub Git Data API and creates a commit with the exact same tree/parent/author/message as local HEAD,
// so the remote commit SHA equals local HEAD (verified before moving main). Requires `gh auth token`.
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';

const R = process.cwd();
const token = execFileSync('gh', ['auth', 'token'], { encoding: 'utf8' }).trim();
const B = 'https://api.github.com/repos/gzb1008/anchor';
const git = (a) => execFileSync('git', a, { cwd: R, encoding: 'utf8', maxBuffer: 134217728 });
const gitB = (a) => execFileSync('git', a, { cwd: R, maxBuffer: 134217728 });
const sleep = (ms) => new Promise(r => setTimeout(r, ms));

async function api(m, p, b) {
  let err = '';
  for (let i = 1; i <= 8; i++) {
    const r = await fetch(B + p, {
      method: m,
      headers: {
        Authorization: `Bearer ${token}`, Accept: 'application/vnd.github+json',
        'X-GitHub-Api-Version': '2022-11-28', 'User-Agent': 'anchor-push',
        ...(b ? { 'Content-Type': 'application/json' } : {}),
      },
      body: b ? JSON.stringify(b) : undefined,
    });
    const t = await r.text();
    if (r.ok) return t ? JSON.parse(t) : {};
    err = `${m} ${p}: HTTP ${r.status} ${t.slice(0, 200)}`;
    if (!(r.status >= 500 || r.status === 429 || (r.status === 403 && /rate limit/i.test(t))) || i === 8) break;
    await sleep(Math.min(15000, 1000 * 2 ** (i - 1)));
  }
  throw new Error(err);
}

const head = git(['rev-parse', 'HEAD']).trim();
const parent = git(['rev-parse', 'HEAD~1']).trim();
const remote = (await api('GET', '/git/ref/heads/main')).object.sha;
if (remote !== parent) throw new Error(`remote ${remote} != local parent ${parent}; fetch/rebase first`);
const changed = git(['diff', '--name-only', '-z', parent, head]).split('\0').filter(Boolean);
console.log('changed', changed.length, 'head', head.slice(0, 12));
const rt = await api('GET', `/git/trees/${remote}?recursive=1`);
if (rt.truncated) throw new Error('truncated remote tree');
const map = new Map(rt.tree.map(e => [e.path, { ...e }]));
const local = new Map();
for (const rec of gitB(['ls-tree', '-r', '-z', head]).toString('utf8').split('\0')) {
  const m = rec.match(/^(\d+) (\w+) ([0-9a-f]{40,64})\t(.+)$/s);
  if (m) local.set(m[4], { mode: m[1], sha: m[3] });
}

const dirs = new Set(['']);
for (const p of changed) {
  const l = local.get(p);
  if (!l) throw new Error('add/delete of paths is not handled by this helper: ' + p);
  const blob = fs.readFileSync(p);
  const sha = (await api('POST', '/git/blobs', { content: blob.toString('base64'), encoding: 'base64' })).sha;
  map.set(p, { path: p, mode: l.mode, type: 'blob', sha });
  console.log('blob', p, '->', sha.slice(0, 10));
  const parts = p.split('/');
  for (let i = 1; i < parts.length; i++) dirs.add(parts.slice(0, i).join('/'));
  await sleep(80);
}

const depth = (d) => d === '' ? 0 : d.split('/').length;
let rootTree = '';
for (const dir of [...dirs].sort((a, b) => depth(b) - depth(a))) {
  const entries = [];
  for (const e of map.values()) {
    if (e.type !== 'blob' && e.type !== 'tree') continue;
    const pd = e.path.includes('/') ? e.path.slice(0, e.path.lastIndexOf('/')) : '';
    if (pd === dir) entries.push({ path: e.path.slice(e.path.lastIndexOf('/') + 1), mode: e.mode, type: e.type, sha: e.sha });
  }
  if (!entries.length) continue;
  const out = await api('POST', '/git/trees', { tree: entries });
  console.log('tree', dir || '.', '->', out.sha.slice(0, 12));
  if (dir === '') rootTree = out.sha;
  else map.set(dir, { path: dir, mode: '040000', type: 'tree', sha: out.sha });
}
if (rootTree !== git(['rev-parse', 'HEAD^{tree}']).trim()) throw new Error('root tree mismatch');

const raw = gitB(['cat-file', 'commit', head]).toString('utf8');
const cut = raw.indexOf('\n\n');
const message = raw.slice(cut + 2);
const al = raw.slice(0, cut).split('\n').find(l => l.startsWith('author '))
  .match(/^author (.+) <([^>]+)> (\d+) ([+-]\d{4})$/);
const cl = raw.slice(0, cut).split('\n').find(l => l.startsWith('committer '))
  .match(/^committer (.+) <([^>]+)> (\d+) ([+-]\d{4})$/);
const iso = (ts, tz) => {
  const s = tz[0] === '-' ? -1 : 1;
  const m = s * (parseInt(tz.slice(1, 3), 10) * 60 + parseInt(tz.slice(3, 5), 10));
  return new Date((Number(ts) + m * 60) * 1000).toISOString().replace(/\.\d{3}Z$/, '') + tz[0] + tz.slice(1, 3) + ':' + tz.slice(3, 5);
};
const person = { name: al[1], email: al[2], date: iso(al[3], al[4]) };
const committer = { name: cl[1], email: cl[2], date: iso(cl[3], cl[4]) };
const c = await api('POST', '/git/commits', { message, tree: rootTree, parents: [parent], author: person, committer });
console.log('commit', c.sha, 'match', c.sha === head);
if (c.sha !== head) throw new Error('commit mismatch; remote main not moved');
const u = await api('PATCH', '/git/refs/heads/main', { sha: c.sha, force: true });
console.log('main ->', u.object?.sha);
