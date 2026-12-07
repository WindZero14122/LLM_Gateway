#!/usr/bin/env python3
"""Local-only LLM Gateway media workspace CLI (Python 3.10+)."""
from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from uuid import uuid4

MAX_ASSET = 512 * 1024 * 1024
MAX_JSON = 256 * 1024
MAX_ASSET_MS = 30 * 60 * 1000
MAX_TIMELINE_MS = 10 * 60 * 1000
EXTENSIONS = {"mp4", "mov", "m4a", "mkv", "webm", "wav", "mp3"}
FORMATS = "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,wav,mp3"
ASSET_ID = re.compile(r"[0-9a-f]{64}")


class MediaError(Exception):
    def __init__(self, code: str, message: str):
        self.code = code
        super().__init__(message)


def require(condition, message, code="invalid_input"):
    if not condition:
        raise MediaError(code, message)


def read_json(path: Path):
    def unique(pairs):
        obj = {}
        for key, value in pairs:
            require(key not in obj, "JSON contains a duplicate field.")
            obj[key] = value
        return obj

    with path.open("rb") as handle:
        data = handle.read(MAX_JSON + 1)
    require(len(data) <= MAX_JSON, "JSON exceeds the size limit.")
    try:
        return json.loads(data, object_pairs_hook=unique)
    except (ValueError, RecursionError) as exc:
        raise MediaError("invalid_input", "Expected valid JSON.") from exc


def fields(value, required, optional=()):
    require(isinstance(value, dict) and set(required) <= value.keys() and
            value.keys() <= set(required) | set(optional), "Missing or unsupported JSON field.")
    return value


def integer(value, minimum, maximum, name):
    require(type(value) is int and minimum <= value <= maximum, f"Invalid {name}.")
    return value


def atomic_json(path: Path, value):
    fd, name = tempfile.mkstemp(dir=path.parent, suffix=".json.tmp")
    temporary = Path(name)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            json.dump(value, handle, ensure_ascii=False, indent=2)
            handle.write("\n")
        os.replace(temporary, path)
    finally:
        temporary.unlink(missing_ok=True)


def run_tool(args, timeout, capture=False):
    try:
        return subprocess.run(args, stdin=subprocess.DEVNULL,
                              stdout=subprocess.PIPE if capture else subprocess.DEVNULL,
                              stderr=subprocess.DEVNULL, timeout=timeout, check=True).stdout
    except FileNotFoundError as exc:
        raise MediaError("media_tool_missing", "Install FFmpeg and ffprobe, and put them on PATH.") from exc
    except subprocess.TimeoutExpired as exc:
        raise MediaError("media_tool_timeout", "Media processing exceeded its time limit.") from exc
    except subprocess.CalledProcessError as exc:
        raise MediaError("media_tool_failed", "FFmpeg or ffprobe could not process the media.") from exc


def input_limits():
    return ["-protocol_whitelist", "file,pipe", "-format_whitelist", FORMATS]


def probe(ffprobe, path):
    raw = run_tool([ffprobe, "-v", "error", *input_limits(), "-show_entries",
                    "format=duration:stream=index,codec_type,duration,width,height:stream_disposition=attached_pic",
                    "-of", "json", str(path)], 25, capture=True)
    require(len(raw) <= MAX_JSON, "Too many media streams.", "invalid_media")
    try:
        details = json.loads(raw)
        streams = details["streams"]
        top = float(details["format"]["duration"])
        require(math.isfinite(top) and 0 < top <= MAX_ASSET_MS / 1000, "Media duration is outside the limit.", "invalid_media")
        video = next((stream for stream in streams if stream.get("codec_type") == "video"
                      and not stream.get("disposition", {}).get("attached_pic")), None)
        audio = next((stream for stream in streams if stream.get("codec_type") == "audio"), None)
        require(video is not None or audio is not None, "Media has no usable video or audio.", "invalid_media")
        primary = video if video is not None else audio
        try:
            stream_duration = float(primary.get("duration", top))
        except (TypeError, ValueError):
            stream_duration = top
        if math.isfinite(stream_duration) and stream_duration > 0:
            top = min(top, stream_duration)
        if video is not None:
            integer(video["width"], 1, 4096, "source width")
            integer(video["height"], 1, 4096, "source height")
        return {"duration_ms": max(1, int(top * 1000)),
                "video_stream": None if video is None else integer(video["index"], 0, 255, "video stream"),
                "audio_stream": None if audio is None else integer(audio["index"], 0, 255, "audio stream")}
    except (KeyError, TypeError, ValueError, AttributeError) as exc:
        raise MediaError("invalid_media", "FFprobe returned incomplete media metadata.") from exc


