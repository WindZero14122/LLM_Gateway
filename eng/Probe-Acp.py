"""Read-only ACP initialize probe. No authenticate, session, or prompt is sent."""
import json, pathlib, subprocess, sys, threading, queue

executable, profile = sys.argv[1:3]
root = pathlib.Path(profile).resolve()
root.mkdir(parents=True, exist_ok=True)
p = subprocess.Popen([executable, 'acp', '--gemini-dir', str(root), '--disable-telemetry',
                      '--include-default-customizations=false', '--log-file', str(root / 'probe.log')],
                     cwd=root, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                     text=True, encoding='utf-8', creationflags=0x08000000 if sys.platform=='win32' else 0)
lines = queue.Queue()
threading.Thread(target=lambda: [lines.put(line) for line in p.stdout], daemon=True).start()
threading.Thread(target=lambda: [None for line in p.stderr], daemon=True).start()
try:
    p.stdin.write(json.dumps({'jsonrpc':'2.0','id':1,'method':'initialize','params':{
        'protocolVersion':1,'clientCapabilities':{},'clientInfo':{'name':'LLMGateway ACP probe','version':'0.72.0'}}})+'\n')
    p.stdin.flush()
    reply=json.loads(lines.get(timeout=30))
    print(json.dumps(reply,ensure_ascii=False))
finally:
    p.kill()
    p.wait(timeout=5)
