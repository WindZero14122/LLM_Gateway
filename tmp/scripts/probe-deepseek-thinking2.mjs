// 触发条件矩阵：确认 DeepSeek thinking-mode 400 的真正开关（thinking 参数？tools？历史 assistant 缺 reasoning_content？）
const key = process.env.DSH_PROBE_KEY;
const base = (process.env.DSH_PROBE_BASE || '').replace(/\/$/, '');
const model = process.env.DSH_PROBE_MODEL || 'deepseek-flash';
if (!key || !base) { console.error('missing env'); process.exit(1); }

async function post(label, body) {
  const res = await fetch(`${base}/chat/completions`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${key}` },
    body: JSON.stringify(body),
  });
  const text = await res.text();
  let msg = '';
  try {
    const j = JSON.parse(text);
    msg = j.error ? `${j.error.message}` : `ok content=${JSON.stringify(j.choices?.[0]?.message?.content ?? '')} reasoningChars=${(j.choices?.[0]?.message?.reasoning_content ?? '').length}`;
  } catch { msg = text.slice(0, 200); }
  console.log(`HTTP ${res.status}  ${label}  ${msg.replace(/\s+/g, ' ').slice(0, 160)}`);
  return { status: res.status, text };
}

const tool = {
  type: 'function',
  function: { name: 'lookup_test_value', description: 'Return a fixed test value.', parameters: { type: 'object', properties: { key: { type: 'string' } }, required: ['key'] } },
};

// 先拿一次真实工具调用（含 reasoning_content + tool_call id）
const seed = await post('seed (tools, 取 reasoning/tool_call)', {
  model, max_tokens: 256, tools: [tool], stream: false, thinking: { type: 'enabled' },
  messages: [{ role: 'user', content: '调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。' }],
});
let seedJson = null; try { seedJson = JSON.parse(seed.text); } catch { /* ignore */ }
const seedMsg = seedJson?.choices?.[0]?.message ?? {};
const reasoning = seedMsg.reasoning_content ?? '';
const call = seedMsg.tool_calls?.[0];
console.log(`[seed] reasoningChars=${reasoning.length} toolCallId=${call?.id ?? '(none)'}\n`);

const user = { role: 'user', content: '调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。' };
const asst = (extra) => ({ role: 'assistant', content: '', tool_calls: call ? [call] : [], ...extra });
const toolMsg = { role: 'tool', tool_call_id: call?.id ?? 'call_x', content: '{"value":42}' };

// A: thinking 显式启用 + tools + 历史 assistant 缺 reasoning_content —— 预期 400
await post('A. thinking + tools + 缺 reasoning_content', {
  model, max_tokens: 128, tools: [tool], stream: false, thinking: { type: 'enabled' },
  messages: [user, asst({}), toolMsg],
});

// B: 同上但 reasoning_content 原样回传 —— 预期 200
await post('B. thinking + tools + 原样回传 reasoning_content', {
  model, max_tokens: 128, tools: [tool], stream: false, thinking: { type: 'enabled' },
  messages: [user, asst({ reasoning_content: reasoning }), toolMsg],
});

// C: thinking 显式启用 + tools + 回传空串 —— 看空串是否被接受
await post('C. thinking + tools + reasoning_content=""', {
  model, max_tokens: 128, tools: [tool], stream: false, thinking: { type: 'enabled' },
  messages: [user, asst({ reasoning_content: '' }), toolMsg],
});

// D: thinking 显式启用，但请求不带 tools + 缺 reasoning_content
await post('D. thinking（无 tools）+ 缺 reasoning_content', {
  model, max_tokens: 128, stream: false, thinking: { type: 'enabled' },
  messages: [user, asst({}), toolMsg],
});

// E: tools + reasoning_effort（不带 thinking 字段）+ 缺 reasoning_content
await post('E. tools + reasoning_effort=high + 缺 reasoning_content', {
  model, max_tokens: 128, tools: [tool], stream: false, reasoning_effort: 'high',
  messages: [user, asst({}), toolMsg],
});

// F: thinking + tools + 两个 assistant 轮：第一轮有 reasoning_content，第二轮没有
await post('F. thinking + tools + 部分回传（第二轮缺失）', {
  model, max_tokens: 128, tools: [tool], stream: false, thinking: { type: 'enabled' },
  messages: [
    user,
    asst({ reasoning_content: reasoning }),
    toolMsg,
    { role: 'user', content: '继续，只回复 OK。' },
    { role: 'assistant', content: 'OK' },
    { role: 'user', content: '再次调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。' },
  ],
});

// G: thinking + tools + 纯文本 assistant 轮缺 reasoning_content（官方称也要回传）
await post('G. thinking + tools + 纯文本 assistant 轮缺 reasoning_content', {
  model, max_tokens: 128, tools: [tool], stream: false, thinking: { type: 'enabled' },
  messages: [
    { role: 'user', content: '回复 OK' },
    { role: 'assistant', content: 'OK' },
    { role: 'user', content: '调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。' },
  ],
});

// H: thinking + tools + assistant 数组形式 content（含 reasoning 分块）+ 无顶层 reasoning_content
await post('H. thinking + tools + content 数组含 reasoning 分块', {
  model, max_tokens: 128, tools: [tool], stream: false, thinking: { type: 'enabled' },
  messages: [
    user,
    { role: 'assistant', content: [{ type: 'reasoning', text: reasoning || 'x' }, { type: 'text', text: '' }], tool_calls: call ? [call] : [] },
    toolMsg,
  ],
});
