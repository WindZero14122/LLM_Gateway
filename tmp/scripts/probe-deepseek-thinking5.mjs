// 触发条件矩阵 4：二分定位「哪条 assistant 消息必须带 reasoning_content」。
const key = process.env.DSH_PROBE_KEY;
const base = (process.env.DSH_PROBE_BASE || '').replace(/\/$/, '');
const model = process.env.DSH_PROBE_MODEL || 'deepseek-flash';

async function post(label, messages) {
  const body = { model, max_tokens: 48, tools: [tool], stream: false, thinking: { type: 'enabled' }, reasoning_effort: 'high', messages };
  const res = await fetch(`${base}/chat/completions`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${key}` },
    body: JSON.stringify(body),
  });
  const text = await res.text();
  let msg = '';
  try { const j = JSON.parse(text); msg = j.error ? j.error.message : `ok`; } catch { msg = text.slice(0, 120); }
  console.log(`HTTP ${res.status}  ${label}  ${msg.replace(/\s+/g, ' ').slice(0, 120)}`);
}

const tool = { type: 'function', function: { name: 'lookup_test_value', description: 'Return a fixed test value.', parameters: { type: 'object', properties: { key: { type: 'string' } }, required: ['key'] } } };
const call = { id: 'call_t9', type: 'function', function: { name: 'lookup_test_value', arguments: '{"key":"9"}' } };
const tc = (extra) => ({ role: 'assistant', content: '', tool_calls: [call], ...extra });
const txt = (extra) => ({ role: 'assistant', content: '好的', ...extra });
const toolRes = { role: 'tool', tool_call_id: 'call_t9', content: '{"value":9}' };
const u1 = { role: 'user', content: '先说一句' };
const u2 = { role: 'user', content: '调用工具，然后只回复 DONE。' };

await post('T1 文本轮无字段 + tool轮无字段', [u1, txt({}), u2, tc({}), toolRes]);
await post('T2 文本轮="" + tool轮=""', [u1, txt({ reasoning_content: '' }), u2, tc({ reasoning_content: '' }), toolRes]);
await post('T3 文本轮="r" + tool轮无字段', [u1, txt({ reasoning_content: 'r' }), u2, tc({}), toolRes]);
await post('T4 文本轮无字段 + tool轮无字段 + 无 tool 结果', [u1, txt({}), u2, tc({})]);
await post('T5 对照：只有 tool 轮', [u2, tc({}), toolRes]);
await post('T6 只有文本轮（无 tools 循环）', [u1, txt({}), u2]);
await post('T7 无中间 user：文本轮 + tool轮', [u1, txt({}), tc({}), toolRes]);
await post('T8 文本轮无字段 + tool轮=""', [u1, txt({}), u2, tc({ reasoning_content: '' }), toolRes]);
await post('T9 文本轮="" + tool轮无字段', [u1, txt({ reasoning_content: '' }), u2, tc({}), toolRes]);
