"""Bounded workspace browsing and operator-approved development tasks."""

from fnmatch import fnmatchcase
import json
import os
from pathlib import Path
import stat


MAX_FILE = 1024 * 1024
EXCLUDED = {".git", ".svn", ".hg", ".aws", ".ssh", ".codex", ".gemini", ".agents",
            ".worktrees", "node_modules", "__pycache__", ".venv", "bin", "obj"}
PRIVATE = {".npmrc", ".netrc", ".pypirc", "credentials", "credentials.json", "secrets.json"}
DEVICES = {"CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"} | {
    f"{prefix}{digit}" for prefix in ("COM", "LPT") for digit in "123456789\u00b9\u00b2\u00b3"
}


def visible(name):
    folded = name.casefold()
    return (not folded.startswith(".env") and folded not in EXCLUDED | PRIVATE
            and not folded.endswith((".pem", ".key", ".pfx", ".p12", ".kdbx", ".db", ".sqlite", ".sqlite3")))


def plain(path, directory):
    info = path.lstat()
    if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & 1024:
        return False
    return stat.S_ISDIR(info.st_mode) if directory else stat.S_ISREG(info.st_mode) and info.st_nlink == 1


class Workspace:
    def __init__(self, root, task_file=None):
        self.root = Path(root).resolve(strict=True)
        if not self.root.is_dir() or self.root.parent == self.root:
            raise ValueError("Choose a development folder, not a volume root.")
        self.tasks = {}
        if task_file:
            with Path(task_file).open("rb") as stream:
                data = stream.read(32769)
            if len(data) > 32768:
                raise ValueError("Task file too large.")
            tasks = json.loads(data)
            if not isinstance(tasks, dict) or len(tasks) > 32:
                raise ValueError("Expected a JSON object with up to 32 tasks.")
            for name, argv in tasks.items():
                if (not name or len(name) > 40 or not all(c.isascii() and (c.isalnum() or c in "_-") for c in name)
                        or not isinstance(argv, list) or not 1 <= len(argv) <= 32
                        or not all(isinstance(arg, str) and 0 < len(arg) <= 1024 and "\0" not in arg for arg in argv)
                        or not Path(argv[0]).is_absolute() or Path(argv[0]).suffix.casefold() != ".exe"
                        or not Path(argv[0]).is_file()):
                    raise ValueError("Invalid task; use an absolute .exe path followed by fixed arguments.")
            self.tasks = tasks

    def resolve(self, relative, directory=False):
        if not isinstance(relative, str) or len(relative) > 1024:
            raise ValueError("Invalid path.")
        parts = relative.replace("\\", "/").split("/")
        if relative == "." and directory:
            return self.root
        if any(not part or part in (".", "..") or part.endswith((".", " ")) or not visible(part)
               or part.split(".", 1)[0].rstrip().upper() in DEVICES
               or any(c in ':<>"|?*~' or ord(c) < 32 for c in part)
               for part in parts):
            raise ValueError("Invalid or excluded path.")
        path = self.root
        for index, part in enumerate(parts):
            path = path / part
            if not plain(path, directory or index < len(parts) - 1):
                raise ValueError("Links and special files are not supported.")
        if path.resolve(strict=True) != path or not path.is_relative_to(self.root):
            raise ValueError("Path leaves the authorized workspace.")
        return path

    def text(self, relative):
        path = self.resolve(relative)
        with path.open("rb") as stream:
            data = stream.read(MAX_FILE + 1)
        if len(data) > MAX_FILE or b"\0" in data:
            raise ValueError("Only UTF-8 text files up to 1 MiB are supported.")
        return data.decode("utf-8-sig").splitlines()

    def listing(self, directory):
        results = []
        with os.scandir(self.resolve(directory, directory=True)) as entries:
            for index, entry in enumerate(entries):
                if index >= 500 or len(results) >= 100:
                    return {"entries": sorted(results, key=lambda item: item["name"].casefold()), "truncated": True}
                if not visible(entry.name):
                    continue
                is_dir = entry.is_dir(follow_symlinks=False)
                if plain(Path(entry.path), is_dir):
                    results.append({"name": entry.name, "kind": "directory" if is_dir else "file"})
        return {"entries": sorted(results, key=lambda item: item["name"].casefold()), "truncated": False}

    def read_lines(self, relative, start=1, count=40):
        if type(start) is not int or start < 1 or type(count) is not int or not 1 <= count <= 100:
            raise ValueError("Invalid line range.")
        lines = self.text(relative)
        result = [{"line": number, "text": text[:240], "truncated": len(text) > 240}
                  for number, text in enumerate(lines[start - 1:start - 1 + count], start)]
        return {"lines": result, "total_lines": len(lines), "has_more": start - 1 + len(result) < len(lines)}

    def find(self, directory, pattern):
        if (not 1 <= len(pattern) <= 120 or any(c in '/\\:<>"|' or ord(c) < 32 for c in pattern)):
            raise ValueError("Expected a filename glob.")
        pending = [self.resolve(directory, directory=True)]
        matches = []
        visited = skipped = 0
        truncated = False
        while pending and not truncated:
            try:
                with os.scandir(pending.pop()) as entries:
                    for entry in entries:
                        if visited >= 2500 or len(matches) >= 100:
                            truncated = True
                            break
                        visited += 1
                        if not visible(entry.name):
                            continue
                        relative = Path(entry.path).relative_to(self.root).as_posix()
                        try:
                            if entry.is_dir(follow_symlinks=False):
                                pending.append(self.resolve(relative, directory=True))
                            elif fnmatchcase(entry.name, pattern):
                                self.resolve(relative)
                                matches.append(relative)
                        except (OSError, ValueError):
                            skipped += 1
            except OSError:
                skipped += 1
        return {"paths": sorted(matches), "truncated": truncated, "skipped_entries": skipped}

    def search(self, directory, query):
        if not isinstance(query, str) or not 1 <= len(query) <= 120 or "\n" in query or "\r" in query:
            raise ValueError("Expected a short literal query.")
        pending = [self.resolve(directory, directory=True)]
        results = []
        files = visited = skipped = 0
        while pending:
            with os.scandir(pending.pop()) as entries:
                for entry in entries:
                    visited += 1
                    if visited > 2500 or files >= 300 or len(results) >= 50:
                        return {"matches": results, "truncated": True, "skipped_files": skipped}
                    if not visible(entry.name):
                        continue
                    path = Path(entry.path)
                    relative = path.relative_to(self.root).as_posix()
                    try:
                        if entry.is_dir(follow_symlinks=False):
                            pending.append(self.resolve(relative, directory=True))
                            continue
                        files += 1
                        for number, line in enumerate(self.text(relative), 1):
                            if query in line:
                                offset = line.index(query)
                                results.append({"path": relative, "line": number, "column": offset + 1,
                                                "excerpt": line[max(0, offset - 80):offset + len(query) + 100]})
                                if len(results) >= 50:
                                    return {"matches": results, "truncated": True, "skipped_files": skipped}
                    except (OSError, ValueError):
                        skipped += 1
        return {"matches": results, "truncated": False, "skipped_files": skipped}
