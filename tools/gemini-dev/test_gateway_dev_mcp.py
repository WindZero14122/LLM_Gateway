import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

from dev_workspace import Workspace
from gateway_dev_mcp import Session, invoke


def request(method, params=None, request_id=1):
    value = {"jsonrpc": "2.0", "method": method, "params": params or {}}
    if request_id is not None:
        value["id"] = request_id
    return value


def handshake():
    return [request("initialize", {"protocolVersion": "2025-06-18"}),
            request("notifications/initialized", request_id=None)]


class GatewayDevMcpTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name) / "independent-project"
        self.root.mkdir()
        self.workspace = Workspace(self.root)
        (self.root / "hello.py").write_text("first\nsecond needle\n", encoding="utf-8")
        (self.root / ".env.local").write_text("private needle", encoding="utf-8")
        (self.root.parent / "outside.txt").write_text("outside needle", encoding="utf-8")

    def test_handshake_and_isolation(self):
        session = Session(self.workspace)
        self.assertEqual(-32002, session.handle(request("tools/list"))["error"]["code"])
        initialize, initialized = handshake()
        self.assertEqual("2025-06-18", session.handle(initialize)["result"]["protocolVersion"])
        self.assertIsNone(session.handle(initialized))
        tools = session.handle(request("tools/list"))["result"]["tools"]
        self.assertEqual({"dev_list", "dev_read", "dev_search"}, {tool["name"] for tool in tools})
        self.assertFalse(Session(self.workspace).ready)

    def test_defaults_and_source_locations(self):
        self.assertEqual([{"name": "hello.py", "kind": "file"}], invoke(self.workspace, "dev_list", {})["entries"])
        match = invoke(self.workspace, "dev_search", {"query": "needle"})["matches"]
        self.assertEqual([{"path": "hello.py", "line": 2, "column": 8, "excerpt": "second needle"}], match)
        snippet = invoke(self.workspace, "dev_read", {"path": "hello.py", "start": 2, "count": 1})
        self.assertEqual("second needle", snippet["lines"][0]["text"])

    def test_rejects_escape_private_files_and_special_paths(self):
        for path in ("../outside.txt", "..\\outside.txt", str(self.root / "hello.py"), "C:hello.py", ".env.local",
                     "hello.py:stream", "hello.py.", "CON", "hello~1.py"):
            with self.subTest(path=path):
                self.assertEqual("error", invoke(self.workspace, "dev_read", {"path": path})["status"])
        linked = self.root / "linked.txt"
        os.link(self.root.parent / "outside.txt", linked)
        self.assertEqual("error", invoke(self.workspace, "dev_read", {"path": "linked.txt"})["status"])
        self.assertEqual(1, len(invoke(self.workspace, "dev_search", {"query": "needle"})["matches"]))

    @patch("gateway_dev_mcp.run_process", return_value={"status": "passed", "exit_code": 0})
    def test_tasks_use_only_the_fixed_argv(self, runner):
        self.assertEqual("error", invoke(self.workspace, "dev_run", {"task": "test"})["status"])
        self.workspace.tasks = {"test": ["approved.exe", "-m", "unittest"]}
        self.assertEqual("error", invoke(self.workspace, "dev_run", {"task": "test", "args": ["other"]})["status"])
        runner.assert_not_called()
        self.assertEqual("passed", invoke(self.workspace, "dev_run", {"task": "test"})["status"])
        runner.assert_called_once_with(self.root.resolve(), self.workspace.tasks["test"])

    def test_search_and_read_caps(self):
        (self.root / "big.txt").write_text(("needle " + "a" * 250 + "\n") * 120, encoding="utf-8")
        search = invoke(self.workspace, "dev_search", {"query": "needle"})
        self.assertEqual(50, len(search["matches"]))
        self.assertTrue(search["truncated"])
        self.assertTrue(invoke(self.workspace, "dev_read", {"path": "big.txt"})["lines"][0]["truncated"])

    @unittest.skipUnless(sys.platform == "win32", "Windows task runner")
    def test_real_stdio_in_two_unrelated_workspaces(self):
        second = self.root.parent / "other-project"
        second.mkdir()
        (second / "package.json").write_text('{"name":"test-node-project"}', encoding="utf-8")
        entry = Path(__file__).with_name("gateway_dev_mcp.py").resolve()
        tasks = self.root.parent / "approved.json"
        tasks.write_text(json.dumps({"check": [sys.executable, "-c", "import pathlib; assert pathlib.Path('hello.py').is_file()"]}), encoding="utf-8")
        for root, filename in ((self.root, "hello.py"), (second, "package.json")):
            with self.subTest(root=root):
                command = [sys.executable, "-B", str(entry), "--root", str(root)]
                frames = [*handshake(), request("tools/list", request_id=2),
                          request("tools/call", {"name": "dev_read", "arguments": {"path": filename}}, 3)]
                if root == self.root:
                    command.extend(["--tasks", str(tasks)])
                    frames.append(request("tools/call", {"name": "dev_run", "arguments": {"task": "check"}}, 4))
                process = subprocess.run(command, cwd=self.root.parent,
                                         input="".join(json.dumps(frame) + "\n" for frame in frames),
                                         capture_output=True, text=True, check=True, timeout=25)
                replies = [json.loads(line) for line in process.stdout.splitlines()]
                self.assertEqual([frame["id"] for frame in frames if "id" in frame], [reply["id"] for reply in replies])
                self.assertFalse(replies[2]["result"]["isError"])
                if root == self.root:
                    self.assertFalse(replies[3]["result"]["isError"], replies[3])


if __name__ == "__main__":
    unittest.main()