class Workspace:
    def __init__(self, root, create=False):
        self.root = Path(root).resolve()
        self.assets = self.root / "assets"
        self.outputs = self.root / "outputs"
        self.timeline = self.root / "timeline.json"
        if create:
            self.root.mkdir(parents=True, exist_ok=True, mode=0o700)
        for directory in (self.assets, self.outputs):
            require(not directory.is_symlink(), "Workspace directories cannot be symlinks.")
            if create:
                directory.mkdir(exist_ok=True, mode=0o700)
            require(directory.is_dir(), "Initialize this media workspace first.", "workspace_missing")

    def metadata(self, asset_id):
        require(isinstance(asset_id, str) and ASSET_ID.fullmatch(asset_id), "Invalid asset ID.")
        index = self.assets / (asset_id + ".json")
        require(index.is_file() and not index.is_symlink(), "Asset does not exist.", "asset_missing")
        meta = fields(read_json(index), {"asset_id", "extension", "duration_ms", "audio_stream", "video_stream"})
        require(meta["asset_id"] == asset_id and isinstance(meta["extension"], str)
                and meta["extension"] in EXTENSIONS, "Invalid asset metadata.")
        integer(meta["duration_ms"], 1, MAX_ASSET_MS, "asset duration")
        for name in ("audio_stream", "video_stream"):
            if meta[name] is not None:
                integer(meta[name], 0, 255, name)
        self.path(meta)
        return meta

    def path(self, meta):
        data = self.assets / (meta["asset_id"] + "." + meta["extension"])
        require(data.is_file() and not data.is_symlink(), "The imported asset file is missing.", "asset_missing")
        require(0 < data.stat().st_size <= MAX_ASSET, "Invalid asset file size.", "invalid_media")
        return data

    def import_asset(self, source, ffprobe):
        original = Path(source)
        extension = original.suffix.lower().lstrip(".")
        require(extension in EXTENSIONS and original.is_file() and not original.is_symlink(),
                "Choose a regular MP4, MOV, M4A, MKV, WebM, WAV or MP3 file.")
        require(0 < original.stat().st_size <= MAX_ASSET, "Asset exceeds 512 MiB or is empty.")
        digest = hashlib.sha256()
        with tempfile.TemporaryDirectory(prefix=".import-", dir=self.assets) as temp:
            copy = Path(temp) / ("source." + extension)
            size = 0
            with original.open("rb") as reader, copy.open("xb") as writer:
                while block := reader.read(1024 * 1024):
                    size += len(block)
                    require(size <= MAX_ASSET, "Asset exceeds 512 MiB.")
                    digest.update(block)
                    writer.write(block)
            asset_id = digest.hexdigest()
            marker = self.assets / (asset_id + ".json")
            if marker.exists() or marker.is_symlink():
                return self.metadata(asset_id)
            info = dict(probe(ffprobe, copy), asset_id=asset_id, extension=extension)
            copy.chmod(0o600)
            os.replace(copy, self.assets / (asset_id + "." + extension))
            atomic_json(marker, info)
            return info

    def prepare_timeline(self, document):
        fields(document, {"version", "clips"}, ("captions", "narration"))
        integer(document["version"], 1, 1, "timeline version")
        clips = document["clips"]
        require(isinstance(clips, list) and 1 <= len(clips) <= 20, "Use between 1 and 20 clips.")
        resolved = []
        total = 0
        for clip in clips:
            fields(clip, {"asset_id", "start_ms", "end_ms"})
            meta = self.metadata(clip["asset_id"])
            require(meta["video_stream"] is not None, "A clip requires a video asset.")
            start = integer(clip["start_ms"], 0, meta["duration_ms"], "clip start")
            end = integer(clip["end_ms"], start + 100, meta["duration_ms"], "clip end")
            total += end - start
            require(total <= MAX_TIMELINE_MS, "The timeline exceeds 10 minutes.")
            resolved.append((self.path(meta), meta, start, end))

        captions = document.get("captions", [])
        require(isinstance(captions, list) and len(captions) <= 300, "Use at most 300 captions.")
        previous = 0
        for cue in captions:
            fields(cue, {"start_ms", "end_ms", "text"})
            start = integer(cue["start_ms"], previous, total - 1, "caption start")
            previous = integer(cue["end_ms"], start + 1, total, "caption end")
            text = cue["text"]
            require(isinstance(text, str) and 0 < len(text) <= 250 and text.strip()
                    and not any(ord(c) < 32 or ord(c) == 127 or 0xD800 <= ord(c) <= 0xDFFF
                                or c in "<>" for c in text), "Caption must be plain single-line text.")
        narration = None
        if document.get("narration") is not None:
            item = fields(document["narration"], {"asset_id", "start_ms"})
            meta = self.metadata(item["asset_id"])
            require(meta["audio_stream"] is not None, "Narration requires an audio stream.")
            start = integer(item["start_ms"], 0, total - 1, "narration start")
            narration = (self.path(meta), meta["audio_stream"], start)
        return resolved, captions, narration, total

    def apply_timeline(self, doc):
        _, _, _, total = self.prepare_timeline(doc)
        require(len(json.dumps(doc, ensure_ascii=False, indent=2).encode("utf-8")) + 1 <= MAX_JSON,
                "Timeline JSON exceeds the size limit.")
        atomic_json(self.timeline, doc)
        return {"duration_ms": total, "clips": len(doc["clips"])}

    def save_timeline(self, source):
        return self.apply_timeline(read_json(Path(source)))


