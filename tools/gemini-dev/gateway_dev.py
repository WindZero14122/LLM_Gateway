#!/usr/bin/env python3
"""Read-only development summaries for Gemini Desktop's native command tool."""

import argparse
from collections import Counter
from http.client import HTTPConnection, HTTPException
import json
import re
import xml.etree.ElementTree as ET

from dev_review import ReviewError, git_patch, git_review, workspace_git_reader
from dev_workspace import Workspace, visible


MAX_INPUT = 4 * 1024 * 1024
MAX_ITEMS = 60


class ToolError(ValueError):
    pass


def require_gateway_enabled(port):
    if not 1 <= port <= 65535:
        raise ToolError("invalid_gateway_port")
    connection = HTTPConnection("127.0.0.1", port, timeout=2)
    try:
        connection.request("GET", "/local/gemini-dev/status")
        with connection.getresponse() as response:
            if response.status != 200:
                raise ToolError("gemini_dev_gateway_unavailable")
            payload = response.read(1025)
            status = json.loads(payload) if len(payload) <= 1024 else None
    except (OSError, HTTPException, ValueError) as exc:
        raise ToolError("gemini_dev_gateway_unavailable") from exc
    finally:
        connection.close()
    if (not isinstance(status, dict) or status.get("protocol") != "llm-gateway-gemini-dev-v1"
            or type(status.get("enabled")) is not bool):
        raise ToolError("gemini_dev_gateway_unavailable")
    if not status["enabled"]:
        raise ToolError("gemini_dev_disabled")


def public_path(raw):
    path = raw.decode("utf-8", errors="replace")
    return path if all(visible(part) for part in path.rstrip("/").split("/")) else None


def git_status(workspace):
    read = workspace_git_reader(workspace)
    data = read("status", "--porcelain=v1", "-z", "--untracked-files=normal", "--ignore-submodules=all",
                failure="git_status_failed")
    if data and not data.endswith(b"\0"):
        raise ToolError("invalid_git_status")
    fields = iter(data.split(b"\0")[:-1])
    items, hidden, total = [], 0, 0
    for field in fields:
        if len(field) < 4 or field[2:3] != b" ":
            raise ToolError("invalid_git_status")
        state = field[:2].decode("ascii")
        path = public_path(field[3:])
        renamed = any(flag in state for flag in "RC")
        previous = public_path(next(fields, b"")) if renamed else None
        if renamed and previous == "":
            raise ToolError("invalid_git_status")
        total += 1
        if not path or (renamed and not previous):
            hidden += 1
        elif len(items) < MAX_ITEMS:
            item = {"state": state, "path": path}
            if previous:
                item["previous_path"] = previous
            items.append(item)
    return {"status": "ok", "total_entries": total, "hidden_entries": hidden,
            "entries": items, "truncated": total - hidden > len(items)}


def local_name(element):
    return element.tag.rsplit("}", 1)[-1]


def label(value):
    return " ".join(value.split())[:180]


def junit_cases(report):
    cases = []
    failed = 0
    incomplete = False
    stack = [(report, iter(report), 0, 0)]
    while stack:
        suite, children, previous_total, previous_failed = stack[-1]
        child = next(children, None)
        if child is None:
            stack.pop()
            total = len(cases) - previous_total
            incomplete |= (int(suite.get("tests", total)) != total
                           or int(suite.get("errors", 0)) + int(suite.get("failures", 0)) > failed - previous_failed)
        elif local_name(child) in {"testsuite", "testsuites"}:
            stack.append((child, iter(child), len(cases), failed))
        elif local_name(child) == "testcase" and local_name(suite) == "testsuite":
            tags = {local_name(node) for node in child}
            status = child.get("status", "").casefold()
            result = child.get("result", "").casefold()
            state = ("failed" if tags & {"failure", "error"} else
                     "skipped" if "skipped" in tags or status == "notrun" or result == "suppressed" else
                     "passed")
            cases.append((child, state))
            failed += state == "failed"
    return cases, incomplete


def trx_incomplete(report, total, outcomes):
    summaries = [node for node in report if local_name(node) == "ResultSummary"]
    if len(summaries) != 1:
        return True
    outcome = summaries[0].get("outcome", "").casefold()
    failed = any(outcomes[key] for key in ("failed", "error", "timeout", "aborted"))
    if (outcome not in {"passed", "completed", "failed"}
            or outcome == "passed" and failed or outcome == "failed" and not failed):
        return True
    counters = [node.attrib for node in summaries[0] if local_name(node) == "Counters"]
    if len(counters) != 1 or not {"total", "passed", "failed"} <= counters[0].keys():
        return True
    declared = counters[0]
    return (int(declared["total"]) != total
            or any(int(declared[key]) != outcomes[key.casefold()] for key in (
                "passed", "failed", "error", "timeout", "aborted", "notExecuted", "inconclusive", "notRunnable",
                "disconnected", "warning", "completed", "inProgress", "pending", "passedButRunAborted",
            ) if key in declared))


