"""Bounded file-level Git review for an explicitly selected local worktree."""

import os
from pathlib import Path
import re
import subprocess
from threading import Thread
from time import monotonic

from dev_workspace import visible


MAX_INPUT = 4 * 1024 * 1024
MAX_ITEMS = 60
MAX_PATH = 1024
MAX_PATCH = 16 * 1024
GIT_TIMEOUT = 15
OID = re.compile(rb"(?:[0-9a-f]{40}|[0-9a-f]{64})")
BRANCH_PART = re.compile(r"[A-Za-z0-9_-][A-Za-z0-9_.-]*")
DIFF = ("--name-status", "-z", "--no-ext-diff", "--no-textconv", "--no-relative",
        "--ignore-submodules=all")


class ReviewError(ValueError):
    """The exception message and code are safe to return to the CLI caller."""

    def __init__(self, code):
        self.code = code
        super().__init__(code)


def _git_path(root):
    name = "git.exe" if os.name == "nt" else "git"
    for entry in os.get_exec_path():
        directory = Path(entry.strip('"'))
        if directory.is_absolute() and not directory.drive.startswith("\\\\"):
            candidate = directory / name
            try:
                target = candidate.resolve(strict=True)
                if (not target.drive.startswith("\\\\") and not target.is_relative_to(root)
                        and target.is_file() and os.access(target, os.X_OK)):
                    return str(target)
            except (OSError, RuntimeError):
                continue
    raise ReviewError("git_not_available")


