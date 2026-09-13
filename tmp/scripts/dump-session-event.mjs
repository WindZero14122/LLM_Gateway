// 抽取某个 seq 的完整事件并输出结构/指定路径，用于取证（例如 request/header 里到底带了什么）。
// 用法: node tmp/scripts/dump-session-event.mjs <sessionFile> <seq>
import { readFileSync } from 'node:fs';
import { zstdDecompressSync } from 'node:zlib';

const MAGIC = Buffer.from([0x28, 0xb5, 0x2f, 0xfd]);
const [file, seqArg] = process.argv.slice(2);
const want = Number(seqArg);
const buf = readFileSync(file);
const idx = [];
let i = buf.indexOf(MAGIC, 0);
while (i !== -1) { idx.push(i); i = buf.indexOf(MAGIC, i + 4); }
let found = null;
for (let k = 0; k < idx.length && !found; k++) {
  const end = k + 1 < idx.length ? idx[k + 1] : buf.length;
  let text; try { text = zstdDecompressSync(buf.subarray(idx[k], end)).toString('utf8'); } catch { continue; }
  for (const line of text.split('\n')) {
    if (!line.startsWith('{')) continue;
    let ev; try { ev = JSON.parse(line); } catch { continue; }
    if (ev.seq === want) { found = ev; break; }
  }
}
if (!found) { console.log('seq not found'); process.exit(1); }
console.log('type=' + found.type, 'time=' + new Date(found.time).toISOString());
const data = found.data ?? {};
console.log('data keys: ' + Object.keys(data).join(', '));
const header = data.header;
if (header) {
  console.log('header keys: ' + Object.keys(header).join(', '));
  console.log('config: ' + JSON.stringify(header.config));
  for (const key of ['tools', 'toolChoice', 'responseFormat', 'extra', 'adapterDefaults', 'providerOptions', 'reasoning']) {
    if (key in header) console.log(`${key}: ` + JSON.stringify(header[key]).slice(0, 1500));
  }
  console.log('other header fields: ' + JSON.stringify(Object.fromEntries(Object.entries(header).filter(([k]) => !['config', 'system', 'messages', 'tools', 'toolChoice', 'responseFormat', 'extra', 'adapterDefaults', 'providerOptions', 'reasoning'].includes(k)))).slice(0, 1500));
}
console.log('raw data (excluding system/messages): ' + JSON.stringify(Object.fromEntries(Object.entries(data).filter(([k]) => k !== 'header')), (k, v) => (k === 'system' || k === 'messages' ? '<omitted>' : v), 1).slice(0, 2000));