def load_report(workspace, path):
    with workspace.resolve(path).open("rb") as stream:
        data = stream.read(MAX_INPUT + 1)
    if len(data) > MAX_INPUT:
        raise ToolError("report_too_large")
    if b"\0" in data:
        raise ToolError("report_must_be_utf8")
    text = data.decode("utf-8-sig")
    if re.search(r"<!\s*(DOCTYPE|ENTITY)\b", text, re.IGNORECASE):
        raise ToolError("xml_declarations_not_allowed")
    report = ET.fromstring(text)
    kind = local_name(report)
    if kind not in {"testsuite", "testsuites", "TestRun"}:
        raise ToolError("unsupported_report_format")
    counts = dict(passed=0, failed=0, skipped=0, unknown=0)
    failures = []
    outcomes = {}
    trx_outcomes = Counter()
    ambiguous = 0
    if kind == "TestRun":
        cases = ((node, None) for parent in report if local_name(parent) == "Results"
                 for node in parent if local_name(node) == "UnitTestResult")
    else:
        cases, incomplete = junit_cases(report)
    for case, state in cases:
        if kind == "TestRun":
            outcome = case.get("outcome", "").casefold()
            trx_outcomes[outcome] += 1
            state = ({"passed": "passed", "failed": "failed", "error": "failed", "timeout": "failed",
                      "aborted": "failed", "notexecuted": "skipped", "skipped": "skipped"}
                     .get(outcome, "unknown"))
            identity = (case.get("testName", ""),)
        else:
            identity = (case.get("classname", ""), case.get("name", ""))
        if not identity[-1].strip() or identity in outcomes:
            ambiguous += 1
        outcomes[identity] = state
        counts[state] += 1
        if state == "failed" and len(failures) < MAX_ITEMS:
            failures.append(label(" ".join(identity)))
    total = sum(counts.values())
    if not total:
        raise ToolError("no_test_cases")
    if kind == "TestRun":
        incomplete = trx_incomplete(report, total, trx_outcomes)
    status = ("failed" if counts["failed"] else "inconclusive"
              if incomplete or counts["unknown"] or not counts["passed"] else "passed")
    summary = {"status": status, "format": "trx" if kind == "TestRun" else "junit", "total": total,
               "counts": counts, "failed_tests": failures, "incomplete": incomplete,
               "truncated": counts["failed"] > len(failures)}
    return summary, outcomes, ambiguous


def summarize_report(workspace, path):
    return load_report(workspace, path)[0]


