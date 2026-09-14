// 稳定性 + 关键差异对照：同一形状重复多次，确认 DeepSeek 校验是否确定性，以及 index 字段/轮数/末条消息角色是否有影响。
const key = process.env.DSH_PROBE_KEY;
const base = (process.env.DSH_PROBE_BASE || '').replace(/\/$/, '');
const model = process.env.DSH_PROBE_MODEL || 'deepseek-flash';

async function post(label, messages, extra = {}) {
  const body = { model, max_tokens: 64, tools: [tool], stream: false, thinking: { type: 'enabled' }, reasoning_effort: 'high', messages, ...extra };
  const res = await fetch(`${base}/chat/completions`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${key}` },
    body: JSON.stringify(body),
  });
  const text = await res.text();
  let msg = '';
  try { const j = JSON.parse(text); msg = j.error ? j.error.message : 'ok'; } catch { msg = text.slice(0, 100); }
  console.log(`HTTP ${res.status}  ${label}  ${msg.replace(/\s+/g, ' ').slice(0, 90)}`);
}

const tool = { type: 'function', function: { name: 'lookup_test_value', description: 'Return a fixed test value.', parameters: { type: 'object', properties: { key: { type: 'string' } }, required: ['key'] } } };
const u = { role: 'user', content: '调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。' };
const callNoIndex = { id: 'call_00_abcABC123456789012345', type: 'function', function: { name: 'lookup_test_value', arguments: '{"key": "42"}' } };
const callWithIndex = { index: 0, ...callNoIndex };
const res42 = { role: 'tool', tool_call_id: callNoIndex.id, content: '{"value":42}' };
const asstNo = (c, extra = {}) => ({ role: 'assistant', content: '', tool_calls: [c], ...extra });

console.log('--- 单轮 tool 循环，重复 3 次（合成 id，无 index）---');
for (let n = 0; n < 3; n++) await post(`X1#${n + 1}`, [u, asstNo(callNoIndex), res42]);

console.log('--- 单轮 tool 循环，tool_call 带 index:0，重复 3 次 ---');
for (let n = 0; n < 3; n++) await post(`X2#${n + 1}`, [u, asstNo(callWithIndex), res42]);

console.log('--- 单轮 tool 循环，assistant 补 content 文本（非空）---');
await post('X3 content=文本', [{ ...asstNo(callNoIndex), content: 'call it' }, res42].map((m, i) => (i === 0 ? { ...m, role: 'assistant' } : m)).length ? [u, { ...asstNo(callNoIndex), content: 'call it' }, res42] : []);

console.log('--- 单轮 tool 循环，assistant 补 reasoning_content="" ---');
await post('X4 rc=""', [u, asstNo(callNoIndex, { reasoning_content: '' }), res42]);

console.log('--- 3 轮循环（末条 tool）---');
await post('X5 3轮末条tool', [u, asstNo(callNoIndex), res42, asstNo({ ...callNoIndex, id: 'call_bb' }), { role: 'tool', tool_call_id: 'call_bb', content: '{"value":1}' }]);

console.log('--- 3 轮循环（末条 user）---');
await post('X6 3轮末条user', [u, asstNo(callNoIndex), res42, asstNo({ ...callNoIndex, id: 'call_bb' }), { role: 'tool', tool_call_id: 'call_bb', content: '{"value":1}' }, { role: 'user', content: '继续' }]);

console.log('--- 单轮 + 末尾再跟 user ---');
await post('X7 单轮末条user', [u, asstNo(callNoIndex), res42, { role: 'user', content: '继续' }]);
