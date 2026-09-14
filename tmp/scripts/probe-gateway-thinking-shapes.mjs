// 客户端可能产出的全部「思考模式工具循环」形状 × 旧/新网关，逐条判定 400/200。
// 用法: node tmp/scripts/probe-gateway-thinking-shapes.mjs <baseUrl> <localApiKey>
const base = (process.argv[2] || 'http://127.0.0.1:8317').replace(/\/$/, '');
const key = process.argv[3];
if (!key) { console.error('usage: probe-gateway-thinking-shapes.mjs <baseUrl> <localApiKey>'); process.exit(1); }
const model = 'DeepSeek/DeepSeek-V4.1-Flash';
const tool = { type: 'function', function: { name: 'lookup_test_value', description: 'Return a fixed test value.', parameters: { type: 'object', properties: { key: { type: 'string' } }, required: ['key'] } } };
const call = { id: 'call_00_shapePROBEforeign000000001', type: 'function', function: { name: 'lookup_test_value', arguments: '{"key":"42"}' } };
const toolMsg = { role: 'tool', tool_call_id: call.id, content: '{"value":42}' };
const user = { role: 'user', content: '调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。' };

const asst = (extra) => ({ role: 'assistant', ...extra });
const shapes = {
  'A content:"" + tool_calls，无 rc（DSH 原生适配器形状）': asst({ content: '', tool_calls: [call] }),
  'B 连 content 字段都没有（pi-ai 形状，实测上游 400）': asst({ tool_calls: [call] }),
  'C content:null（部分客户端形状）': asst({ content: null, tool_calls: [call] }),
  'D reasoning_content:null': asst({ content: '', reasoning_content: null, tool_calls: [call] }),
  'E reasoning_content=""（已合规）': asst({ content: '', reasoning_content: '', tool_calls: [call] }),
  'F reasoning_details:[] 残留（pi-ai 形状）': asst({ content: '', reasoning_details: [], tool_calls: [call] }),
  'G content:"" 无 rc，但末尾是 user 消息（正常提问轮）': asst({ content: '', tool_calls: [call] }),
};

console.log(`=== ${base}`);
let bad = 0;
for (const [label, assistant] of Object.entries(shapes)) {
  const trailingUser = label.startsWith('G');
  const messages = trailingUser
    ? [user, assistant, toolMsg, { role: 'user', content: '继续' }]
    : [user, assistant, toolMsg];
  const res = await fetch(`${base}/v1/chat/completions`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${key}` },
    body: JSON.stringify({ model, max_tokens: 32, stream: false, tools: [tool], messages }),
  });
  const text = await res.text();
  let err = '';
  try { err = JSON.parse(text)?.error?.message ?? ''; } catch { /* ignore */ }
  if (res.status !== 200) bad++;
  console.log(`${String(res.status).padStart(4)}  ${label}${err ? '\n        ERR: ' + err.replace(/\s+/g, ' ').slice(0, 100) : ''}`);
}
console.log(`非 200 条数: ${bad}`);
