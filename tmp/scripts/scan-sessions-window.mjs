// 跨会话按时间窗检索事件（只扫描最近修改的会话文件）。
// 用法: node tmp/scripts/scan-sessions-window.mjs <fromIso> <toIso> [maxLen] [typeFilter] [hoursBack]
import { readFileSync, readdirSync, statSync } from 'node:fs';
import { zstdDecompressSync } from 'node:zlib';
import { join } from 'node:path';

const MAGIC = Buffer.from([0x28, 0xb5, 0x2f, 0xfd]);
const [fromIso, toIso, maxLenArg, typeFilter, hoursArg] = process.argv.slice(2);
const maxLen = Number(maxLenArg || 320);
const hours = Number(hoursArg || 48);
const from = Date.parse(fromIso);
const to = Date.parse(toIso);
const root = join(process.env.USERPROFILE, '.dsh', 'sessions');

let total = 0;
for (const group of readdirSync(root)) {
  const gp = join(root, group);
  let gs; try { gs = statSync(gp); } catch { continue; }
  if (!gs.isDirectory()) continue;
  for (const sess of readdirSync(gp)) {
    const f = join(gp, sess, 'session.jsonl.zstd');
    let st; try { st = statSync(f); } catch { continue; }
    if (Date.now() - st.mtimeMs > hours * 3600 * 1000) continue;
    const buf = readFileSync(f);
    const idx = [];
    let i = buf.indexOf(MAGIC, 0);
    while (i !== -1) { idx.push(i); i = buf.indexOf(MAGIC, i + 4); }
    for (let k = 0; k < idx.length; k++) {
      const end = k + 1 < idx.length ? idx[k + 1] : buf.length;
      let text; try { text = zstdDecompressSync(buf.subarray(idx[k], end)).toString('utf8'); } catch { continue; }
      for (const line of text.split('\n')) {
        if (!line.startsWith('{')) continue;
        let ev; try { ev = JSON.parse(line); } catch { continue; }
        const t = ev.time ?? 0;
        if (t < from || t > to) continue;
        if (typeFilter && !ev.type.includes(typeFilter)) continue;
        total++;
        console.log(`[${group}/${sess.slice(0, 22)}] ${new Date(t).toISOString()} #${ev.seq} ${ev.type} ${JSON.stringify(ev.data).slice(0, maxLen)}`);
      }
    }
  }
}
console.log(`\nmatched ${total}`);
