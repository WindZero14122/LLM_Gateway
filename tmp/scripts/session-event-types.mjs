// 统计会话日志中的事件类型分布（可选：只看时间窗内）。
// 用法: node tmp/scripts/session-event-types.mjs <sessionFile> [fromIso] [toIso]
import { readFileSync } from 'node:fs';
import { zstdDecompressSync } from 'node:zlib';

const MAGIC = Buffer.from([0x28, 0xb5, 0x2f, 0xfd]);
const [file, fromIso, toIso] = process.argv.slice(2);
const from = fromIso ? Date.parse(fromIso) : 0;
const to = toIso ? Date.parse(toIso) : Infinity;
const buf = readFileSync(file);
const idx = [];
let i = buf.indexOf(MAGIC, 0);
while (i !== -1) { idx.push(i); i = buf.indexOf(MAGIC, i + 4); }
const counts = new Map();
for (let k = 0; k < idx.length; k++) {
  const end = k + 1 < idx.length ? idx[k + 1] : buf.length;
  let text; try { text = zstdDecompressSync(buf.subarray(idx[k], end)).toString('utf8'); } catch { continue; }
  for (const line of text.split('\n')) {
    if (!line.startsWith('{')) continue;
    let ev; try { ev = JSON.parse(line); } catch { continue; }
    const t = ev.time ?? 0;
    if (t < from || t > to) continue;
    counts.set(ev.type, (counts.get(ev.type) ?? 0) + 1);
  }
}
for (const [type, n] of [...counts].sort((a, b) => b[1] - a[1])) console.log(`${String(n).padStart(8)}  ${type}`);
