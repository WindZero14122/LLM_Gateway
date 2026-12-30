#!/usr/bin/env python3
"""Local stdio MCP for fixed, noninteractive LLM Gateway development checks."""

import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
TESTS = "tests/LLMGateway.Tests/LLMGateway.Tests.csproj"
GATE = "eng/Validate-Project.ps1"
VERSIONS = ("2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05")
SUITES = {
    "mcp": ("McpEndpointTests",),
    "gemini": ("GeminiTextProtocolTests", "AntigravityProtocolAdapterTests"),
    "compatibility": ("ResponsesEndpointTests", "AnthropicMessagesEndpointTests"),
}
TOOLS = [
    {"name": "gateway_project_gate", "description": "Run the source checkout's version and project metadata gate. Does not build or install.",
     "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False}},
    {"name": "gateway_protocol_smoke", "description": "Run an allowlisted local Release suite with existing build artifacts. MCP and compatibility use isolated hosts; Gemini tests adapters, not the live provider. Does not restore, build, or use live settings.",
     "inputSchema": {"type": "object", "required": ["suite"], "additionalProperties": False,
                     "properties": {"suite": {"type": "string", "enum": list(SUITES)}}}},
]


def error(code, **details):
    return {"status": "error", "code": code, **details}


def run_process(command, timeout):
    executable = shutil.which(command[0])
    if not executable:
        return error("dependency_missing", dependency=command[0])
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
        with subprocess.Popen([executable, *command[1:]], cwd=ROOT, env=env, **quiet) as child:
            try:
                return {"exit_code": child.wait(timeout=timeout)}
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
        return error("launch_failed", dependency=command[0])


def summarize_trx(path, exit_code):
    try:
        if path.stat().st_size > 8 * 1024 * 1024:
            return error("test_report_too_large", exit_code=exit_code)
        counters = ET.parse(path).find("./{*}ResultSummary/{*}Counters")
        counts = {key: int(counters.attrib[key]) for key in ("total", "executed", "passed", "failed")}
        if min(counts.values()) < 0 or not counts["total"] >= counts["executed"] >= counts["passed"] + counts["failed"]:
            raise ValueError("invalid counters")
    except (AttributeError, KeyError, OSError, ValueError, ET.ParseError):
        return error("test_report_unavailable", exit_code=exit_code,
                     hint="Build Release tests in this checkout first. Run dotnet test locally for details.")
    if not counts["executed"]:
        return error("no_tests_executed", exit_code=exit_code, **counts)
    if exit_code or counts["failed"] or counts["passed"] != counts["executed"]:
        return error("tests_not_passed", exit_code=exit_code, **counts)
    return {"status": "passed", "exit_code": exit_code, **counts}


def invoke(name, args):
    if name == "gateway_project_gate" and args == {}:
        outcome = run_process(["pwsh.exe", "-NoProfile", "-NonInteractive", "-File", GATE], 90)
        if outcome.get("exit_code") == 0:
            return {"status": "passed", **outcome}
        if "exit_code" in outcome:
            return error("gate_failed", **outcome, hint="Run eng/Validate-Project.ps1 locally for details.")
        return outcome
    if name == "gateway_protocol_smoke" and set(args) == {"suite"}:
        suite = args["suite"]
        if isinstance(suite, str) and suite in SUITES:
            test_filter = "|".join(f"FullyQualifiedName~LLMGateway.Tests.{item}." for item in SUITES[suite])
            try:
                with tempfile.TemporaryDirectory(prefix="gateway-dev-mcp-") as output:
                    outcome = run_process(["dotnet.exe", "test", TESTS, "-c", "Release", "--no-build",
                                           "--no-restore", "-m:1", "--filter", test_filter,
                                           "--results-directory", output, "--logger", "trx;LogFileName=run.trx"], 180)
                    if "exit_code" in outcome:
                        outcome = summarize_trx(Path(output) / "run.trx", outcome["exit_code"])
                    return {"suite": suite, **outcome}
            except OSError:
                return error("test_artifacts_unavailable")
    return error("unknown_tool_or_invalid_arguments")


def failure(request_id, code, message):
    return {"jsonrpc": "2.0", "id": request_id, "error": {"code": code, "message": message}}


class Session:
    def __init__(self):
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
                      "serverInfo": {"name": "llmgateway-dev", "version": "0.1.0"}}
        elif method == "ping":
            result = {}
        elif not self.ready:
            return failure(request_id, -32002, "Session not initialized")
        elif method == "tools/list":
            result = {"tools": TOOLS}
        elif method == "tools/call":
            name, args = params.get("name"), params.get("arguments", {})
            if name not in ("gateway_project_gate", "gateway_protocol_smoke") or not isinstance(args, dict):
                return failure(request_id, -32602, "Invalid tool or arguments")
            outcome = invoke(name, args)
            result = {"isError": outcome["status"] != "passed",
                      "content": [{"type": "text", "text": json.dumps(outcome)}]}
        else:
            return failure(request_id, -32601, "Method not found")
        return {"jsonrpc": "2.0", "id": request_id, "result": result}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run", choices=["gate", *SUITES], help="Run one check without an MCP client.")
    options = parser.parse_args()
    if os.name != "nt" or not (ROOT / GATE).is_file() or not (ROOT / TESTS).is_file():
        parser.error("Requires a Windows LLM Gateway source checkout.")
    if options.run:
        outcome = (invoke("gateway_project_gate", {}) if options.run == "gate"
                   else invoke("gateway_protocol_smoke", {"suite": options.run}))
        print(json.dumps(outcome))
        return 0 if outcome["status"] == "passed" else 1
    session = Session()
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
