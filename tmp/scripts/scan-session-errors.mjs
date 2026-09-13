// 扫描 DSH 会话日志，定位通过网关调用 DeepSeek 官方源被拒（422/能力不匹配）的证据。
// 用法: node tmp/scripts/scan-session-errors.mjs <关键字...>
import { readFileSync, readdirSync, statSync } from 'node:fs';
import { zstdDecompressSync } from 'node:zlib';
import { join } from 'node:path';

const MAGIC = Buffer.from([0x28, 0xb5, 0x2f, 0xfd]);
const root = join(process.env.USERPROFILE, '.dsh', 'sessions');
const keywords = process.argv.slice(2);
if (keywords.length === 0) keywords.push('capability', 'DeepSeek-V4.1-Flash');

function frames(buf) {
  const idx = [];
  let i = buf.indexOf(MAGIC, 0);
  while (i !== -1) { idx.push(i); i = buf.indexOf(MAGIC, i + 4); }
  const out = [];
  for (let k = 0; k < idx.length; k++) {
    const end = k + 1 < idx.length ? idx[k + 1] : buf.length;
    try { out.push(zstdDecompressSync(buf.subarray(idx[k], end)).toString('utf8')); } catch { /* skip */ }
  }
  return out.join('');
}

const hits = [];
for (const group of readdirSync(root)) {
  const gp = join(root, group);
  if (!statSync(gp).isDirectory()) continue;
  for (const sess of readdirSync(gp)) {
    const f = join(gp, sess, 'session.jsonl.zstd');
    let st; try { st = statSync(f); } catch { continue; }
    if (Date.now() - st.mtimeMs > 6 * 24 * 3600 * 1000) continue;
    let text; try { text = frames(readFileSync(f)); } catch { continue; }
    for (const kw of keywords) {
      let n = 0, pos = 0;
      while ((pos = text.indexOf(kw, pos)) !== -1) { n++; pos += kw.length; }
      if (n > 0) hits.push({ group, sess, kw, n, mtime: st.mtime.toISOString(), bytes: st.size, text });
    }
  }
}
for (const h of hits) {
  console.log(`\n=== ${h.group}/${h.sess} [${h.kw} x${h.n}] mtime=${h.mtime} size=${h.bytes}`);
  for (const kw of keywords.filter((k) => k === h.kw)) {
    let pos = 0, shown = 0;
    while ((pos = h.text.indexOf(kw, pos)) !== -1 && shown < 3) {
      console.log('  ...' + h.text.slice(Math.max(0, pos - 260), pos + 200).replace(/\s+/g, ' ') + '...');
      pos += kw.length; shown++;
    }
  }
}
console.log(`\ntotal hit sessions: ${new Set(hits.map((h) => h.group + '/' + h.sess)).size}`);
