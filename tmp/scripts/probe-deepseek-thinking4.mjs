// 触发条件矩阵 3：多轮「assistant 仅 tool_calls、content=""、无 reasoning_content」工具循环（贴近真实会话）。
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
  try { const j = JSON.parse(text); msg = j.error ? j.error.message : `ok content=${JSON.stringify(j.choices?.[0]?.message?.content ?? '')}`; }
  catch { msg = text.slice(0, 180); }
  console.log(`HTTP ${res.status}  ${label}\n      ${msg.replace(/\s+/g, ' ').slice(0, 200)}`);
}

const tool = { type: 'function', function: { name: 'lookup_test_value', description: 'Return a fixed test value.', parameters: { type: 'object', properties: { key: { type: 'string' } }, required: ['key'] } } };
const mkCall = (n) => ({ id: `call_test_${n}`, type: 'function', function: { name: 'lookup_test_value', arguments: `{"key":"${n}"}` } });
const toolMsg = (n) => ({ role: 'tool', tool_call_id: `call_test_${n}`, content: `{"value":${n}}` });
const asst = (n) => ({ role: 'assistant', content: '', tool_calls: [mkCall(n)] });
const common = (messages) => ({ model, max_tokens: 64, tools: [tool], stream: false, thinking: { type: 'enabled' }, reasoning_effort: 'high', messages });

// Q: 3 轮工具循环，全部 assistant 仅 tool_calls + content=""，无 reasoning_content
await post('Q. 3 轮 tool 循环，均无 reasoning_content', common([
  { role: 'user', content: '依次调用工具三次，最后只回复 DONE。' },
  asst(1), toolMsg(1), asst(2), toolMsg(2), asst(3), toolMsg(3),
  { role: 'user', content: '继续，只回复 DONE。' },
]));

// R: 同 Q，但每轮都补 reasoning_content=""
await post('R. 3 轮 tool 循环，reasoning_content="" 补齐', common([
  { role: 'user', content: '依次调用工具三次，最后只回复 DONE。' },
  { ...asst(1), reasoning_content: '' }, toolMsg(1),
  { ...asst(2), reasoning_content: '' }, toolMsg(2),
  { ...asst(3), reasoning_content: '' }, toolMsg(3),
  { role: 'user', content: '继续，只回复 DONE。' },
]));

// S: 5 轮，中间夹一个带 reasoning 的轮次
await post('S. 5 轮，其中一轮带 reasoning_content', common([
  { role: 'user', content: '依次调用工具，最后只回复 DONE。' },
  asst(1), toolMsg(1),
  { ...asst(2), reasoning_content: 'think' }, toolMsg(2),
  asst(3), toolMsg(3), asst(4), toolMsg(4), asst(5), toolMsg(5),
  { role: 'user', content: '继续，只回复 DONE。' },
]));

// T: 单轮但 assistant 是「foreign」：content="" + tool_calls，且历史里有其它 assistant 文本轮
await post('T. 单轮 foreign + 文本轮', common([
  { role: 'user', content: '先说一句' },
  { role: 'assistant', content: '好的' , reasoning_content: ''},
  { role: 'user', content: '调用工具，最后只回复 DONE。' },
  asst(9), toolMsg(9),
]));
