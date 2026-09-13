// 在解压后的 DSH 会话文本中统计关键字并打印首处上下文。
// 用法: node tmp/scripts/probe-session-content.mjs <sessionFile> [kw...]
import { readFileSync } from 'node:fs';
import { zstdDecompressSync } from 'node:zlib';

const MAGIC = Buffer.from([0x28, 0xb5, 0x2f, 0xfd]);
const [file, ...kws] = process.argv.slice(2);
const buf = readFileSync(file);
const idx = [];
let i = buf.indexOf(MAGIC, 0);
while (i !== -1) { idx.push(i); i = buf.indexOf(MAGIC, i + 4); }
let text = '';
for (let k = 0; k < idx.length; k++) {
  const end = k + 1 < idx.length ? idx[k + 1] : buf.length;
  try { text += zstdDecompressSync(buf.subarray(idx[k], end)).toString('utf8'); } catch { /* skip */ }
}
console.log(`frames=${idx.length} chars=${text.length}`);
for (const kw of kws) {
  let n = 0, p = 0; const first = [];
  while ((p = text.indexOf(kw, p)) !== -1) { n++; if (first.length < 3) first.push(p); p += kw.length; }
  console.log(`\n${kw} => ${n}`);
  for (const pos of first) console.log('   ' + text.slice(Math.max(0, pos - 250), pos + 180).replace(/\s+/g, ' '));
}
