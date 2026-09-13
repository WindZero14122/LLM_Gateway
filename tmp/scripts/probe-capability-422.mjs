// 直接探测网关能力校验：逐个特征（tools / reasoning_effort / 图片 / response_format）发请求，看是否 422。
// 用法: node tmp/scripts/probe-capability-422.mjs <localApiKey> [model...]
const key = process.argv[2];
const models = process.argv.slice(3);
if (!key || models.length === 0) {
  console.error('usage: node probe-capability-422.mjs <localApiKey> <model> [model...]');
  process.exit(1);
}
const url = (process.env.GATEWAY_BASE || 'http://127.0.0.1:8317') + '/v1/chat/completions';
const png = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8AAAwAB/AGtE1GvAAAAAElFTkSuQmCC';

const tool = {
  type: 'function',
  function: { name: 'lookup_test_value', description: 'Return a fixed test value.', parameters: { type: 'object', properties: { key: { type: 'string' } }, required: ['key'] } },
};

const cases = {
  'baseline(text only)': { messages: [{ role: 'user', content: '回复 ok' }] },
  'tools': { messages: [{ role: 'user', content: '回复 ok' }], tools: [tool] },
  'tools+tool_choice': { messages: [{ role: 'user', content: '回复 ok' }], tools: [tool], tool_choice: 'auto' },
  'reasoning_effort=high': { messages: [{ role: 'user', content: '回复 ok' }], reasoning_effort: 'high' },
  'image content': { messages: [{ role: 'user', content: [{ type: 'text', text: '这是什么颜色' }, { type: 'image_url', image_url: { url: png } }] }] },
  'response_format json_object': { messages: [{ role: 'user', content: '回复 ok' }], response_format: { type: 'json_object' } },
  'response_format json_schema': { messages: [{ role: 'user', content: '回复 ok' }], response_format: { type: 'json_schema', json_schema: { name: 'r', schema: { type: 'object', properties: { v: { type: 'string' } } } } } },
};

for (const model of models) {
  console.log(`\n=== ${model}`);
  for (const [name, extra] of Object.entries(cases)) {
    const body = { model, max_tokens: 8, ...extra };
    let status = 0, text = '';
    try {
      const res = await fetch(url, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${key}` },
        body: JSON.stringify(body),
      });
      status = res.status;
      text = await res.text();
    } catch (e) {
      status = -1; text = String(e);
    }
    const short = text.replace(/\s+/g, ' ').slice(0, 220);
    console.log(`  ${String(status).padStart(4)}  ${name.padEnd(26)} ${status === 200 ? '' : short}`);
  }
}
