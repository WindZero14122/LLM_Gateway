// Runs the installed Codex CLI against a local Responses stub using an isolated
// custom-provider profile and a CurrentUser DPAPI fixture credential.
// No real profile, credential, network model endpoint, or upstream is used.
import assert from 'node:assert/strict';
import { randomBytes } from 'node:crypto';
import { spawn, execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { createServer } from 'node:http';

const model = 'llmgw-custom-provider-probe';
const toolName = 'exec_command';

// This literal intentionally matches CodexIntegrationManager.AuthScriptContents.
// The adjacent DPAPI envelope is created only in the temporary fixture home.
const authScriptContents = String.raw`$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try {
    # Windows PowerShell 5.1 does not load System.Security by default, so
    # ProtectedData must be resolved from that assembly before first use.
    Add-Type -AssemblyName System.Security | Out-Null
    [System.Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $envelopePath = Join-Path $PSScriptRoot 'api-key.dpapi'
    $envelope = [System.IO.File]::ReadAllText($envelopePath).Trim()
    if (-not $envelope.StartsWith('dpapi:v1:', [System.StringComparison]::Ordinal)) { throw 'invalid' }
    $cipher = [System.Convert]::FromBase64String($envelope.Substring('dpapi:v1:'.Length))
    $clear = [System.Security.Cryptography.ProtectedData]::Unprotect(
        $cipher,
        $null,
        [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
    try {
        [System.Console]::Out.Write([System.Text.Encoding]::UTF8.GetString($clear))
    }
    finally {
        [System.Array]::Clear($clear, 0, $clear.Length)
        [System.Array]::Clear($cipher, 0, $cipher.Length)
    }
}
catch {
    [System.Console]::Error.WriteLine('LLM Gateway credential retrieval failed.')
    exit 1
}`;

function allValues(value, keyName, output = []) {
  if (Array.isArray(value)) {
    for (const item of value) allValues(item, keyName, output);
  } else if (value && typeof value === 'object') {
    for (const [key, child] of Object.entries(value)) {
      if (key === keyName) output.push(child);
      allValues(child, keyName, output);
    }
  }
  return output;
}

function collectInputTypes(requests) {
  const values = new Set();
  for (const request of requests) {
    for (const item of Array.isArray(request.body?.input) ? request.body.input : [])
      values.add(item.type ?? item.role ?? 'unknown');
  }
  return [...values].sort();
}

function collectIncludes(requests) {
  const values = new Set();
  for (const request of requests) {
    for (const item of Array.isArray(request.body?.include) ? request.body.include : [])
      values.add(String(item));
  }
  return [...values].sort();
}

function flattenFunctionTools(tools, namespace = '') {
  return (Array.isArray(tools) ? tools : []).flatMap(tool => tool?.type === 'namespace'
    ? flattenFunctionTools(tool.tools, tool.name ?? namespace)
    : tool?.type === 'function' && typeof tool.name === 'string'
      ? [{ ...tool, namespace }]
      : []);
}

function runCli(cli, home, env, prompt) {
  return new Promise((resolveRun, rejectRun) => {
    const child = spawn(cli, ['exec', '--skip-git-repo-check', '--json', prompt], {
      cwd: home,
      env: { ...env, CODEX_HOME: home },
      windowsHide: true,
      stdio: ['ignore', 'pipe', 'pipe'],
    });
    let stdout = '';
    let stderr = '';
    let timedOut = false;
    let finished = false;
    const finish = code => {
      if (finished) return;
      finished = true;
      clearTimeout(timeout);
      resolveRun({ code, stdout, stderr, timedOut });
    };
    const timeout = setTimeout(() => {
      timedOut = true;
      child.kill();
      setTimeout(() => finish(null), 2000);
    }, 60000);
    child.stdout.on('data', chunk => { stdout = (stdout + chunk).slice(-2 * 1024 * 1024); });
    child.stderr.on('data', chunk => { stderr = (stderr + chunk).slice(-256 * 1024); });
    child.on('error', error => { if (!finished) { clearTimeout(timeout); rejectRun(error); } });
    child.on('exit', code => finish(code));
  });
}

{
  assert(process.argv[2], 'Usage: node eng/Validate-CodexCustomProvider.mjs <codex.exe>');
  const cli = resolve(process.argv[2]);
  const nonce = randomBytes(8).toString('hex');
  const marker = `TOOL_${nonce}`;
  const fixtureToken = `fixture_${randomBytes(24).toString('hex')}`;
  const finalText = `FINAL_${nonce}`;
  const toolOutput = `fixture-tool-output:${marker}`;
  const root = mkdtempSync(join(tmpdir(), 'llmgw-custom-provider-'));
  const home = join(root, 'codex-home');
  mkdirSync(home, { recursive: true });
  const callId = `call_${nonce}`;

  const report = {
    cli,
    cliVersion: null,
    fixture: 'local-loopback-only',
    configurationWritten: false,
    configurationParsed: false,
    model,
    requestedModels: [],
    customModelObservedInRequest: false,
    availableToolNames: [],
    requestCount: 0,
    authorizationMatchedFixture: false,
    toolRequestObserved: false,
    toolCallName: null,
    toolOutputAssociatedWithCall: false,
    toolCallId: callId,
    finalTextObserved: false,
    inputTypes: [],
    include: [],
    encryptedStateObservedInInput: false,
    nativeOpenAiAuthPreservation: 'not-tested-by-custom-provider-cli-fixture',
    chatgptMenuOrLoginVisibility: 'not-tested-by-headless-exec-fixture',
    executionExitCode: null,
    error: null,
    reportPath: join(root, 'report.json'),
  };

  let server;
  const requests = [];
  let callName = null;
  let stubError = null;
  const redacted = value => String(value ?? '').split(fixtureToken).join('[fixture-token-redacted]');
  const saveReport = () => writeFileSync(report.reportPath, JSON.stringify(report, null, 2));

  try {
  const env = { ...process.env, CODEX_HOME: root };
    report.cliVersion = execFileSync(cli, ['--version'], {
      env,
      encoding: 'utf8',
      timeout: 30000,
      maxBuffer: 1024 * 1024,
    }).trim();
    const bundled = JSON.parse(execFileSync(cli, ['debug', 'models', '--bundled'], {
      env,
      encoding: 'utf8',
      timeout: 30000,
      maxBuffer: 16 * 1024 * 1024,
    }));
    const template = bundled.models?.find(item => item.slug === 'gpt-5.5' && !item.tool_mode);
    assert(template, 'The installed CLI did not provide an ordinary-tool model catalog template.');
    const catalogPath = join(home, 'models.json');
    const catalogModel = { ...template, slug: model, display_name: 'LLM Gateway custom provider fixture' };
    writeFileSync(catalogPath, JSON.stringify({ ...bundled, models: [catalogModel] }), 'utf8');
    report.modelCatalogTemplate = template.slug;

    const dpapiScript = join(root, 'protect-fixture.ps1');
    writeFileSync(dpapiScript, [
      "$ErrorActionPreference = 'Stop'",
      'Add-Type -AssemblyName System.Security | Out-Null',
      '$plain = [System.Text.Encoding]::UTF8.GetBytes($env:LLMGW_FIXTURE_TOKEN)',
      '$cipher = [System.Security.Cryptography.ProtectedData]::Protect($plain, $null, [System.Security.Cryptography.DataProtectionScope]::CurrentUser)',
      "[System.IO.File]::WriteAllText($env:LLMGW_FIXTURE_ENVELOPE, ('dpapi:v1:' + [System.Convert]::ToBase64String($cipher)), [System.Text.Encoding]::ASCII)",
      'try { [System.Array]::Clear($plain, 0, $plain.Length); [System.Array]::Clear($cipher, 0, $cipher.Length) } catch {}',
    ].join('\n'), 'utf8');
    const envelope = join(home, 'api-key.dpapi');
    execFileSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', dpapiScript], {
      env: { ...env, LLMGW_FIXTURE_TOKEN: fixtureToken, LLMGW_FIXTURE_ENVELOPE: envelope },
      stdio: ['ignore', 'ignore', 'pipe'],
      timeout: 30000,
    });
    const authScript = join(home, 'auth.ps1');
    writeFileSync(authScript, authScriptContents, 'utf8');

    server = createServer(async (req, res) => {
      const requestUrl = new URL(req.url ?? '/', 'http://127.0.0.1');
      if (req.method === 'GET' && requestUrl.pathname.endsWith('/models')) {
        res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({
          object: 'list',
          data: [{ id: model, object: 'model', created: 0, owned_by: 'llm_gateway_fixture' }],
        }));
        return;
      }
      if (req.method !== 'POST' || !req.url?.endsWith('/responses')) {
        res.writeHead(404).end();
        return;
      }
      try {
        let raw = '';
        for await (const chunk of req) raw += chunk;
        const body = JSON.parse(raw);
        const record = {
          path: req.url,
          method: req.method,
          authorizationMatchedFixture: req.headers.authorization === `Bearer ${fixtureToken}`,
          body,
        };
        requests.push(record);
        report.requestCount = requests.length;
        report.authorizationMatchedFixture = requests.every(item => item.authorizationMatchedFixture);
        report.inputTypes = collectInputTypes(requests);
        report.include = collectIncludes(requests);
        report.requestsReasoningEncryptedContent = report.include.includes('reasoning.encrypted_content');
        report.requestsOutputEncryptedContent = report.include.includes('output.encrypted_content');
        report.encryptedStateObservedInInput = requests.some(item =>
          allValues(item.body?.input, 'encrypted_content').some(value => typeof value === 'string' && value.length > 0));
        report.availableToolNames = [...new Set(requests.flatMap(item =>
          flattenFunctionTools(item.body?.tools).map(tool => tool.name)))].sort();
        report.requestedModels = [...new Set(requests.map(item => item.body?.model).filter(value => typeof value === 'string'))].sort();
        report.customModelObservedInRequest = report.requestedModels.includes(model);
        report.configurationParsed = true;

        assert.equal(body.model, model, 'CLI did not send the configured custom model.');
        const toolOutputItems = (Array.isArray(body.input) ? body.input : [])
          .filter(item => item?.type === 'function_call_output');
        const associatedOutput = toolOutputItems.find(item => item.call_id === callId
          && JSON.stringify(item.output ?? '').includes(toolOutput));

        let output;
        if (associatedOutput) {
          report.toolOutputAssociatedWithCall = true;
          output = [{
            id: `msg_${nonce}_final`,
            type: 'message',
            role: 'assistant',
            status: 'completed',
            content: [{ type: 'output_text', text: finalText, annotations: [] }],
          }];
        } else if (requests.length === 1) {
          const visibleTools = flattenFunctionTools(body.tools);
          const tool = visibleTools.find(item => item.name === toolName);
          assert(tool, 'The custom-provider request did not expose Codex exec_command.');
          const properties = tool.parameters?.properties ?? {};
          const commandProperty = Object.hasOwn(properties, 'cmd') ? 'cmd'
            : Object.hasOwn(properties, 'command') ? 'command'
              : null;
          assert(commandProperty, 'The exposed exec_command schema did not have a supported command argument.');
          report.execCommandSchemaProperties = Object.keys(properties).sort();
          callName = tool.name;
          report.toolCallName = callName;
          report.toolRequestObserved = true;
          const command = `Write-Output '${toolOutput}'`;
          const toolArguments = { [commandProperty]: command };
          report.fixtureCommand = command;
          output = [{
            id: `fc_${nonce}`,
            type: 'function_call',
            call_id: callId,
            name: callName,
            arguments: JSON.stringify(toolArguments),
            status: 'completed',
          }];
        } else {
          throw new Error('The follow-up request did not include the fixture tool result associated with the issued call_id.');
        }

        const response = {
          id: `resp_${nonce}_${requests.length}`,
          object: 'response',
          status: 'completed',
          model,
          output,
          usage: { input_tokens: 12, output_tokens: 3, total_tokens: 15 },
        };
        res.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-cache' });
        const send = event => res.write(`event: ${event.type}\ndata: ${JSON.stringify(event)}\n\n`);
        send({ type: 'response.created', response: { ...response, status: 'in_progress', output: [] } });
        for (const [index, item] of output.entries()) {
          send({ type: 'response.output_item.added', output_index: index, item });
          if (item.type === 'function_call') {
            send({ type: 'response.function_call_arguments.delta', output_index: index, item_id: item.id, delta: item.arguments });
            send({ type: 'response.function_call_arguments.done', output_index: index, item_id: item.id, arguments: item.arguments });
          } else {
            const text = item.content[0].text;
            send({ type: 'response.output_text.delta', output_index: index, item_id: item.id, content_index: 0, delta: text });
            send({ type: 'response.output_text.done', output_index: index, item_id: item.id, content_index: 0, text });
          }
          send({ type: 'response.output_item.done', output_index: index, item });
        }
        send({ type: 'response.completed', response });
        res.end();
      } catch (error) {
        stubError = String(error?.message ?? error);
        res.writeHead(400, { 'Content-Type': 'application/json' })
          .end(JSON.stringify({ error: { message: 'Local fixture rejected the request.', type: 'invalid_request_error' } }));
      }
    });
    await new Promise((resolveListen, rejectListen) => {
      server.once('error', rejectListen);
      server.listen(0, '127.0.0.1', resolveListen);
    });
    const port = server.address().port;

    const config = [
      `model = ${JSON.stringify(model)}`,
      'model_provider = "llm_gateway"',
      `model_catalog_json = ${JSON.stringify(catalogPath)}`,
      'approval_policy = "never"',
      'sandbox_mode = "danger-full-access"',
      '[features]',
      'plugins = false',
      '[model_providers.llm_gateway]',
      'name = "LLM Gateway fixture"',
      `base_url = ${JSON.stringify(`http://127.0.0.1:${port}/v1`)}`,
      'wire_api = "responses"',
      '[model_providers.llm_gateway.auth]',
      'command = "powershell.exe"',
      `args = ${JSON.stringify(['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', authScript])}`,
    ].join('\n') + '\n';
    assert(!/^\s*requires_openai_auth\s*=/m.test(config), 'Fixture must omit requires_openai_auth.');
    assert(!/^\s*env_key\s*=/m.test(config), 'Fixture must omit env_key.');
    writeFileSync(join(home, 'config.toml'), config, 'utf8');
    report.configurationWritten = true;
    report.authCommand = 'powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File <temporary auth.ps1>';
    report.requiresOpenAiAuthConfigured = false;
    report.envKeyConfigured = false;

    const execution = await runCli(cli, home, env,
      `Use the ${toolName} tool once with the command Write-Output '${toolOutput}', then return exactly ${finalText}.`);
    report.executionExitCode = execution.code;
    report.executionTimedOut = execution.timedOut;
    report.finalTextObserved = execution.stdout.includes(finalText);
    report.inputTypes = collectInputTypes(requests);
    report.include = collectIncludes(requests);
    report.requestsReasoningEncryptedContent = report.include.includes('reasoning.encrypted_content');
    report.requestsOutputEncryptedContent = report.include.includes('output.encrypted_content');
    report.encryptedStateObservedInInput = requests.some(item =>
      allValues(item.body?.input, 'encrypted_content').some(value => typeof value === 'string' && value.length > 0));

    // Store only redacted CLI streams; the fixture bearer is never written to
    // stdout, stderr, or report.json.
    writeFileSync(join(root, 'codex.stdout.log'), redacted(execution.stdout), 'utf8');
    writeFileSync(join(root, 'codex.stderr.log'), redacted(execution.stderr), 'utf8');
    if (stubError) report.error = `local stub: ${stubError}`;
    if (execution.timedOut) report.error ??= `Codex CLI timed out: ${redacted(execution.stderr).slice(-1200)}`;
    if (execution.code !== 0) report.error ??= `Codex CLI exited ${execution.code}: ${redacted(execution.stderr).slice(-1200)}`;
    if (!report.authorizationMatchedFixture) report.error ??= 'One or more requests did not use the fixture bearer token.';
    if (!report.toolOutputAssociatedWithCall) report.error ??= 'No follow-up request carried the tool output with its issued call_id.';
    if (!report.finalTextObserved) report.error ??= 'The final sentinel text did not reach Codex CLI output.';
    report.ok = execution.code === 0
      && report.configurationParsed
      && report.authorizationMatchedFixture
      && report.toolRequestObserved
      && report.toolOutputAssociatedWithCall
      && report.finalTextObserved
      && !stubError;
    saveReport();
    console.log(JSON.stringify(report));
    if (!report.ok) process.exitCode = 1;
  } catch (error) {
    report.requestCount = requests.length;
    report.inputTypes = collectInputTypes(requests);
    report.include = collectIncludes(requests);
    report.requestsReasoningEncryptedContent = report.include.includes('reasoning.encrypted_content');
    report.requestsOutputEncryptedContent = report.include.includes('output.encrypted_content');
    report.availableToolNames = [...new Set(requests.flatMap(item =>
      flattenFunctionTools(item.body?.tools).map(tool => tool.name)))].sort();
    report.requestedModels = [...new Set(requests.map(item => item.body?.model).filter(value => typeof value === 'string'))].sort();
    report.customModelObservedInRequest = report.requestedModels.includes(model);
    report.configurationParsed ||= requests.length > 0;
    report.encryptedStateObservedInInput = requests.some(item =>
      allValues(item.body?.input, 'encrypted_content').some(value => typeof value === 'string' && value.length > 0));
    report.error = redacted(stubError ? `local stub: ${stubError}; ${error?.message ?? error}` : (error?.message ?? error));
    report.ok = false;
    saveReport();
    console.log(JSON.stringify(report));
    process.exitCode = 1;
  } finally {
    if (server) {
      server.closeAllConnections();
      await new Promise(resolveClose => server.close(resolveClose));
    }
  }
}
