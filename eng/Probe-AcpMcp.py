"""Read-only ACP stdio MCP startup probe."""
from __future__ import annotations

import json
import os
import pathlib
import subprocess
import sys
import threading
import time


def emit(message: dict) -> None:
    sys.stdout.write(json.dumps(message, separators=(",", ":")) + "\n")
    sys.stdout.flush()


def append_log(path: pathlib.Path, message: dict) -> None:
    with path.open("a", encoding="utf-8") as stream:
        stream.write(json.dumps(message, ensure_ascii=False) + "\n")


def run_mcp(marker: pathlib.Path) -> int:
    append_log(marker, {"event": "started", "pid": os.getpid()})
    for line in sys.stdin:
        try:
            request = json.loads(line)
        except json.JSONDecodeError:
            continue
        append_log(marker, {"direction": "received", "message": request})
        method = request.get("method")
        if "id" not in request:
            continue
        request_id = request["id"]
        if method == "initialize":
            params = request.get("params") or {}
            result = {
                "protocolVersion": params.get("protocolVersion", "2024-11-05"),
                "capabilities": {"tools": {"listChanged": False}},
                "serverInfo": {"name": "LLMGateway ACP MCP probe", "version": "1.0.0"},
            }
        elif method == "tools/list":
            result = {
                "tools": [
                    {
                        "name": "probe_echo",
                        "description": "Return the supplied text without side effects.",
                        "inputSchema": {
                            "type": "object",
                            "properties": {"text": {"type": "string"}},
                            "required": ["text"],
                            "additionalProperties": False,
                        },
                    }
                ]
            }
        elif method == "tools/call":
            arguments = (request.get("params") or {}).get("arguments") or {}
            result = {
                "content": [{"type": "text", "text": str(arguments.get("text", ""))}],
                "isError": False,
            }
        elif method == "ping":
            result = {}
        else:
            emit({"jsonrpc": "2.0", "id": request_id, "error": {"code": -32601, "message": "Method not found"}})
            continue
        response = {"jsonrpc": "2.0", "id": request_id, "result": result}
        emit(response)
        append_log(marker, {"direction": "sent", "message": response})
    return 0


def receive(process: subprocess.Popen[str], timeout: float) -> dict:
    result: list[dict] = []

    def read() -> None:
        line = process.stdout.readline() if process.stdout is not None else ""
        if line:
            result.append(json.loads(line))

    thread = threading.Thread(target=read, daemon=True)
    thread.start()
    thread.join(timeout)
    if not result:
        raise TimeoutError("ACP did not answer before the timeout")
    return result[0]


def run_driver(executable: pathlib.Path, profile: pathlib.Path, probe_root: pathlib.Path) -> int:
    profile.mkdir(parents=True, exist_ok=False)
    probe_root.mkdir(parents=True, exist_ok=True)
    marker = probe_root / "mcp-events.jsonl"
    log_path = probe_root / "acp.log"
    command = [
        str(executable),
        "acp",
        "--gemini-dir",
        str(profile),
        "--include-default-customizations=false",
        "--disable-telemetry",
        "--log-file",
        str(log_path),
    ]
    process = subprocess.Popen(
        command,
        cwd=probe_root,
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        encoding="utf-8",
        creationflags=0x08000000 if sys.platform == "win32" else 0,
    )
    try:
        assert process.stdin is not None
        initialize = {
            "jsonrpc": "2.0",
            "id": 1,
            "method": "initialize",
            "params": {
                "protocolVersion": 1,
                "clientCapabilities": {},
                "clientInfo": {"name": "LLMGateway ACP MCP probe", "version": "0.73.0"},
            },
        }
        process.stdin.write(json.dumps(initialize) + "\n")
        process.stdin.flush()
        initialized = receive(process, 30)
        session_new = {
            "jsonrpc": "2.0",
            "id": 2,
            "method": "session/new",
            "params": {
                "cwd": str(probe_root),
                "mcpServers": [
                    {
                        "name": "llm-gateway-probe",
                        "command": sys.executable,
                        "args": [str(pathlib.Path(__file__).resolve()), "--mcp", str(marker)],
                        "env": [],
                    }
                ],
            },
        }
        process.stdin.write(json.dumps(session_new) + "\n")
        process.stdin.flush()
        session = receive(process, 30)
        time.sleep(0.25)
        print(
            json.dumps(
                {
                    "initialize": initialized,
                    "sessionNew": session,
                    "mcpStarted": marker.exists(),
                    "mcpEventCount": marker.read_text(encoding="utf-8").count("\n") if marker.exists() else 0,
                },
                ensure_ascii=False,
            )
        )
        return 0 if "result" in session else 1
    finally:
        process.kill()
        process.wait(timeout=5)


def main(argv: list[str]) -> int:
    if len(argv) == 3 and argv[1] == "--mcp":
        return run_mcp(pathlib.Path(argv[2]))
    if len(argv) != 4:
        print(__doc__, file=sys.stderr)
        return 2
    return run_driver(pathlib.Path(argv[1]), pathlib.Path(argv[2]), pathlib.Path(argv[3]))


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))