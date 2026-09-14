// 网关侧 DeepSeek thinking 回传兼容层端到端对比：同一批请求分别打到旧构建与新构建的网关。
// 用法: node tmp/scripts/probe-gateway-thinking-replay.mjs <baseUrl> <localApiKey>
const base = (process.argv[2] || 'http://127.0.0.1:8317').replace(/\/$/, '');
const key = process.argv[3];
if (!key) { console.error('usage: node probe-gateway-thinking-replay.mjs <baseUrl> <localApiKey>'); process.exit(1); }
const model = 'DeepSeek/DeepSeek-V4.1-Flash';

async function post(label, body) {
  const res = await fetch(`${base}/v1/chat/completions`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${key}` },
    body: JSON.stringify(body),
  });
  const text = await res.text();
  let json = null; try { json = JSON.parse(text); } catch { /* ignore */ }
  const err = json?.error?.message;
  const msg = json?.choices?.[0]?.message;
  console.log(`HTTP ${res.status}  ${label}${err ? '  ERR: ' + err.replace(/\s+/g, ' ').slice(0, 110) : ''}`);
  return { status: res.status, message: msg };
}

const tool = { type: 'function', function: { name: 'lookup_test_value', description: 'Return a fixed test value.', parameters: { type: 'object', properties: { key: { type: 'string' } }, required: ['key'] } } };
const user = { role: 'user', content: '调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。' };
const tools = [tool];

console.log(`=== ${base}`);
// 第 1 轮：正常工具调用，拿到真实 tool_call id
const first = await post('R1 正常工具调用（应 200）', { model, max_tokens: 256, stream: false, tools, messages: [user] });
const real = first.message?.tool_calls?.[0];
console.log(`      real toolCallId=${real?.id ?? '(none)'} reasoningChars=${(first.message?.reasoning_content ?? '').length}`);

const assistantLosingReasoning = { role: 'assistant', content: '', tool_calls: real ? [real] : [] };

// R2：真实 id 但客户端丢掉 reasoning_content（末条是 tool 结果 = 工具循环中段）
await post('R2 真实 id + 丢 reasoning_content（末条 tool）', {
  model, max_tokens: 32, stream: false, tools,
  messages: [user, assistantLosingReasoning, { role: 'tool', tool_call_id: real?.id ?? 'call_x', content: '{"value":42}' }],
});

// R3：合成 id（DeepSeek 从未签发过，等价于「历史里混入了其它厂商的工具调用」）—— 旧构建必 400
const synthetic = { id: 'call_00_syntheticFOREIGN0000000001', type: 'function', function: { name: 'lookup_test_value', arguments: '{"key":"42"}' } };
await post('R3 外来 id + 丢 reasoning_content（末条 tool）', {
  model, max_tokens: 32, stream: false, tools,
  messages: [user, { role: 'assistant', content: '', tool_calls: [synthetic] }, { role: 'tool', tool_call_id: synthetic.id, content: '{"value":42}' }],
});

// R4：外来 id + reasoning_content: null（另一种客户端形状）
await post('R4 外来 id + reasoning_content=null', {
  model, max_tokens: 32, stream: false, tools,
  messages: [user, { role: 'assistant', content: '', reasoning_content: null, tool_calls: [synthetic] }, { role: 'tool', tool_call_id: synthetic.id, content: '{"value":42}' }],
});

// R5：多轮工具循环 + 外来 id（贴近真实 DSH 会话：切换模型后历史里混有别的厂商的工具调用）
await post('R5 多轮循环 + 外来 id', {
  model, max_tokens: 32, stream: false, tools,
  messages: [
    user,
    { role: 'assistant', content: '', tool_calls: [synthetic] },
    { role: 'tool', tool_call_id: synthetic.id, content: '{"value":42}' },
    { role: 'user', content: '继续调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。' },
  ],
});
