// 从 DSH 会话日志中按时间窗/关键字抽取事件，用于把网关 422 拒绝对应到具体请求。
// 用法: node tmp/scripts/dump-session-window.mjs <sessionFile> <fromIso> <toIso> [maxLen] [typeFilter]
import { readFileSync } from 'node:fs';
import { zstdDecompressSync } from 'node:zlib';

const MAGIC = Buffer.from([0x28, 0xb5, 0x2f, 0xfd]);
const [file, fromIso, toIso, maxLenArg, typeFilter] = process.argv.slice(2);
const maxLen = Number(maxLenArg || 400);
const from = Date.parse(fromIso);
const to = Date.parse(toIso);

const buf = readFileSync(file);
const idx = [];
let i = buf.indexOf(MAGIC, 0);
while (i !== -1) { idx.push(i); i = buf.indexOf(MAGIC, i + 4); }
let text = '';
for (let k = 0; k < idx.length; k++) {
  const end = k + 1 < idx.length ? idx[k + 1] : buf.length;
  try { text += zstdDecompressSync(buf.subarray(idx[k], end)).toString('utf8'); } catch { /* skip */ }
}

let n = 0;
for (const line of text.split('\n')) {
  if (!line.startsWith('{')) continue;
  let ev; try { ev = JSON.parse(line); } catch { continue; }
  const t = ev.time ?? 0;
  if (t < from || t > to) continue;
  if (typeFilter && !ev.type.includes(typeFilter)) continue;
  n++;
  console.log(`${new Date(t).toISOString()} #${ev.seq} ${ev.type} ${JSON.stringify(ev.data).slice(0, maxLen)}`);
}
console.log(`\nmatched ${n}`);
