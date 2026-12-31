import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import dev_review
from dev_review import ReviewError, git_review, workspace_git_reader
from dev_workspace import Workspace


class ReviewFormatTests(unittest.TestCase):
    def test_nul_paths_and_item_limit(self):
        data = b"R100\0name\twith space.txt\0name\nwith newline.txt\0M\0later.txt\0"
        with patch.object(dev_review, "MAX_ITEMS", 1):
            result = dev_review._summary(data, "base_to_head")
        self.assertEqual([{"state": "R", "previous_path": "name\twith space.txt",
                           "path": "name\nwith newline.txt"}], result["entries"])
        self.assertEqual(2, result["total_entries"])
        self.assertEqual(0, result["hidden_entries"])
        self.assertTrue(result["truncated"])
        self.assertEqual(result, json.loads(json.dumps(result)))

    def test_malformed_output_fails(self):
        for output in (b"M\0no terminator", b"R100\0only one path\0", b"M\0\0", b"??\0path\0"):
            with self.subTest(output=output), self.assertRaisesRegex(ReviewError, "^invalid_git_review_output$"):
                dev_review._summary(output, "head_to_index")

    def test_unreadable_or_excluded_paths_count_as_hidden(self):
        data = (b"M\0sub/.SSH/hidden\0M\0nested/.env.local \0M\0foo\\.aws\\hidden\0"
                b"R100\0from.txt\0to.key\0R100\0from.pfx\0to.txt\0M\0bad-\xff.txt\0")
        result = dev_review._summary(data, "base_to_head")
        self.assertEqual(6, result["total_entries"])
        self.assertEqual(6, result["hidden_entries"])
        self.assertEqual([], result["entries"])
        self.assertFalse(result["truncated"])