def seconds(milliseconds):
    return f"{milliseconds // 1000}.{milliseconds % 1000:03d}"


def stamp(milliseconds):
    sec, millis = divmod(milliseconds, 1000)
    minute, sec = divmod(sec, 60)
    hour, minute = divmod(minute, 60)
    return f"{hour:02d}:{minute:02d}:{sec:02d},{millis:03d}"


def render(workspace: Workspace, kind, ffmpeg, ffprobe):
    require(workspace.timeline.is_file() and not workspace.timeline.is_symlink(), "Save the timeline before rendering.")
    clips, captions, narration, total = workspace.prepare_timeline(read_json(workspace.timeline))
    width, height = (640, 360) if kind == "preview" else (1280, 720)
    graph = []
    args = [ffmpeg, "-nostdin", "-hide_banner", "-v", "error", "-n", "-filter_complex_threads", "1"]
    names = []
    timeline_ms = 0
    previous_frames = 0
    for i, (path, meta, start, end) in enumerate(clips):
        duration = seconds(end - start)
        # Quantize cumulative edit boundaries, so 20 off-grid cuts do not accumulate frame drift.
        timeline_ms += end - start
        boundary_frames = (timeline_ms * 30 + 500) // 1000
        frames = boundary_frames - previous_frames
        previous_frames = boundary_frames
        samples = frames * 1600  # 48,000 Hz / 30 fps
        # Input seek is accurate when transcoding; trims below are relative to this seek.
        args.extend([*input_limits(), "-threads", "2", "-ss", seconds(start),
                     "-t", duration, "-i", str(path)])
        graph.append(f"[{i}:{meta['video_stream']}]setpts=PTS-STARTPTS,fps=30,"
                     f"scale={width}:{height}:force_original_aspect_ratio=decrease:force_divisible_by=2,"
                     f"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p"
                     f",tpad=stop_mode=clone:stop_duration=0.100,trim=end_frame={frames},setpts=PTS-STARTPTS[v{i}]")
        if meta["audio_stream"] is None:
            graph.append(f"anullsrc=r=48000:cl=stereo,atrim=end_sample={samples},asetpts=PTS-STARTPTS[a{i}]")
        else:
            graph.append(f"[{i}:{meta['audio_stream']}]aresample=48000:async=1:first_pts=0,"
                         f"aformat=sample_fmts=fltp:channel_layouts=stereo,apad,atrim=end_sample={samples},"
                         f"asetpts=PTS-STARTPTS[a{i}]")
        names.append(f"[v{i}][a{i}]")
    graph.append("".join(names) + f"concat=n={len(clips)}:v=1:a=1[vout][base]")
    audio_map = "[base]"

    if narration is not None:
        path, stream, offset = narration
        args.extend([*input_limits(), "-threads", "2", "-t", seconds(total - offset), "-i", str(path)])
        graph.append("[base]volume=0.25[quiet]")
        graph.append(f"[{len(clips)}:{stream}]aresample=48000:async=1:first_pts=0,"
                     f"aformat=sample_fmts=fltp:channel_layouts=stereo,adelay={offset}:all=1[narr]")
        graph.append("[quiet][narr]amix=inputs=2:duration=first:normalize=0,alimiter=limit=0.98:latency=1[mixed]")
        audio_map = "[mixed]"

    with tempfile.TemporaryDirectory(prefix=".render-", dir=workspace.outputs) as temp:
        folder = Path(temp)
        subtitle_stream = []
        if captions:
            srt = folder / "captions.srt"
            srt.write_text("\n".join(f"{i}\n{stamp(c['start_ms'])} --> {stamp(c['end_ms'])}\n{c['text']}\n"
                                     for i, c in enumerate(captions, 1)), encoding="utf-8")
            args.extend(["-protocol_whitelist", "file,pipe", "-f", "srt", "-i", str(srt)])
            subtitle_stream = ["-map", f"{len(clips) + int(narration is not None)}:0", "-c:s", "mov_text"]
        candidate = folder / "video.mp4"
        args.extend(["-filter_complex", ";".join(graph), "-map", "[vout]", "-map", audio_map,
                     *subtitle_stream, "-map_metadata", "-1", "-map_chapters", "-1",
                     "-c:v", "libx264", "-threads", "2", "-preset", "veryfast",
                     "-crf", "28" if kind == "preview" else "21",
                     "-c:a", "aac", "-b:a", "128k", "-t", seconds(total),
                     "-movflags", "+faststart", str(candidate)])
        run_tool(args, 12 * 60)
        measured = probe(ffprobe, candidate)
        # A frame to either side of the cut is expected at 30 fps, so allow a small muxing tolerance.
        require(measured["video_stream"] is not None and measured["audio_stream"] is not None
                and abs(measured["duration_ms"] - total) <= 100,
                "Rendered video does not match the timeline.", "invalid_render")
        name = kind + "-" + uuid4().hex + ".mp4"
        candidate.chmod(0o600)
        os.replace(candidate, workspace.outputs / name)
        return {"file": "outputs/" + name, "duration_ms": measured["duration_ms"], "width": width, "height": height}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project", required=True, help="Local project directory")
    parser.add_argument("--ffmpeg", default="ffmpeg")
    parser.add_argument("--ffprobe", default="ffprobe")
    subs = parser.add_subparsers(dest="action", required=True)
    subs.add_parser("init")
    subs.add_parser("list-assets")
    subs.add_parser("import").add_argument("source")
    subs.add_parser("set-timeline").add_argument("json_file")
    subs.add_parser("preview")
    subs.add_parser("export")
    args = parser.parse_args(argv)

    try:
        workspace = Workspace(args.project, create=args.action == "init")
        if args.action == "init":
            result = {"initialized": True}
        elif args.action == "list-assets":
            result = {"assets": [workspace.metadata(p.stem) for p in sorted(workspace.assets.glob("*.json"))]}
        elif args.action == "import":
            result = workspace.import_asset(args.source, args.ffprobe)
        elif args.action == "set-timeline":
            result = workspace.save_timeline(args.json_file)
        else:
            result = render(workspace, args.action, args.ffmpeg, args.ffprobe)
        print(json.dumps(result, ensure_ascii=True))
        return 0
    except MediaError as exc:
        print(json.dumps({"error": exc.code, "message": str(exc)}, ensure_ascii=True), file=sys.stderr)
    except (OSError, UnicodeError):
        print(json.dumps({"error": "workspace_io", "message": "Could not read or write the local media workspace."}),
              file=sys.stderr)
    return 1


if __name__ == "__main__":
    sys.exit(main())
