// Isolated Codex + local model/MCP fixtures. No credentials or real model calls.
import { createServer } from 'node:http';
import { spawn, execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createInterface } from 'node:readline';
import assert from 'node:assert/strict';
import { crc32, deflateSync } from 'node:zlib';

const script = fileURLToPath(import.meta.url);
function pngChunk(type, data) {
  const name = Buffer.from(type);
  const length = Buffer.alloc(4);
  length.writeUInt32BE(data.length);
  const checksum = Buffer.alloc(4);
  checksum.writeUInt32BE(crc32(Buffer.concat([name, data])));
  return Buffer.concat([length, name, data, checksum]);
}
const ihdr = Buffer.alloc(13);
ihdr.writeUInt32BE(1, 0); ihdr.writeUInt32BE(1, 4); ihdr[8] = 8; ihdr[9] = 6;
const png = Buffer.concat([Buffer.from('89504e470d0a1a0a', 'hex'), pngChunk('IHDR', ihdr),
  pngChunk('IDAT', deflateSync(Buffer.from([0, 128, 64, 32, 255]))), pngChunk('IEND', Buffer.alloc(0))]).toString('base64');

if (process.argv[2] === '--mcp') {
  const lines = createInterface({ input: process.stdin });
  for await (const line of lines) {
    const request = JSON.parse(line);
    if (request.id === undefined) continue;
    let result;
    switch (request.method) {
      case 'initialize':
        result = { protocolVersion: request.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'cua-protocol-fixture', version: '1' } };
        break;
      case 'tools/list':
        result = { tools: [{ name: 'js', description: 'Local protocol fixture; returns text and a synthetic PNG.', inputSchema: { type: 'object', properties: { code: { type: 'string' } }, required: ['code'] } }] };
        break;
      case 'tools/call':
        result = { content: [{ type: 'text', text: 'synthetic screenshot fixture' }, { type: 'image', data: png, mimeType: 'image/png' }] };
        break;
      default:
        result = {};
    }
    process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: request.id, result }) + '\n');
  }
} else {
  const cli = process.argv[2];
  assert(cli, 'Usage: node eng/Validate-CodexComputerUse.mjs <codex.exe>');
  const scratch = resolve(dirname(script), '..', 'tmp');
  mkdirSync(scratch, { recursive: true });
  const root = mkdtempSync(join(scratch, 'computer-use-probe-'));
  const env = { ...process.env, CODEX_HOME: root };
  const version = execFileSync(cli, ['--version'], { env, encoding: 'utf8', timeout: 30000 }).trim();
  const bundled = JSON.parse(execFileSync(cli, ['debug', 'models', '--bundled'], { env, encoding: 'utf8', timeout: 30000, maxBuffer: 16 * 1024 * 1024 }));
  const template = bundled.models.find(model => model.slug === 'gpt-5.5');
  assert(template && !template.tool_mode, 'A safe ordinary-tool catalog template is required');
  const results = [];
  for (const disabled of [true, false]) {
    for (const jsRepl of [false, true]) {
      const home = join(root, `${disabled}-${jsRepl}`);
      mkdirSync(home);
      const model = { ...template, slug: 'llmgw-cua-probe', display_name: 'Local CUA fixture', node_repl_disabled: disabled };
      const catalog = join(home, 'models.json');
      writeFileSync(catalog, JSON.stringify({ ...bundled, models: [model] }));
      let requests = 0;
      let exposed = false;
      let imageReturned = false;
      let blockedByModel = false;
      let lastServerError;
      const inputTypes = new Set();
      const imageLocations = new Set();
      const toolNames = new Set();
      let modelGateMetadata;
      const server = createServer(async (req, res) => {
        if (!req.url?.endsWith('/responses')) { res.writeHead(404).end(); return; }
        try {
          let raw = '';
          for await (const chunk of req) raw += chunk;
          const body = JSON.parse(raw);
          modelGateMetadata = body.client_metadata?.node_repl_disabled ?? body.metadata?.node_repl_disabled ?? modelGateMetadata;
          requests++;
          function leaves(tools, namespace) {
            return (tools ?? []).flatMap(tool => tool.type === 'namespace'
              ? leaves(tool.tools, tool.name)
              : [{ ...tool, namespace }]);
          }
          const visibleTools = leaves([
            ...(body.tools ?? []),
            ...(Array.isArray(body.input) ? body.input : []).flatMap(item =>
              item.type === 'additional_tools' || item.type === 'tool_search_output' ? item.tools ?? [] : []),
          ]);
          for (const tool of visibleTools) toolNames.add(`${tool.namespace ?? ''}/${tool.name ?? tool.type}`);
          const nodeTool = visibleTools.find(tool =>
            tool.name === 'mcp__node_repl__js' || (tool.name === 'js' && /node_repl/.test(tool.namespace ?? '')));
          exposed ||= Boolean(nodeTool);
          for (const item of Array.isArray(body.input) ? body.input : []) {
            inputTypes.add(item.type ?? item.role ?? 'unknown');
            if (item.type === 'function_call_output')
              blockedByModel ||= /disabled.*model|model.*disabled/i.test(JSON.stringify(item.output));
            for (const field of ['output', 'content']) {
              for (const part of Array.isArray(item[field]) ? item[field] : []) {
                if (part.type === 'input_image') {
                  imageReturned = true;
                  imageLocations.add(`${item.type ?? item.role}.${field}`);
                }
              }
            }
          }
          const output = requests === 1 && visibleTools.some(tool => tool.type === 'tool_search')
            ? [{ type: 'tool_search_call', id: 'ts_fixture', call_id: 'search_fixture', execution: 'client', status: 'completed', arguments: { query: 'node_repl js persistent javascript' } }]
            : !imageReturned && nodeTool && requests < 4
            ? [{ type: 'function_call', id: 'fc_fixture', call_id: 'call_fixture', name: nodeTool.name,
                ...(nodeTool.namespace ? { namespace: nodeTool.namespace } : {}), arguments: JSON.stringify({ code: 'fixture()' }), status: 'completed' }]
            : [{ type: 'message', id: 'msg_fixture', role: 'assistant', status: 'completed', content: [{ type: 'output_text', text: 'Local fixture completed.', annotations: [] }] }];
          const response = { id: `resp_fixture_${requests}`, object: 'response', status: 'completed', model: model.slug, output, usage: { input_tokens: 10, output_tokens: 2, total_tokens: 12 } };
          res.writeHead(200, { 'Content-Type': 'text/event-stream' });
          const send = event => res.write(`event: ${event.type}\ndata: ${JSON.stringify(event)}\n\n`);
          send({ type: 'response.created', response: { ...response, status: 'in_progress', output: [] } });
          for (const [index, item] of output.entries()) {
            send({ type: 'response.output_item.added', output_index: index, item });
            send({ type: 'response.output_item.done', output_index: index, item });
          }
          send({ type: 'response.completed', response });
          res.end();
        } catch (error) {
          lastServerError = String(error);
          res.writeHead(500).end();
        }
      });
      await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
      const port = server.address().port;
      writeFileSync(join(home, 'config.toml'), [
        'model = "llmgw-cua-probe"', 'model_provider = "fixture"',
        `model_catalog_json = ${JSON.stringify(catalog)}`, 'approval_policy = "never"',
        '[features]', `js_repl = ${jsRepl}`, 'plugins = false', '[model_providers.fixture]',
        'name = "Local protocol fixture"', `base_url = "http://127.0.0.1:${port}/v1"`,
        'wire_api = "responses"', 'requires_openai_auth = false',
        '[mcp_servers.node_repl]', `command = ${JSON.stringify(process.execPath)}`,
        'default_tools_approval_mode = "approve"',
        `args = ${JSON.stringify([script, '--mcp'])}`,
      ].join('\n'));
      try {
        const exitCode = await new Promise((resolve, reject) => {
          const child = spawn(cli, ['exec', '--skip-git-repo-check', '--json', 'Run the local fixture.'],
            { cwd: home, env: { ...env, CODEX_HOME: home }, windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] });
          let stdout = '';
          let stderr = '';
          child.stdout.on('data', chunk => { stdout = (stdout + chunk).slice(-65536); });
          child.stderr.on('data', chunk => { stderr = (stderr + chunk).slice(-65536); });
          const saveLogs = () => {
            writeFileSync(join(home, 'codex.stdout.jsonl'), stdout);
            writeFileSync(join(home, 'codex.stderr.log'), stderr);
          };
          const timeout = setTimeout(() => {
            child.kill(); saveLogs();
            reject(new Error(`Codex fixture timed out (requests=${requests}, serverError=${lastServerError ?? 'none'}); logs: ${home}`));
          }, 45000);
          child.on('error', error => { clearTimeout(timeout); reject(error); });
          child.on('exit', code => { clearTimeout(timeout); saveLogs(); resolve(code); });
        });
        const result = { disabled, jsRepl, exposed, blockedByModel, modelGateMetadata, imageReturned, requests, exitCode,
          imageLocations: [...imageLocations], inputTypes: [...inputTypes], toolNames: [...toolNames] };
        results.push(result);
        console.log(JSON.stringify(result));
        assert.equal(exitCode, 0, 'Isolated Codex execution failed');
        assert(exposed, 'The deferred MCP fixture was not discovered');
        // This synthetic MCP server does not implement the desktop plugin's
        // model gate. It verifies the CLI wire format, not desktop policy.
        assert(imageReturned, 'MCP image did not reach the next model request');
      } finally {
        server.closeAllConnections();
        await new Promise(resolve => server.close(resolve));
      }
    }
  }
  const report = join(root, 'report.json');
  writeFileSync(report, JSON.stringify({ version, results }, null, 2));
  console.log(JSON.stringify({ version, checks: results.length, report }));
}
