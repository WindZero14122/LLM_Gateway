// 忠实回放：从 DSH 会话日志重建「adapter 会发出的 wire messages」，再打真实 DeepSeek 上游，
// 用于复现 `reasoning_content must be passed back` 400 并二分定位肇事消息。
// 用法: node tmp/scripts/replay-dsh-request.mjs <sessionFile> <upToSeq> [keepTailN]
import { readFileSync } from 'node:fs';
import { zstdDecompressSync } from 'node:zlib';

const MAGIC = Buffer.from([0x28, 0xb5, 0x2f, 0xfd]);
const [file, seqArg, tailArg] = process.argv.slice(2);
const upTo = Number(seqArg);
const keepTail = tailArg ? Number(tailArg) : 0; // 0 = 全部
const key = process.env.DSH_PROBE_KEY;
const base = (process.env.DSH_PROBE_BASE || '').replace(/\/$/, '');
if (!key || !base) { console.error('missing env (use with-provider-key.ps1)'); process.exit(1); }

// ---- 解压会话 ----
const buf = readFileSync(file);
const idx = [];
let i = buf.indexOf(MAGIC, 0);
while (i !== -1) { idx.push(i); i = buf.indexOf(MAGIC, i + 4); }
const events = [];
for (let k = 0; k < idx.length; k++) {
  const end = k + 1 < idx.length ? idx[k + 1] : buf.length;
  let text; try { text = zstdDecompressSync(buf.subarray(idx[k], end)).toString('utf8'); } catch { continue; }
  for (const line of text.split('\n')) {
    if (!line.startsWith('{')) continue;
    let ev; try { ev = JSON.parse(line); } catch { continue; }
    if (typeof ev.seq !== 'number' || ev.seq > upTo) continue;
    events.push(ev);
  }
}
events.sort((a, b) => a.seq - b.seq);

// ---- 取最近一次压缩摘要 + 之后的消息（DSH 的上下文装配近似）----
let summaryIndex = -1;
let header = null;
for (let k = 0; k < events.length; k++) {
  if (events[k].type === 'compaction/summary') summaryIndex = k;
  if (events[k].type === 'request/header' && events[k].data?.header?.config?.provider === 'deepseek-official') header = events[k].data.header;
}
const windowed = events.slice(summaryIndex + 1);
const system = header?.system ?? 'You are a helpful assistant.';
const rawTools = header?.tools ?? [];
const config = header?.config ?? {};

// ---- 按 dsh-llm-deepseek 的 serializeAssistant/serializeMessages 规则转 wire ----
const flattenText = (blocks) => (blocks ?? []).filter((b) => b.type === 'text').map((b) => b.text ?? '').join('');
const wire = [{ role: 'system', content: system }];
if (summaryIndex >= 0) {
  const s = events[summaryIndex].data?.summary ?? '';
  if (s) wire.push({ role: 'user', content: `<conversation summary>\n${s}` });
}
const report = [];
const pendingCalls = new Set();
let orphanTools = 0;
let assistantNoReasoningWithTools = 0;
for (const ev of windowed) {
  if (ev.type === 'user/message') {
    const m = ev.data;
    wire.push({ role: 'user', content: flattenText(m.content) });
    report.push({ seq: ev.seq, kind: 'user', blocks: (m.content ?? []).map((b) => b.type).join('+') });
    continue;
  }
  if (ev.type === 'assistant/message') {
    const m = ev.data?.message;
    if (!m) continue;
    const text = flattenText(m.content);
    const reasoning = (m.content ?? []).filter((b) => b.type === 'reasoning').map((b) => b.text ?? '').join('');
    const toolCalls = (m.content ?? []).filter((b) => b.type === 'tool-call').map((b) => ({ id: b.id, type: 'function', function: { name: b.name, arguments: b.arguments ?? '' } }));
    const out = { role: 'assistant', content: text };
    if (reasoning.length > 0) out.reasoning_content = reasoning;
    if (toolCalls.length > 0) {
      out.tool_calls = toolCalls;
      for (const tc of toolCalls) pendingCalls.add(tc.id);
      if (reasoning.length === 0) assistantNoReasoningWithTools++;
    }
    wire.push(out);
    report.push({ seq: ev.seq, kind: 'assistant', blocks: (m.content ?? []).map((b) => b.type).join('+'), hasContent: true, reasoningChars: reasoning.length, toolCalls: toolCalls.length });
    continue;
  }
  if (ev.type === 'tool/result') {
    const m = ev.data?.message;
    if (!m) continue;
    const results = (m.content ?? []).filter((b) => b.type === 'tool-result');
    for (const r of results) {
      if (!pendingCalls.has(r.toolCallId)) { orphanTools++; continue; }
      wire.push({ role: 'tool', tool_call_id: r.toolCallId, content: flattenText(r.content) || '(no output)' });
      report.push({ seq: ev.seq, kind: 'tool', blocks: 'tool-result' });
    }
  }
}

const tools = rawTools.map((t) => ({ type: 'function', function: { name: t.name, description: t.description, parameters: t.parameters } }));
const messages = keepTail > 0 ? [wire[0], ...wire.slice(-keepTail)] : wire;
const request = {
  model: config.model ?? 'deepseek-flash',
  max_tokens: 2048,
  stream: false,
  thinking: { type: 'enabled' },
  reasoning_effort: config.reasoningEffort ?? 'high',
  ...(tools.length > 0 ? { tools } : {}),
  messages,
};
console.log(`replayed messages=${messages.length} (wire=${wire.length}) tools=${tools.length} chars=${JSON.stringify(messages).length}`);
console.log(`assistant-with-tools-missing-reasoning=${assistantNoReasoningWithTools} orphanToolsDropped=${orphanTools}`);
console.log('tail kinds: ' + report.slice(-8).map((r) => `${r.kind}[${r.blocks}${r.reasoningChars !== undefined ? ' r=' + r.reasoningChars : ''}${r.toolCalls ? ' tc=' + r.toolCalls : ''}]`).join(' -> '));

const res = await fetch(`${base}/chat/completions`, {
  method: 'POST',
  headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${key}` },
  body: JSON.stringify(request),
});
const text = await res.text();
console.log(`\n==> HTTP ${res.status}`);
console.log(text.replace(/\s+/g, ' ').slice(0, 400));

// 落盘最后一条 wire 片段，便于对照
console.log('\nlast assistant wire: ' + JSON.stringify(messages.filter((m) => m.role === 'assistant').slice(-1)[0]).slice(0, 300));
