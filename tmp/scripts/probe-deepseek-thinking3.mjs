// 触发条件矩阵 2：聚焦「assistant 消息缺 content / content 为 null / reasoning_content 为 null」等 pi-ai 可能产出的形状。
const key = process.env.DSH_PROBE_KEY;
const base = (process.env.DSH_PROBE_BASE || '').replace(/\/$/, '');
const model = process.env.DSH_PROBE_MODEL || 'deepseek-flash';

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
    msg = j.error ? j.error.message : `ok content=${JSON.stringify(j.choices?.[0]?.message?.content ?? '')}`;
  } catch { msg = text.slice(0, 180); }
  console.log(`HTTP ${res.status}  ${label}\n      ${msg.replace(/\s+/g, ' ').slice(0, 220)}`);
}

const tool = {
  type: 'function',
  function: { name: 'lookup_test_value', description: 'Return a fixed test value.', parameters: { type: 'object', properties: { key: { type: 'string' } }, required: ['key'] } },
};
const call = { id: 'call_test_0001', type: 'function', function: { name: 'lookup_test_value', arguments: '{"key":"42"}' } };
const user = { role: 'user', content: '调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。' };
const toolMsg = { role: 'tool', tool_call_id: call.id, content: '{"value":42}' };
const thinking = { type: 'enabled' };
const common = { model, max_tokens: 64, tools: [tool], stream: false, thinking };

await post('I. assistant 无 content 字段（仅 tool_calls）', { ...common, messages: [user, { role: 'assistant', tool_calls: [call] }, toolMsg] });
await post('J. assistant content = null', { ...common, messages: [user, { role: 'assistant', content: null, tool_calls: [call] }, toolMsg] });
await post('K. assistant reasoning_content = null', { ...common, messages: [user, { role: 'assistant', content: '', reasoning_content: null, tool_calls: [call] }, toolMsg] });
await post('L. assistant reasoning_details = []', { ...common, messages: [user, { role: 'assistant', content: '', reasoning_details: [], tool_calls: [call] }, toolMsg] });
await post('M. assistant content 缺 + reasoning_content=""', { ...common, messages: [user, { role: 'assistant', reasoning_content: '', tool_calls: [call] }, toolMsg] });
await post('N. 仅 tool_calls，无 content，且无 thinking 参数', { model, max_tokens: 64, tools: [tool], stream: false, messages: [user, { role: 'assistant', tool_calls: [call] }, toolMsg] });
await post('O. tool 结果后再跟一个 user 文本 + assistant 仅 tool_calls', {
  ...common,
  messages: [user, { role: 'assistant', tool_calls: [call] }, toolMsg, { role: 'user', content: '继续调用工具 lookup_test_value，参数 key=42，只回复 DONE。' }],
});
await post('P. 历史里混入「其它厂商」assistant（无 reasoning_content）+ thinking + tools', {
  ...common,
  messages: [
    { role: 'user', content: '先聊一句' },
    { role: 'assistant', content: '好的。' },
    { role: 'user', content: '调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。' },
    { role: 'assistant', content: '', reasoning_content: 'need call tool', tool_calls: [{ ...call, id: 'call_test_0002' }] },
    { role: 'tool', tool_call_id: 'call_test_0002', content: '{"value":42}' },
  ],
});
