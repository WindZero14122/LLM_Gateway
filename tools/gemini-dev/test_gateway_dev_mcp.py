import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

from gateway_dev_mcp import Session, invoke, summarize_trx


def request(method, params=None, request_id=1):
    value = {"jsonrpc": "2.0", "method": method, "params": params or {}}
    if request_id is not None:
        value["id"] = request_id
    return value


def handshake():
    return [request("initialize", {"protocolVersion": "2025-06-18"}),
            request("notifications/initialized", request_id=None)]


class GatewayDevMcpTests(unittest.TestCase):
    def test_handshake_and_isolation(self):
        session = Session()
        self.assertEqual(-32002, session.handle(request("tools/list"))["error"]["code"])
        initialize, initialized = handshake()
        self.assertEqual("2025-06-18", session.handle(initialize)["result"]["protocolVersion"])
        self.assertIsNone(session.handle(initialized))
        tools = session.handle(request("tools/list"))["result"]["tools"]
        self.assertEqual({"gateway_project_gate", "gateway_protocol_smoke"}, {tool["name"] for tool in tools})
        self.assertFalse(Session().ready)

    @patch("gateway_dev_mcp.run_process")
    def test_rejects_command_strings_paths_and_extra_parameters(self, runner):
        for name, args in [("shell", {}), ("gateway_project_gate", {"cwd": "C:/"}),
                           ("gateway_protocol_smoke", {"suite": "mcp|FullyQualifiedName~Other"}),
                           ("gateway_protocol_smoke", {"suite": []}),
                           ("gateway_protocol_smoke", {"suite": "mcp", "filter": "abc"})]:
            self.assertEqual("unknown_tool_or_invalid_arguments", invoke(name, args)["code"])
        runner.assert_not_called()

    @patch("gateway_dev_mcp.run_process", return_value={"exit_code": 0})
    def test_zero_exit_without_report_is_an_error(self, runner):
        result = invoke("gateway_protocol_smoke", {"suite": "gemini"})
        self.assertEqual("test_report_unavailable", result["code"])
        command = runner.call_args.args[0]
        self.assertIn("--no-build", command)
        self.assertIn("--no-restore", command)
        self.assertIn("FullyQualifiedName~LLMGateway.Tests.GeminiTextProtocolTests.", command[command.index("--filter") + 1])

    def test_reports_counts_without_raw_logs_and_rejects_empty_runs(self):
        with tempfile.TemporaryDirectory() as directory:
            report = Path(directory) / "run.trx"
            for total, executed, passed, failed, code, expected in [
                (5, 4, 4, 0, 0, "passed"), (2, 2, 1, 1, 1, "tests_not_passed"),
                (1, 1, 1, 0, 1, "tests_not_passed"), (0, 0, 0, 0, 0, "no_tests_executed"),
                (1, 2, 2, 0, 0, "test_report_unavailable"),
            ]:
                report.write_text(f'<TestRun xmlns="urn:trx"><ResultSummary><Counters total="{total}" '
                                  f'executed="{executed}" passed="{passed}" failed="{failed}"/>'
                                  '<Output>private fixture content</Output></ResultSummary></TestRun>', encoding="utf-8")
                summary = summarize_trx(report, code)
                self.assertEqual(expected, summary.get("code", summary["status"]))
                self.assertNotIn("private fixture content", json.dumps(summary))

    @unittest.skipUnless(sys.platform == "win32", "live Windows tool host")
    def test_real_stdio_handshake_and_gate(self):
        frames = [*handshake(), request("tools/list", request_id=2),
                  request("tools/call", {"name": "gateway_project_gate"}, 3)]
        completed = subprocess.run([sys.executable, str(Path(__file__).with_name("gateway_dev_mcp.py"))],
                                   input="".join(json.dumps(frame) + "\n" for frame in frames),
                                   capture_output=True, text=True, check=True, timeout=125)
        replies = [json.loads(line) for line in completed.stdout.splitlines()]
        self.assertEqual([1, 2, 3], [reply["id"] for reply in replies])
        outcome = replies[-1]["result"]
        self.assertFalse(outcome["isError"], outcome)
        self.assertEqual("passed", json.loads(outcome["content"][0]["text"])["status"])


if __name__ == "__main__":
    unittest.main()
