#!/usr/bin/env python3
"""Local stdio MCP for development in one explicitly authorized folder."""

import argparse
import json
import os
from pathlib import Path
import subprocess
import sys

from dev_workspace import Workspace


VERSIONS = ("2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05")
STRING = {"type": "string"}
LINE = {"type": "integer", "minimum": 1}


def tool(name, description, properties, required=()):
    return {"name": name, "description": description,
            "inputSchema": {"type": "object", "properties": properties,
                            "required": list(required), "additionalProperties": False}}


TOOLS = [
    tool("dev_list", "List one directory in the authorized workspace; use '.' for its root.", {"directory": STRING}),
    tool("dev_read", "Read numbered lines from a workspace-relative UTF-8 source file, up to 100 lines.",
         {"path": STRING, "start": LINE, "count": {**LINE, "maximum": 100}}, ("path",)),
    tool("dev_search", "Case-sensitive literal search over bounded workspace files. Returns excerpts and locations.",
         {"directory": STRING, "query": STRING}, ("query",)),
]


def error(code, **details):
    return {"status": "error", "code": code, **details}


def run_process(root, command, timeout=180):
    # Do not inherit provider keys or include raw process output in tool results.
    env = {key: value for key, value in os.environ.items() if key.upper() in {
        "SYSTEMROOT", "WINDIR", "PATH", "PATHEXT", "TEMP", "TMP", "USERPROFILE",
        "LOCALAPPDATA", "APPDATA", "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMDATA",
    }}
    env.update(DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1",
               MSBUILDDISABLENODEREUSE="1", DOTNET_CLI_USE_MSBUILD_SERVER="0")
    quiet = dict(stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                 creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        with subprocess.Popen(command, cwd=root, env=env, **quiet) as child:
            try:
                code = child.wait(timeout=timeout)
                return {"status": "passed", "exit_code": code} if code == 0 else error("task_failed", exit_code=code)
            except subprocess.TimeoutExpired:
                taskkill = Path(os.environ["SystemRoot"]) / "System32/taskkill.exe"
                try:
                    cleanup = subprocess.run([taskkill, "/PID", str(child.pid), "/T", "/F"], timeout=10, **quiet)
                    child.wait(timeout=5)
                    return error("timed_out" if cleanup.returncode == 0 else "cleanup_failed")
                except (OSError, subprocess.TimeoutExpired):
                    child.kill()
                    return error("cleanup_failed")
    except OSError:
        return error("launch_failed")


def invoke(workspace, name, args):
    try:
        if name == "dev_list" and set(args) <= {"directory"}:
            return workspace.listing(args.get("directory", "."))
        if name == "dev_search" and "query" in args and set(args) <= {"directory", "query"}:
            return workspace.search(args.get("directory", "."), args["query"])
        if name == "dev_read" and "path" in args and set(args) <= {"path", "start", "count"}:
            start, count = args.get("start", 1), args.get("count", 40)
            if type(start) is int and start >= 1 and type(count) is int and 1 <= count <= 100:
                lines = workspace.text(args["path"])
                result = []
                for index, text in enumerate(lines[start - 1:start - 1 + count], start):
                    result.append({"line": index, "text": text[:240], "truncated": len(text) > 240})
                return {"lines": result, "total_lines": len(lines), "has_more": start - 1 + len(result) < len(lines)}
        if name == "dev_run" and set(args) == {"task"}:
            task = args["task"]
            if isinstance(task, str) and task in workspace.tasks:
                return {"task": task, **run_process(workspace.root, workspace.tasks[task])}
    except (OSError, ValueError):
        return error("workspace_path_or_input_unavailable")
    return error("unknown_tool_or_invalid_arguments")


def failure(request_id, code, message):
    return {"jsonrpc": "2.0", "id": request_id, "error": {"code": code, "message": message}}


class Session:
    def __init__(self, workspace):
        self.workspace = workspace
        self.tools = list(TOOLS)
        if workspace.tasks:
            self.tools.append(tool("dev_run", "Run an operator-approved task as a fixed command. Tasks may write files.",
                                   {"task": {**STRING, "enum": sorted(workspace.tasks)}}, ("task",)))
        self.version = None
        self.ready = False

    def handle(self, request):
        if (not isinstance(request, dict) or request.get("jsonrpc") != "2.0"
                or not isinstance(request.get("method"), str)
                or ("id" in request and type(request["id"]) not in (str, int))):
            return failure(None, -32600, "Invalid Request")
        method, params = request["method"], request.get("params", {})
        if "id" not in request:
            if method == "notifications/initialized" and self.version is not None and isinstance(params, dict):
                self.ready = True
            return None
        request_id = request["id"]
        if not isinstance(params, dict):
            return failure(request_id, -32602, "Invalid params")
        if method == "initialize" and self.version is None:
            version = params.get("protocolVersion")
            if not isinstance(version, str):
                return failure(request_id, -32602, "Invalid protocol version")
            self.version = version if version in VERSIONS else VERSIONS[0]
            result = {"protocolVersion": self.version, "capabilities": {"tools": {}},
                      "serverInfo": {"name": "llmgateway-dev", "version": "0.2.0"}}
        elif method == "ping":
            result = {}
        elif not self.ready:
            return failure(request_id, -32002, "Session not initialized")
        elif method == "tools/list":
            result = {"tools": self.tools}
        elif method == "tools/call":
            name, args = params.get("name"), params.get("arguments", {})
            if not any(name == item["name"] for item in self.tools) or not isinstance(args, dict):
                return failure(request_id, -32602, "Invalid tool or arguments")
            outcome = invoke(self.workspace, name, args)
            result = {"isError": outcome.get("status") == "error",
                      "content": [{"type": "text", "text": json.dumps(outcome)}]}
        else:
            return failure(request_id, -32601, "Method not found")
        return {"jsonrpc": "2.0", "id": request_id, "result": result}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", required=True, help="Explicitly authorized development directory.")
    parser.add_argument("--tasks", help="Optional operator-authored JSON with approved task argument vectors.")
    options = parser.parse_args()
    if options.tasks and os.name != "nt":
        parser.error("The optional task runner requires Windows.")
    try:
        workspace = Workspace(options.root, options.tasks)
    except (OSError, ValueError, RecursionError):
        parser.error("Invalid development root or approved task configuration.")
    session = Session(workspace)
    limit = 65536
    while frame := sys.stdin.buffer.readline(limit + 1):
        if len(frame) > limit:
            print(json.dumps(failure(None, -32700, "Frame too large")), flush=True)
            return 1
        try:
            request = json.loads(frame.decode("utf-8"))
        except (ValueError, RecursionError):
            reply = failure(None, -32700, "Parse error")
        else:
            reply = session.handle(request)
        if reply is not None:
            print(json.dumps(reply), flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
