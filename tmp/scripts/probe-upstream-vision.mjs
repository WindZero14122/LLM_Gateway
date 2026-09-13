// Probe upstream image support with the provider key passed via env (never printed).
// Env: DSH_PROBE_KEY, DSH_PROBE_BASE (e.g. https://api.deepseek.com/v1), DSH_PROBE_MODEL
const key = process.env.DSH_PROBE_KEY;
const base = (process.env.DSH_PROBE_BASE || '').replace(/\/$/, '');
const model = process.env.DSH_PROBE_MODEL || 'deepseek-flash';
if (!key || !base) { console.error('missing env'); process.exit(1); }

const png = (await import('./make-test-png.mjs')).pngBase64(96, 96, (x, y) => (x < 48 ? [0, 0, 255] : [255, 255, 255]));
const cases = {
  'text only': { messages: [{ role: 'user', content: 'reply ok' }] },
  'image_url': { messages: [{ role: 'user', content: [{ type: 'text', text: 'what color is this? reply one word' }, { type: 'image_url', image_url: { url: `data:image/png;base64,${png}` } }] }] },
  'response_format json_schema': { messages: [{ role: 'user', content: 'reply ok' }], response_format: { type: 'json_schema', json_schema: { name: 'r', schema: { type: 'object', properties: { v: { type: 'string' } }, required: ['v'] } } } },
};

for (const [name, extra] of Object.entries(cases)) {
  const body = JSON.stringify({ model, max_tokens: 8, ...extra });
  try {
    const res = await fetch(`${base}/chat/completions`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${key}` },
      body,
    });
    const text = await res.text();
    console.log(`upstream[${name}] -> HTTP ${res.status} : ${text.replace(/\s+/g, ' ').slice(0, 260)}`);
  } catch (e) {
    console.log(`upstream[${name}] -> EXCEPTION: ${e.message}`);
  }
}
