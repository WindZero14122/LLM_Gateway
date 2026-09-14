// DeepSeek thinking-mode 回传规则实验：缺 reasoning_content / 空串 / 原样回传 三种情况的上游行为。
// 需要 with-provider-key.ps1 注入 DSH_PROBE_KEY / DSH_PROBE_BASE / DSH_PROBE_MODEL。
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
  console.log(`\n### ${label} -> HTTP ${res.status}`);
  console.log(text.replace(/\s+/g, ' ').slice(0, 700));
  let json = null; try { json = JSON.parse(text); } catch { /* ignore */ }
  return { status: res.status, json };
}

const tool = {
  type: 'function',
  function: { name: 'lookup_test_value', description: 'Return a fixed test value.', parameters: { type: 'object', properties: { key: { type: 'string' } }, required: ['key'] } },
};

// 第 1 轮：带 tools 的思考请求，拿到 reasoning_content + tool_calls
const turn1 = await post('turn1 (tools, 期望 200 + reasoning_content)', {
  model, max_tokens: 256, tools: [tool], stream: false,
  messages: [{ role: 'user', content: '调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。' }],
});
const msg = turn1.json?.choices?.[0]?.message;
const reasoning = msg?.reasoning_content ?? '';
const toolCall = msg?.tool_calls?.[0];
console.log(`\n[captured] reasoningChars=${reasoning.length} toolCallId=${toolCall?.id ?? '(none)'} name=${toolCall?.function?.name ?? ''}`);
if (!toolCall) { console.log('!! no tool call returned, later cases are less meaningful'); }

const base2 = [
  { role: 'user', content: '调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。' },
];
const assistantNoReasoning = { role: 'assistant', content: msg?.content ?? '', tool_calls: toolCall ? [toolCall] : [] };
const toolResult = { role: 'tool', tool_call_id: toolCall?.id ?? 'call_x', content: '{"value":42}' };

await post('turn2a (assistant 缺 reasoning_content，带 tools)', {
  model, max_tokens: 128, tools: [tool], stream: false,
  messages: [...base2, assistantNoReasoning, toolResult],
});

await post('turn2b (assistant reasoning_content = 空串，带 tools)', {
  model, max_tokens: 128, tools: [tool], stream: false,
  messages: [...base2, { ...assistantNoReasoning, reasoning_content: '' }, toolResult],
});

await post('turn2c (assistant 原样回传 reasoning_content，带 tools)', {
  model, max_tokens: 128, tools: [tool], stream: false,
  messages: [...base2, { ...assistantNoReasoning, reasoning_content: reasoning }, toolResult],
});

await post('turn2d (assistant 缺 reasoning_content，不带 tools)', {
  model, max_tokens: 128, stream: false,
  messages: [...base2, assistantNoReasoning, toolResult],
});

// 纯文本助手轮（无 tool_calls）+ 带 tools 的后续请求：官方说这类轮次也必须回传
await post('turn3a (纯文本 assistant 轮缺 reasoning_content，带 tools)', {
  model, max_tokens: 128, tools: [tool], stream: false,
  messages: [
    { role: 'user', content: '回复 OK' },
    { role: 'assistant', content: 'OK' },
    { role: 'user', content: '现在调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。' },
  ],
});