def _read_git(root, git, args, failure):
    env = {key: value for key, value in os.environ.items() if key.upper() in {
        "PATH", "SYSTEMROOT", "WINDIR", "PATHEXT", "TEMP", "TMP",
    }}
    env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull, GIT_ATTR_NOSYSTEM="1",
               GIT_TERMINAL_PROMPT="0", GIT_NO_LAZY_FETCH="1", GIT_ALLOW_PROTOCOL="")
    cmd = [git, "--no-pager", "--no-optional-locks", "--no-replace-objects",
           "-c", "core.fsmonitor=false", *args]
    deadline = monotonic() + GIT_TIMEOUT
    try:
        with subprocess.Popen(cmd, cwd=root, env=env, stdin=subprocess.DEVNULL, bufsize=0,
                              stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as process:
            readback = []

            def drain():
                try:
                    data = bytearray()
                    while len(data) <= MAX_INPUT:
                        chunk = process.stdout.read(min(65536, MAX_INPUT + 1 - len(data)))
                        if not chunk:
                            break
                        data.extend(chunk)
                    readback.append(bytes(data))
                except (OSError, ValueError):
                    pass

            reader = Thread(target=drain, daemon=True)
            reader.start()
            try:
                reader.join(max(0, deadline - monotonic()))
                if reader.is_alive():
                    raise ReviewError("git_timed_out")
                if not readback:
                    raise ReviewError(failure)
                data = readback[0]
                if len(data) > MAX_INPUT:
                    raise ReviewError("git_output_limit")
                if process.wait(timeout=max(0, deadline - monotonic())) != 0:
                    raise ReviewError(failure)
                return data
            finally:
                if process.poll() is None:
                    process.kill()
    except subprocess.TimeoutExpired:
        raise ReviewError("git_timed_out") from None
    except FileNotFoundError:
        raise ReviewError("git_not_available") from None
    except OSError:
        raise ReviewError(failure) from None


def _base_spec(base):
    if not isinstance(base, str) or not 1 <= len(base) <= 255 or not base.isascii():
        raise ReviewError("invalid_git_base")
    if OID.fullmatch(base.lower().encode("ascii")):
        return base.lower(), None
    branch = base.removeprefix("refs/heads/")
    if (base.startswith("refs/") and branch == base or base.startswith("-") or ".." in branch
            or any(not BRANCH_PART.fullmatch(part) or part.endswith((".", ".lock"))
                   for part in branch.split("/"))):
        raise ReviewError("invalid_git_base")
    return None, "refs/heads/" + branch


def _oid(raw, failure):
    value = raw.rstrip(b"\r\n")
    if not OID.fullmatch(value):
        raise ReviewError(failure)
    return value.decode("ascii")


def _public_path(raw):
    if len(raw) > MAX_PATH:
        return None
    try:
        path = raw.decode("utf-8")
    except UnicodeDecodeError:
        return None
    if "\\" in path or any(not part or part in (".", "..") or part.endswith((".", " "))
                            or not visible(part) for part in path.split("/")):
        return None
    return path


def _summary(data, comparison):
    cursor = total = hidden = 0
    entries = []

    def field():
        nonlocal cursor
        end = data.find(b"\0", cursor)
        if end <= cursor:
            raise ReviewError("invalid_git_review_output")
        value = data[cursor:end]
        cursor = end + 1
        return value

    while cursor < len(data):
        state = field()
        if not re.fullmatch(rb"(?:[AMDTUXB]|[RC][0-9]{1,3})", state):
            raise ReviewError("invalid_git_review_output")
        path = _public_path(field())
        renamed = state[:1] in (b"R", b"C")
        previous, path = (path, _public_path(field())) if renamed else (None, path)
        total += 1
        if path is None or (renamed and previous is None):
            hidden += 1
        elif len(entries) < MAX_ITEMS:
            item = {"state": chr(state[0]), "path": path}
            if previous is not None:
                item["previous_path"] = previous
            entries.append(item)
    return {"comparison": comparison, "total_entries": total, "hidden_entries": hidden,
            "entries": entries, "truncated": total - hidden > len(entries)}


def workspace_git_reader(workspace):
    """Validate the repository and bind a bounded Git reader for fixed read-only argv."""
    root = workspace.root
    if not root.is_absolute() or root.drive.startswith("\\\\") or not (root / ".git").exists():
        raise ReviewError("not_git_root")
    git = _git_path(root)

    def read(*args, failure="git_review_failed"):
        return _read_git(root, git, args, failure)

    if read("rev-parse", "--is-inside-work-tree", "--show-prefix", failure="not_git_root").splitlines() != [b"true", b""]:
        raise ReviewError("not_git_root")

    # Even a metadata diff can run a clean filter when Git inspects the worktree.
    keys = read("config", "--null", "--name-only", "--list").split(b"\0")
    if any(key.startswith(b"filter.") and key.endswith((b".clean", b".process")) for key in keys):
        raise ReviewError("git_worktree_filter_unsupported")
    return read


def _commit_range(read, base_oid, base_ref):
    if base_ref is not None:
        base_oid = _oid(read("show-ref", "--verify", "--hash", "--", base_ref,
                             failure="git_base_unavailable"), "git_base_unavailable")
    resolved = _oid(read("rev-parse", "--verify", "--end-of-options", base_oid + "^{commit}",
                         failure="git_base_unavailable"), "git_base_unavailable")
    if resolved != base_oid:
        raise ReviewError("git_base_unavailable")
    head_oid = _oid(read("rev-parse", "--verify", "--end-of-options", "HEAD^{commit}",
                        failure="git_head_unavailable"), "git_head_unavailable")
    return base_oid, head_oid


def git_patch(workspace, path, scope, base=None):
    comparisons = {"staged": "head_to_index", "unstaged": "index_to_worktree", "committed": "base_to_head"}
    if scope not in comparisons or (scope == "committed") != (base is not None):
        raise ReviewError("invalid_git_diff_scope")
    spec = _base_spec(base) if base is not None else None
    relative = workspace.resolve(path).relative_to(workspace.root).as_posix()
    read = workspace_git_reader(workspace)
    index = read("--literal-pathspecs", "ls-files", "--stage", "-z", "--", relative)
    # Only a single stage-zero regular file is eligible for a text patch.
    if not (re.fullmatch(rb"100(?:644|755) (?:[0-9a-f]{40}|[0-9a-f]{64}) 0\t[^\0]+\0", index)
            and index.split(b"\t", 1)[1] == relative.encode("utf-8") + b"\0"):
        raise ReviewError("git_diff_regular_tracked_file_required")

    extra = ("--cached",) if scope == "staged" else ()
    result = {"status": "ok", "comparison": comparisons[scope], "path": relative}
    if spec is not None:
        extra = _commit_range(read, *spec)
        result.update(base_oid=extra[0], head_oid=extra[1])
    data = read("--literal-pathspecs", "diff", "--patch", "--no-ext-diff", "--no-textconv", "--no-color",
                "--no-relative", "--no-renames", "--ignore-submodules=all", "--src-prefix=a/",
                "--dst-prefix=b/", "--unified=3", *extra, "--", relative, failure="git_diff_failed")
    if len(data) > MAX_PATCH:
        raise ReviewError("git_patch_output_limit")
    header = data.split(b"\n@@", 1)[0]
    if (b"\0" in data or re.search(rb"(?m)^(?:Binary files |GIT binary patch|(?:old|new|deleted file|new file) mode (?:120000|160000)$)", header)
            or re.search(rb"(?m)^index [0-9a-f]+\.\.[0-9a-f]+ (?:120000|160000)$", header)):
        raise ReviewError("git_patch_non_text_or_special_file")
    try:
        patch = data.decode("utf-8")
    except UnicodeDecodeError:
        raise ReviewError("git_patch_non_utf8") from None
    return {**result, "changed": bool(patch), "patch": patch}


def git_review(workspace, base=None):
    """Report tracked changes; optional base is a local branch or full commit SHA.

    Each section is a separate Git read, not an atomic snapshot. The unstaged
    section can report stat-only changes; it does not refresh the index.
    Unmerged paths are reported with Git's U state, including in the index.
    """
    base_oid, base_ref = _base_spec(base) if base is not None else (None, None)
    read = workspace_git_reader(workspace)

    committed = None
    if base is not None:
        base_oid, head_oid = _commit_range(read, base_oid, base_ref)
        committed = _summary(read("diff", *DIFF, "--find-renames=100%", base_oid, head_oid, "--"),
                             "base_to_head")
        committed.update(base_oid=base_oid, head_oid=head_oid)

    staged = _summary(read("diff", "--cached", *DIFF, "--find-renames=100%", "--"), "head_to_index")
    unstaged = _summary(read("diff-files", *DIFF, "--no-renames", "--"), "index_to_worktree")
    return {"status": "ok", "staged": staged, "unstaged": unstaged, "committed": committed,
            "untracked_included": False, "submodules_included": False,
            "rename_detection": {"staged": "exact", "unstaged": "off", "committed": "exact"}}
