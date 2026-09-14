// 流式工具循环端到端：DSH 实际就是 stream=true，这里验证修复后的网关流式路径没被改动破坏，
// 且流式首轮产生的 tool_call 在紧随其后的循环请求里可用。
// 用法: node tmp/scripts/probe-gateway-streaming-loop.mjs <baseUrl> <localApiKey>
const base = (process.argv[2] || 'http://127.0.0.1:8399').replace(/\/$/, '');
const key = process.argv[3];
if (!key) { console.error('usage: probe-gateway-streaming-loop.mjs <baseUrl> <localApiKey>'); process.exit(1); }
const model = 'DeepSeek/DeepSeek-V4.1-Flash';
const tool = { type: 'function', function: { name: 'lookup_test_value', description: 'Return a fixed test value.', parameters: { type: 'object', properties: { key: { type: 'string' } }, required: ['key'] } } };
const prompt = '调用工具 lookup_test_value，参数 key=42，然后只回复 DONE。';

const res = await fetch(`${base}/v1/chat/completions`, {
  method: 'POST',
  headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${key}` },
  body: JSON.stringify({ model, max_tokens: 256, stream: true, tools: [tool], messages: [{ role: 'user', content: prompt }] }),
});
console.log(`stream HTTP ${res.status}`);

const reader = res.body.getReader();
const decoder = new TextDecoder();
let buffer = '';
let reasoningChars = 0;
let toolCallId = null;
let events = 0;
let sawDone = false;
while (true) {
  const { done, value } = await reader.read();
  if (done) break;
  buffer += decoder.decode(value, { stream: true });
  // 网关用 StreamWriter.WriteLineAsync 重新分帧，Windows 上是 CRLF，两种都要认。
  let index;
  while ((index = buffer.search(/\r?\n\r?\n/)) >= 0) {
    const match = /\r?\n\r?\n/.exec(buffer.slice(index));
    const chunk = buffer.slice(0, index);
    buffer = buffer.slice(index + match[0].length);
    events++;
    for (const line of chunk.split('\n')) {
      if (!line.startsWith('data: ')) continue;
      const data = line.slice(6);
      if (data === '[DONE]') { sawDone = true; continue; }
      try {
        const delta = JSON.parse(data)?.choices?.[0]?.delta;
        if (!delta) continue;
        if (delta.reasoning_content) reasoningChars += delta.reasoning_content.length;
        if (delta.tool_calls?.[0]?.id) toolCallId = delta.tool_calls[0].id;
      } catch { /* ignore */ }
    }
  }
}
console.log(`events=${events} done=${sawDone} reasoningChars=${reasoningChars} toolCallId=${toolCallId ?? '(none)'}`);

if (toolCallId) {
  const follow = await fetch(`${base}/v1/chat/completions`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${key}` },
    body: JSON.stringify({
      model, max_tokens: 32, stream: false, tools: [tool],
      messages: [
        { role: 'user', content: prompt },
        { role: 'assistant', tool_calls: [{ id: toolCallId, type: 'function', function: { name: 'lookup_test_value', arguments: '{"key":"42"}' } }] },
        { role: 'tool', tool_call_id: toolCallId, content: '{"value":42}' },
      ],
    }),
  });
  const text = await follow.text();
  console.log(`循环第二轮（上游真实 id，assistant 丢 content+reasoning_content）HTTP ${follow.status} ${text.replace(/\s+/g, ' ').slice(0, 130)}`);
}