def compare_reports(workspace, baseline, candidate):
    if workspace.resolve(baseline) == workspace.resolve(candidate):
        raise ToolError("same_report")
    before_summary, before, before_ambiguous = load_report(workspace, baseline)
    after_summary, after, after_ambiguous = load_report(workspace, candidate)
    if before_summary["format"] != after_summary["format"]:
        raise ToolError("report_format_mismatch")
    if before_ambiguous or after_ambiguous:
        raise ToolError("ambiguous_test_identity")

    categories = {key: {"count": 0, "tests": []} for key in (
        "regressed", "known_failed", "newly_observed_failed", "unclassified_failed", "fixed", "not_retested",
    )}

    def add(key, identity):
        group = categories[key]
        group["count"] += 1
        if len(group["tests"]) < MAX_ITEMS:
            group["tests"].append(label(" ".join(identity)))

    for identity, current in sorted(after.items()):
        previous = before.get(identity)
        if current == "failed":
            add({"passed": "regressed", "failed": "known_failed", None: "newly_observed_failed"}
                .get(previous, "unclassified_failed"), identity)
        elif previous == "failed" and current == "passed":
            add("fixed", identity)
    for identity, previous in sorted(before.items()):
        if previous in {"passed", "failed"} and after.get(identity) not in {"passed", "failed"}:
            add("not_retested", identity)
    incomplete = (before_summary["status"] == "inconclusive" or after_summary["status"] == "inconclusive"
                  or before_summary["incomplete"] or after_summary["incomplete"]
                  or before_summary["counts"]["unknown"] > 0 or after_summary["counts"]["unknown"] > 0
                  or categories["not_retested"]["count"] > 0 or categories["unclassified_failed"]["count"] > 0)
    status = "failed" if after_summary["counts"]["failed"] else "inconclusive" if incomplete else "passed"
    return {"status": status, "format": after_summary["format"], "incomplete": incomplete,
            "baseline_counts": before_summary["counts"], "candidate_counts": after_summary["counts"],
            "changes": categories, "truncated": any(group["count"] > len(group["tests"])
                                                    for group in categories.values())}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--gateway-port", type=int, default=8317, help="Local LLM Gateway port (default: 8317).")
    commands = parser.add_subparsers(dest="command", required=True)
    probe = commands.add_parser("probe", help="Verify this tool can be invoked.")
    probe.add_argument("--challenge", required=True)
    listing = commands.add_parser("workspace-list", help="List one workspace directory.")
    find = commands.add_parser("workspace-find", help="Find files recursively by case-sensitive filename glob.")
    search = commands.add_parser("workspace-search", help="Find case-sensitive literal text with line and column.")
    read = commands.add_parser("workspace-read", help="Read numbered UTF-8 lines from one file.")
    for operation in (listing, find, search, read):
        operation.add_argument("--root", required=True)
    for operation in (listing, find, search):
        operation.add_argument("--directory", default=".")
    find.add_argument("--pattern", required=True)
    search.add_argument("--query", required=True)
    read.add_argument("--path", required=True)
    read.add_argument("--start", type=int, default=1)
    read.add_argument("--count", type=int, default=40)
    status = commands.add_parser("git-status", help="Summarize staged, unstaged and untracked entries.")
    status.add_argument("--root", required=True)
    review = commands.add_parser("git-review", help="Separate staged, unstaged and optional committed changes.")
    review.add_argument("--root", required=True)
    review.add_argument("--base", help="Optional local branch name or full commit SHA for base-to-HEAD diff.")
    diff = commands.add_parser("git-diff", help="Read one tracked UTF-8 text patch without changing Git state.")
    diff.add_argument("--root", required=True)
    diff.add_argument("--path", required=True, help="Literal workspace-relative file path.")
    diff.add_argument("--scope", required=True, choices=("staged", "unstaged", "committed"))
    diff.add_argument("--base", help="Local branch or full commit SHA; required only for committed scope.")
    report = commands.add_parser("test-report", help="Summarize an existing JUnit XML or TRX report.")
    report.add_argument("--root", required=True)
    report.add_argument("--path", required=True, help="Report path relative to the connected project root.")
    compare = commands.add_parser("test-compare", help="Compare a baseline and candidate test report.")
    compare.add_argument("--root", required=True)
    compare.add_argument("--baseline", required=True, help="Baseline report path relative to the root.")
    compare.add_argument("--candidate", required=True, help="Candidate report path relative to the root.")
    check = commands.add_parser("review-check", help="Collect local Git review and test comparison together.")
    check.add_argument("--root", required=True, help="Selected Git worktree root.")
    check.add_argument("--base", help="Optional local branch name or full commit SHA for base-to-HEAD diff.")
    check.add_argument("--reports-root", help="Optional separately authorized directory for both reports.")
    check.add_argument("--baseline", required=True, help="Baseline report path relative to the reports root.")
    check.add_argument("--candidate", required=True, help="Candidate report path relative to the reports root.")
    args = parser.parse_args(argv)
    try:
        require_gateway_enabled(args.gateway_port)
        if args.command == "probe":
            if not re.fullmatch(r"[A-Za-z0-9_-]{1,40}", args.challenge):
                raise ToolError("invalid_challenge")
            result = {"status": "ok", "tool": "gateway-dev", "challenge": args.challenge}
        else:
            workspace = Workspace(args.root)
            if args.command == "workspace-list":
                result = {"status": "ok", **workspace.listing(args.directory)}
            elif args.command == "workspace-find":
                result = {"status": "ok", **workspace.find(args.directory, args.pattern)}
            elif args.command == "workspace-search":
                result = {"status": "ok", **workspace.search(args.directory, args.query)}
            elif args.command == "workspace-read":
                result = {"status": "ok", **workspace.read_lines(args.path, args.start, args.count)}
            elif args.command == "git-status":
                result = git_status(workspace)
            elif args.command == "git-review":
                result = git_review(workspace, args.base)
            elif args.command == "git-diff":
                result = git_patch(workspace, args.path, args.scope, args.base)
            elif args.command == "test-compare":
                result = compare_reports(workspace, args.baseline, args.candidate)
            elif args.command == "review-check":
                git = git_review(workspace, args.base)
                reports = Workspace(args.reports_root) if args.reports_root else workspace
                tests = compare_reports(reports, args.baseline, args.candidate)
                result = {"status": tests["status"], "git_review": git, "test_comparison": tests}
            else:
                result = summarize_report(workspace, args.path)
    except (ToolError, ReviewError) as exc:
        result = {"status": "error", "code": str(exc)}
    except (OSError, ValueError, ET.ParseError):
        result = {"status": "error", "code": "input_or_workspace_unavailable"}
    print(json.dumps(result))
    return {"ok": 0, "passed": 0, "failed": 1, "inconclusive": 2, "error": 2}[result["status"]]


if __name__ == "__main__":
    raise SystemExit(main())
