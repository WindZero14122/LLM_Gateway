from http.server import BaseHTTPRequestHandler, HTTPServer
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from threading import Thread
import unittest


ENTRY = Path(__file__).with_name("gateway_dev.py").resolve()


class GatewayDevTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.base = Path(temporary.name)
        self.root = self.base / "generic project"
        self.root.mkdir()
        self.enabled = True
        self.http_status = 200
        case = self

        class StatusHandler(BaseHTTPRequestHandler):
            def do_GET(self):
                if self.path != "/local/gemini-dev/status":
                    self.send_error(404)
                    return
                self.send_response(case.http_status)
                self.end_headers()
                self.wfile.write(json.dumps({"protocol": "llm-gateway-gemini-dev-v1",
                                             "enabled": case.enabled}).encode("ascii"))

            def log_message(self, *args):
                pass

        server = HTTPServer(("127.0.0.1", 0), StatusHandler)
        self.port = str(server.server_port)
        thread = Thread(target=server.serve_forever, kwargs={"poll_interval": 0.01}, daemon=True)
        thread.start()
        self.addCleanup(server.server_close)
        self.addCleanup(thread.join)
        self.addCleanup(server.shutdown)

    def call(self, *args):
        result = subprocess.run([sys.executable, "-B", str(ENTRY), "--gateway-port", self.port, *args], cwd=self.base,
                                capture_output=True, text=True, timeout=25)
        self.assertEqual("", result.stderr)
        return result.returncode, json.loads(result.stdout)

    def report(self, filename, text):
        (self.root / filename).write_text(text, encoding="utf-8")
        return self.call("test-report", "--root", str(self.root), "--path", filename)

    def test_probe(self):
        self.assertEqual((0, {"tool": "gateway-dev", "status": "ok", "challenge": "desktop-Q72"}),
                         self.call("probe", "--challenge", "desktop-Q72"))
        self.assertEqual(2, self.call("probe", "--challenge", "not a token")[0])

    def test_gate_is_checked_each_time_and_precedes_workspace_access(self):
        self.assertEqual(0, self.call("probe", "--challenge", "gate-open")[0])
        self.enabled = False
        expected = (2, {"status": "error", "code": "gemini_dev_disabled"})
        self.assertEqual(expected, self.call("probe", "--challenge", "gate-closed"))
        self.assertEqual(expected, self.call("git-status", "--root", str(self.root / "missing")))
        self.enabled = True
        self.assertEqual(0, self.call("probe", "--challenge", "gate-reopened")[0])

    def test_gateway_must_return_valid_status_without_redirects(self):
        self.enabled = "true"
        expected = (2, {"status": "error", "code": "gemini_dev_gateway_unavailable"})
        self.assertEqual(expected, self.call("probe", "--challenge", "bad-response"))
        self.enabled = True
        for self.http_status in (302, 404, 503):
            with self.subTest(status=self.http_status):
                self.assertEqual(expected, self.call("probe", "--challenge", "bad-http-status"))

    def test_workspace_navigation_and_boundary(self):
        (self.root / "src folder").mkdir()
        (self.root / "src folder" / "main.py").write_text("first\n  MARK\nthird\n", encoding="utf-8")
        (self.root / ".env.test").write_text("MARK", encoding="utf-8")
        (self.root / "node_modules").mkdir()
        (self.root / "node_modules" / "vendor.py").write_text("MARK", encoding="utf-8")
        (self.base / "outside.py").write_text("MARK", encoding="utf-8")

        def call(command, *args):
            return self.call(command, "--root", str(self.root), *args)

        self.assertEqual((0, {"status": "ok", "entries": [{"name": "src folder", "kind": "directory"}],
                              "truncated": False}), call("workspace-list"))
        self.assertEqual((0, {"status": "ok", "paths": ["src folder/main.py"], "truncated": False,
                              "skipped_entries": 0}), call("workspace-find", "--pattern", "*.py"))
        self.assertEqual((0, {"status": "ok", "matches": [{"path": "src folder/main.py", "line": 2,
                          "column": 3, "excerpt": "  MARK"}], "truncated": False, "skipped_files": 0}),
                         call("workspace-search", "--query", "MARK"))
        self.assertEqual((0, {"status": "ok", "lines": [{"line": 2, "text": "  MARK", "truncated": False}],
                              "total_lines": 3, "has_more": True}),
                         call("workspace-read", "--path", "src folder/main.py", "--start", "2", "--count", "1"))
        for command, args in (("workspace-read", ("--path", ".env.test")),
                              ("workspace-read", ("--path", "../outside.py")),
                              ("workspace-read", ("--path", "src folder/main.py", "--count", "101")),
                              ("workspace-find", ("--pattern", "../*.py"))):
            with self.subTest(command=command, args=args):
                self.assertEqual((2, {"status": "error", "code": "input_or_workspace_unavailable"}),
                                 call(command, *args))

    def test_workspace_find_reports_limit(self):
        for index in range(101):
            (self.root / f"file{index}.txt").touch()
        code, result = self.call("workspace-find", "--root", str(self.root), "--pattern", "*.txt")
        self.assertEqual(0, code)
        self.assertTrue(result["truncated"])
        self.assertEqual(100, len(result["paths"]))

    @unittest.skipUnless(shutil.which("git"), "Git required for Git integration test")
    def test_git_diff_three_scopes_and_text_boundaries(self):
        def git(*args):
            return subprocess.run(["git", *args], cwd=self.root, check=True, capture_output=True, timeout=15).stdout

        def diff(path, scope, *args):
            return self.call("git-diff", "--root", str(self.root), "--path", path, "--scope", scope, *args)

        git("init", "--initial-branch=fixture")
        source = self.root / "source [x].py"
        secret = self.root / ".env.test"
        binary = self.root / "picture.bin"
        for path, content in ((source, b"value = 1\n"), (secret, b"old\n"), (binary, b"\0old")):
            path.write_bytes(content)
        git("add", "-f", "--", source.name, secret.name, binary.name)
        commit = ("-c", "user.email=test@example.invalid", "-c", "user.name=Test", "-c", "commit.gpgsign=false",
                  "commit", "-m")
        git(*commit, "start")
        base = git("rev-parse", "HEAD").decode().strip()
        source.write_bytes(b"value = 2\n")
        git("add", "--", source.name)
        git(*commit, "committed change")
        source.write_bytes(b"value = 3\n")
        git("add", "--", source.name)
        source.write_bytes(b"value = 4\n")
        secret.write_bytes(b"DO NOT RETURN\n")
        binary.write_bytes(b"\0new")
        initial_status = git("status", "--porcelain=v1", "-z")
        initial_index = (self.root / ".git/index").read_bytes()
        for scope, comparison, before, after, args in (
                ("committed", "base_to_head", 1, 2, ("--base", base)),
                ("staged", "head_to_index", 2, 3, ()),
                ("unstaged", "index_to_worktree", 3, 4, ())):
            with self.subTest(scope=scope):
                code, data = diff(source.name, scope, *args)
                self.assertEqual(0, code, data)
                self.assertEqual(comparison, data["comparison"])
                self.assertTrue(data["changed"])
                self.assertIn(f"-value = {before}\n+value = {after}\n", data["patch"])
                self.assertNotIn(secret.name, data["patch"])
        self.assertEqual((2, {"status": "error", "code": "input_or_workspace_unavailable"}),
                         diff(secret.name, "unstaged"))
        self.assertEqual((2, {"status": "error", "code": "git_patch_non_text_or_special_file"}),
                         diff(binary.name, "unstaged"))
        self.assertEqual((2, {"status": "error", "code": "invalid_git_diff_scope"}),
                         diff(source.name, "committed"))
        self.assertEqual(initial_index, (self.root / ".git/index").read_bytes())
        self.assertEqual(initial_status, git("status", "--porcelain=v1", "-z"))
        source.write_bytes(b"value = 3\n")
        self.assertFalse(diff(source.name, "unstaged")[1]["changed"])
        source.write_bytes(b"value = '" + b"a" * 17000 + b"'\n")
        self.assertEqual((2, {"status": "error", "code": "git_patch_output_limit"}),
                         diff(source.name, "unstaged"))

    @unittest.skipUnless(shutil.which("git"), "Git required for Git integration test")
    def test_git_rename_spaces_and_hidden_entries(self):
        def git(*args):
            subprocess.run(["git", *args], cwd=self.root, check=True, capture_output=True, timeout=15)

        git("init")
        (self.root / "old name.txt").write_text("fixture", encoding="utf-8")
        git("add", "old name.txt")
        git("-c", "user.email=test@example.invalid", "-c", "user.name=Test", "-c", "commit.gpgsign=false",
            "commit", "-m", "fixture")
        git("mv", "old name.txt", "new name.txt")
        (self.root / ".env.test").write_text("PRIVATE", encoding="utf-8")
        (self.root / "hello.c").write_text("int main(void) {}", encoding="utf-8")
        code, result = self.call("git-status", "--root", str(self.root))
        self.assertEqual(0, code)
        self.assertEqual(3, result["total_entries"])
        self.assertEqual(1, result["hidden_entries"])
        self.assertEqual([{"state": "R ", "path": "new name.txt", "previous_path": "old name.txt"},
                          {"state": "??", "path": "hello.c"}], result["entries"])

    def test_report_without_git_and_without_raw_output(self):
        code, result = self.report("check.xml", """<testsuites tests="3">
            <testsuite><testcase name="ok"/><testcase classname="Suite" name="bad">
            <failure message="SECRET">SECRET</failure></testcase>
            <testcase name="later"><skipped/></testcase><system-out>SECRET</system-out></testsuite></testsuites>""")
        self.assertEqual(1, code)
        self.assertEqual({"passed": 1, "failed": 1, "skipped": 1, "unknown": 0}, result["counts"])
        self.assertEqual(["Suite bad"], result["failed_tests"])
        self.assertNotIn("SECRET", json.dumps(result))

    def test_gtest_disabled_test_is_not_reported_as_passed(self):
        report = '<testsuites tests="1"><testsuite tests="1" disabled="1">' \
            '<testcase name="disabled_case" status="notrun" result="suppressed" />' \
            '</testsuite></testsuites>'
        code, result = self.report("disabled.xml", report)
        self.assertEqual((2, "inconclusive"), (code, result["status"]))
        self.assertEqual({"passed": 0, "failed": 0, "skipped": 1, "unknown": 0}, result["counts"])

        before = '<testsuite tests="1"><testcase name="disabled_case"/></testsuite>'
        code, result = self.compare(before, report)
        self.assertEqual((2, "inconclusive"), (code, result["status"]))
        self.assertEqual(["disabled_case"], result["changes"]["not_retested"]["tests"])

    def test_trx_namespace_and_failed_run_cannot_pass(self):
        code, result = self.report("check.trx", """<TestRun xmlns="urn:trx">
            <Results><UnitTestResult outcome="Passed" testName="good"/></Results>
            <ResultSummary outcome="Aborted"/></TestRun>""")
        self.assertEqual(2, code)
        self.assertEqual("trx", result["format"])
        self.assertEqual("inconclusive", result["status"])

    def test_trx_missing_results_are_not_a_success(self):
        code, result = self.report("check.trx", """<TestRun xmlns="urn:trx">
            <Results><UnitTestResult outcome="Passed" testName="good"/></Results>
            <ResultSummary outcome="Completed"><Counters total="2" passed="1" failed="0"/></ResultSummary></TestRun>""")
        self.assertEqual((2, "inconclusive"), (code, result["status"]))

    def test_trx_requires_completion_and_consistent_counters(self):
        body = '<Results><UnitTestResult outcome="Passed" testName="good"/></Results>'
        for summary, expected in (
            ('', (2, "inconclusive")),
            ('<ResultSummary outcome="Completed"><Counters total="1" passed="0" failed="1"/></ResultSummary>',
             (2, "inconclusive")),
            ('<ResultSummary outcome="Completed"><Counters total="1" passed="1" failed="0"/></ResultSummary>',
             (0, "passed")),
        ):
            with self.subTest(summary=summary):
                code, result = self.report("check.trx", f'<TestRun xmlns="urn:trx">{body}{summary}</TestRun>')
                self.assertEqual(expected, (code, result["status"]))

    def test_junit_nested_suite_with_omitted_results_is_inconclusive(self):
        code, result = self.report("nested.xml", '<testsuites><testsuite tests="2" failures="1">'
                                                '<testcase name="observed"/></testsuite></testsuites>')
        self.assertEqual((2, "inconclusive"), (code, result["status"]))

    def test_empty_mismatched_and_unsupported_reports(self):
        for data, expected in [("<testsuite/>", "no_test_cases"), ("<html/>", "unsupported_report_format"),
                               ("<!DOCTYPE testsuite><testsuite/>", "xml_declarations_not_allowed"),
                               ("<testsuite tests='2'><testcase/></testsuite>", None)]:
            with self.subTest(data=data):
                code, result = self.report("check.xml", data)
                self.assertEqual(2, code)
                self.assertEqual(expected, result.get("code"))
        (self.root / "utf16.xml").write_bytes("<testsuite/>".encode("utf-16-le"))
        self.assertEqual("report_must_be_utf8",
                         self.call("test-report", "--root", str(self.root), "--path", "utf16.xml")[1]["code"])

    def test_paths_outside_workspace_and_not_git_root(self):
        (self.base / "outside.xml").write_text("<testsuite><testcase/></testsuite>", encoding="utf-8")
        for path in ("../outside.xml", str(self.base / "outside.xml"), "missing.xml"):
            self.assertEqual(2, self.call("test-report", "--root", str(self.root), "--path", path)[0])
        self.assertEqual("not_git_root", self.call("git-status", "--root", str(self.root))[1]["code"])

    def compare(self, baseline, candidate):
        (self.root / "baseline.xml").write_text(baseline, encoding="utf-8")
        (self.root / "candidate.xml").write_text(candidate, encoding="utf-8")
        return self.call("test-compare", "--root", str(self.root), "--baseline", "baseline.xml",
                         "--candidate", "candidate.xml")

    def test_compare_classifies_regression_and_newly_observed_failure(self):
        fixtures = ENTRY.parent / "fixtures"
        code, result = self.call("test-compare", "--root", str(fixtures), "--baseline", "baseline.xml",
                                 "--candidate", "candidate.xml")
        self.assertEqual(1, code)
        self.assertEqual("failed", result["status"])
        self.assertEqual({"regressed": ["Calculator subtract"], "known_failed": ["Calculator round"],
                          "newly_observed_failed": ["Calculator modulo"], "unclassified_failed": [],
                          "fixed": ["Calculator add"], "not_retested": ["Calculator divide"]},
                         {key: value["tests"] for key, value in result["changes"].items()})
        self.assertTrue(result["incomplete"])
        self.assertNotIn("fixture private diagnostic", json.dumps(result))

    def test_compare_does_not_count_skipped_or_missing_as_fixed(self):
        baseline = '<testsuite><testcase name="a"><failure/></testcase><testcase name="b"/></testsuite>'
        code, result = self.compare(baseline, '<testsuite><testcase name="a"><skipped/></testcase>'
                                              '<testcase name="b"/></testsuite>')
        self.assertEqual((2, "inconclusive"), (code, result["status"]))
        self.assertEqual(0, result["changes"]["fixed"]["count"])
        self.assertEqual(["a"], result["changes"]["not_retested"]["tests"])

    def test_compare_cannot_pass_with_an_incomplete_nested_baseline(self):
        baseline = '<testsuites><testsuite tests="2"><testcase name="a"/></testsuite></testsuites>'
        code, result = self.compare(baseline, '<testsuite><testcase name="a"/></testsuite>')
        self.assertEqual((2, "inconclusive"), (code, result["status"]))

    def test_compare_complete_recovery_passes(self):
        code, result = self.compare('<testsuite failures="1"><testcase name="a"><failure/></testcase></testsuite>',
                                    '<testsuite><testcase name="a"/></testsuite>')
        self.assertEqual((0, "passed"), (code, result["status"]))
        self.assertEqual(["a"], result["changes"]["fixed"]["tests"])

    def test_compare_trx_completed_failed_baseline_can_show_recovery(self):
        def trx(outcome, passed, failed):
            return (f'<TestRun><Results><UnitTestResult testName="a" outcome="{outcome}"/></Results>'
                    f'<ResultSummary outcome="{outcome}"><Counters total="1" passed="{passed}" failed="{failed}"/>'
                    '</ResultSummary></TestRun>')

        code, result = self.compare(trx("Failed", 0, 1), trx("Passed", 1, 0))
        self.assertEqual((0, "passed"), (code, result["status"]))
        self.assertEqual(["a"], result["changes"]["fixed"]["tests"])

    def test_compare_treats_ambiguous_names_and_formats_as_errors(self):
        duplicate = '<testsuite><testcase name="a"/><testcase name="a"/></testsuite>'
        single = '<testsuite><testcase name="a"/></testsuite>'
        self.assertEqual("ambiguous_test_identity", self.compare(duplicate, single)[1]["code"])
        self.assertEqual("report_format_mismatch", self.compare(single, '<TestRun><Results>'
                         '<UnitTestResult testName="a" outcome="Passed"/></Results></TestRun>')[1]["code"])
        code, result = self.call("test-compare", "--root", str(self.root), "--baseline", "baseline.xml",
                                 "--candidate", "baseline.xml")
        self.assertEqual((2, "same_report"), (code, result["code"]))

    def test_compare_counts_all_cases_beyond_the_preview_limit(self):
        baseline = ''.join(f'<testcase name="case_{index}"/>' for index in range(65))
        candidate = baseline.replace('/>', '><failure/></testcase>')
        code, result = self.compare(f'<testsuite>{baseline}</testsuite>', f'<testsuite>{candidate}</testsuite>')
        self.assertEqual(1, code)
        self.assertEqual(65, result["changes"]["regressed"]["count"])
        self.assertEqual(60, len(result["changes"]["regressed"]["tests"]))
        self.assertTrue(result["truncated"])

    @unittest.skipUnless(shutil.which("git"), "Git required for combined workflow integration test")
    def test_review_check_combines_real_git_and_reports_without_changing_index(self):
        def git(*args):
            return subprocess.run(["git", *args], cwd=self.root, check=True, capture_output=True, timeout=15).stdout

        git("init")
        index_file = self.root / "calculator.py"
        index_file.write_text("value = 1\n", encoding="utf-8")
        git("add", "calculator.py")
        git("-c", "user.email=test@example.invalid", "-c", "user.name=Test", "-c", "commit.gpgsign=false",
            "commit", "-m", "fixture")
        base = git("rev-parse", "HEAD").decode().strip()
        index_file.write_text("value = 2\n", encoding="utf-8")
        git("add", "calculator.py")
        index_file.write_text("value = 3\n", encoding="utf-8")
        index = (self.root / ".git" / "index").read_bytes()
        fixtures = ENTRY.parent / "fixtures"
        code, result = self.call("review-check", "--root", str(self.root), "--base", base,
                                 "--reports-root", str(fixtures), "--baseline", "baseline.xml",
                                 "--candidate", "candidate.xml")
        self.assertEqual(1, code)
        self.assertEqual(base, result["git_review"]["committed"]["base_oid"])
        for mode in ("staged", "unstaged"):
            self.assertEqual([{"state": "M", "path": "calculator.py"}], result["git_review"][mode]["entries"])
        self.assertEqual(["Calculator subtract"], result["test_comparison"]["changes"]["regressed"]["tests"])
        self.assertEqual(index, (self.root / ".git" / "index").read_bytes())
        self.assertEqual("value = 3\n", index_file.read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