@unittest.skipUnless(shutil.which("git"), "Git required for Git integration tests")
class GitReviewTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name) / "generic project"
        self.root.mkdir()
        self.workspace = Workspace(self.root)
        self.git("init", "--initial-branch=review-main")

    def git(self, *args):
        env = {key: value for key, value in os.environ.items() if not key.upper().startswith("GIT_")}
        env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull, GIT_TERMINAL_PROMPT="0")
        return subprocess.run(
            ["git", "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
             "-c", "commit.gpgsign=false", "-c", "core.hooksPath=.git/empty-hooks", *args],
            cwd=self.root, env=env, check=True, capture_output=True, timeout=15,
        ).stdout.decode("ascii").strip()

    def write(self, filename, value):
        target = self.root / filename
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(value, encoding="utf-8")

    def code(self, expected, base=None, workspace=None):
        with self.assertRaises(ReviewError) as error:
            git_review(workspace or self.workspace, base)
        self.assertEqual(expected, error.exception.code)
        self.assertEqual(expected, str(error.exception))

    def test_real_index_worktree_and_commit_comparisons(self):
        self.write("old name.txt", "committed rename fixture\n")
        self.write("staging.txt", "version one\n")
        self.git("add", "--", ".")
        self.git("commit", "-m", "first")
        base_oid = self.git("rev-parse", "HEAD")
        self.git("branch", "review/base")
        self.git("mv", "old name.txt", "new name.txt")
        self.git("commit", "-m", "commit-message-not-for-output")
        head_oid = self.git("rev-parse", "HEAD")
        self.write("staging.txt", "version two\n")
        self.git("add", "--", "staging.txt")
        self.write("staging.txt", "version three and file-body-not-for-output\n")
        self.write("untracked.txt", "untracked fixture\n")
        index_before = (self.root / ".git" / "index").read_bytes()

        result = git_review(self.workspace, "review/base")
        self.assertEqual("ok", result["status"])
        self.assertEqual("head_to_index", result["staged"]["comparison"])
        self.assertEqual("index_to_worktree", result["unstaged"]["comparison"])
        for section in ("staged", "unstaged"):
            self.assertEqual([{"state": "M", "path": "staging.txt"}], result[section]["entries"])
        self.assertEqual({"comparison": "base_to_head", "base_oid": base_oid, "head_oid": head_oid,
                          "entries": [{"state": "R", "path": "new name.txt", "previous_path": "old name.txt"}],
                          "total_entries": 1, "hidden_entries": 0, "truncated": False}, result["committed"])
        for base in ("refs/heads/review/base", base_oid):
            self.assertEqual(result, git_review(self.workspace, base))
        self.assertFalse(result["untracked_included"])
        for private in ("untracked.txt", "file-body-not-for-output", "commit-message-not-for-output"):
            self.assertNotIn(private, json.dumps(result))
        self.assertEqual(index_before, (self.root / ".git" / "index").read_bytes())

    def test_secret_paths_and_both_rename_directions(self):
        self.write(".env.local", "source fixture one\n")
        self.write("before.txt", "source fixture two\n")
        self.write("keys/credentials.json", "tracked fixture\n")
        self.git("add", "--", ".")
        self.git("commit", "-m", "seed")
        self.git("mv", ".env.local", "after.txt")
        self.git("mv", "before.txt", "private.pem")
        self.write("keys/credentials.json", "fixture change and not-for-output\n")

        result = git_review(self.workspace)
        self.assertEqual(2, result["staged"]["total_entries"])
        self.assertEqual(2, result["staged"]["hidden_entries"])
        self.assertEqual(1, result["unstaged"]["hidden_entries"])
        self.assertEqual([], result["staged"]["entries"])
        self.assertEqual([], result["unstaged"]["entries"])
        self.assertIsNone(result["committed"])
        for private in (".env.local", "after.txt", "before.txt", "private.pem", "credentials.json", "not-for-output"):
            self.assertNotIn(private, json.dumps(result))

    def test_ref_errors_are_safe_and_revisions_are_not_interpreted(self):
        self.write("hello.txt", "fixture\n")
        self.git("add", "--", ".")
        self.git("commit", "-m", "seed")
        self.git("tag", "tagged")
        for base in ("--help", "HEAD@{1}", "HEAD~1", "HEAD:hello.txt", "HEAD..other", "refs/tags/tagged",
                     "refs/remotes/origin/main", "../private", "refs/heads/.secret", "", "bad\0ref"):
            with self.subTest(base=base):
                self.code("invalid_git_base", base)
        for base in ("tagged", "missing", "1" * 40, self.git("rev-parse", "HEAD:hello.txt")):
            with self.subTest(base=base):
                self.code("git_base_unavailable", base)

    def test_explicit_root_and_broken_git_index_fail(self):
        nested = self.root / "subdirectory"
        nested.mkdir()
        self.code("not_git_root", workspace=Workspace(nested))
        self.write(".git/index", "broken fixture index")
        self.code("git_review_failed")

    def test_unborn_head_shows_staged_additions(self):
        self.write("hello.txt", "fixture\n")
        self.git("add", "--", "hello.txt")
        result = git_review(self.workspace)
        self.assertEqual([{"state": "A", "path": "hello.txt"}], result["staged"]["entries"])
        self.assertEqual([], result["unstaged"]["entries"])

    def test_filter_is_refused_and_diff_drivers_are_not_run(self):
        self.write(".gitattributes", "hello.txt diff=fixture\n")
        self.write("hello.txt", "fixture\n")
        self.git("add", "--", ".")
        self.git("commit", "-m", "seed")
        self.write("hello.txt", "changed fixture\n")
        self.git("config", "diff.fixture.textconv", "nonexistent-fixture-command")
        self.git("config", "diff.external", "nonexistent-fixture-command")
        self.assertEqual([{"state": "M", "path": "hello.txt"}], git_review(self.workspace)["unstaged"]["entries"])
        self.git("config", "filter.fixture.clean", "nonexistent-fixture-command")
        self.code("git_worktree_filter_unsupported")

    def test_output_limit_is_an_error_not_a_clean_review(self):
        for i in range(30):
            self.write(f"bounded-fixture-{i:02}.txt", "fixture\n")
        self.git("add", "--", ".")
        with patch.object(dev_review, "MAX_INPUT", 512):
            self.code("git_output_limit")

    def test_workspace_reader_for_status_and_caller_failure_code(self):
        self.write("new file.txt", "fixture\n")
        read = workspace_git_reader(self.workspace)
        self.assertEqual(b"?? new file.txt\0", read("status", "--porcelain=v1", "-z"))
        with self.assertRaisesRegex(ReviewError, "^git_status_failed$"):
            read("rev-parse", "--verify", "HEAD", failure="git_status_failed")

    def test_unstaged_can_include_stat_only_changes(self):
        self.write("hello.txt", "fixture\n")
        self.git("add", "--", "hello.txt")
        self.git("commit", "-m", "seed")
        self.assertEqual([], git_review(self.workspace)["unstaged"]["entries"])
        path = self.root / "hello.txt"
        stat = path.stat()
        os.utime(path, ns=(stat.st_atime_ns, stat.st_mtime_ns + 2_000_000_000))
        self.assertEqual([{"state": "M", "path": "hello.txt"}], git_review(self.workspace)["unstaged"]["entries"])

    def test_unmerged_index_reports_conflict(self):
        self.write("conflict.txt", "fixture base\n")
        self.git("add", "--", "conflict.txt")
        self.git("commit", "-m", "seed")
        self.git("branch", "conflict-source")
        self.write("conflict.txt", "main fixture change\n")
        self.git("commit", "-am", "main change")
        self.git("switch", "conflict-source")
        self.write("conflict.txt", "other fixture change\n")
        self.git("commit", "-am", "other change")
        self.git("switch", "review-main")
        with self.assertRaises(subprocess.CalledProcessError) as merge:
            self.git("merge", "--no-edit", "conflict-source")
        self.assertEqual(1, merge.exception.returncode)
        result = git_review(self.workspace)
        for section in ("staged", "unstaged"):
            self.assertIn({"state": "U", "path": "conflict.txt"}, result[section]["entries"])


if __name__ == "__main__":
    unittest.main()
