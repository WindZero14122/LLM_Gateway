#!/usr/bin/env python3
"""Project-scoped stdio MCP server for the LLM Gateway media workspace."""
from __future__ import annotations

import argparse
import base64
from http.client import HTTPConnection, HTTPException
import json
import os
from pathlib import Path
import re
import sys
import tempfile

from media_workspace import (
    ASSET_ID, MediaError, Workspace, fields, input_limits, integer,
    read_json, render, require, run_tool,
)

MAX_FRAME = 256 * 1024
MAX_ASR_RESPONSE = 2 * 1024 * 1024
MAX_WAV_BYTES = 10 * 1024 * 1024
MAX_ASR_MS = 5 * 60 * 1000
SUPPORTED = ("2025-11-25", "2025-06-18", "2025-03-26")
BAD_FILENAME = re.compile(r'[\\/:*?"<>|\x00-\x1f\x7f]')
WINDOWS_DEVICE = re.compile(r"(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])", re.IGNORECASE)


def schema(props=None, required=()):
    return {"type": "object", "properties": props or {}, "required": list(required),
            "additionalProperties": False}


ASSET_PARAM = {"type": "string", "pattern": "^[0-9a-f]{64}$"}
MS = {"type": "integer", "minimum": 0, "maximum": 1800000}
CLIP = schema({"asset_id": ASSET_PARAM, "start_ms": MS, "end_ms": MS}, ("asset_id", "start_ms", "end_ms"))
CAPTION = schema({"start_ms": MS, "end_ms": MS, "text": {"type": "string", "maxLength": 250}},
                 ("start_ms", "end_ms", "text"))
NARRATION = schema({"asset_id": ASSET_PARAM, "start_ms": MS}, ("asset_id", "start_ms"))
TIMELINE = schema({"version": {"type": "integer", "const": 1},
                   "clips": {"type": "array", "items": CLIP, "minItems": 1, "maxItems": 20},
                   "captions": {"type": "array", "items": CAPTION, "maxItems": 300},
                   "narration": {"anyOf": [NARRATION, {"type": "null"}]}}, ("version", "clips"))


def tool(name, description, inputs, *, read_only=False, external=False, destructive=False):
    return {"name": name, "description": description, "inputSchema": inputs,
            "annotations": {"readOnlyHint": read_only, "openWorldHint": external,
                            "destructiveHint": destructive}}


TOOLS = [
    tool("media_import", "Copy a file staged by the operator directly under this project's inbox into its asset library.",
         schema({"filename": {"type": "string", "minLength": 1, "maxLength": 200}}, ("filename",))),
    tool("media_list_assets", "List imported assets, durations in ms, and available audio/video stream indexes.",
         schema(), read_only=True),
    tool("media_read_timeline", "Read the saved timeline for this project, if present.", schema(), read_only=True),
    tool("media_save_timeline", "Replace the saved project timeline after validation. Clips use source milliseconds;"
         " captions and the single optional narration use joined-timeline milliseconds. Does not change sources.",
         schema({"timeline": TIMELINE}, ("timeline",)), destructive=True),
    tool("media_preview", "Render the saved timeline to a new 360p MP4 in this project's outputs.", schema()),
    tool("media_export", "Render the saved timeline to a new 720p MP4 in this project's outputs.", schema()),
]
TRANSCRIBE = tool("media_transcribe", "Send an imported asset's audio, up to 5 minutes, to Bailian Token Plan via"
                  " the configured local LLM Gateway. Requires the user's explicit permission. Returns a transcript"
                  " and source-relative word timings; does not change the timeline.",
                  schema({"asset_id": ASSET_PARAM, "allow_cloud_processing": {"type": "boolean", "const": True}},
                         ("asset_id", "allow_cloud_processing")), external=True)


def create_inbox(workspace):
    inbox = workspace.root / "inbox"
    require(not inbox.is_symlink(), "The project inbox cannot be a link.")
    inbox.mkdir(exist_ok=True, mode=0o700)
    require(inbox.is_dir() and inbox.resolve() == inbox, "The project inbox must be a real directory.")
    return inbox


def load_inbox_file(workspace, filename):
    require(isinstance(filename, str) and 0 < len(filename) <= 200
            and filename not in (".", "..") and filename.strip() == filename and not filename.endswith(".")
            and not BAD_FILENAME.search(filename) and not WINDOWS_DEVICE.fullmatch(filename.split(".", 1)[0].rstrip()),
            "Use only the name of a staged inbox file, not a path.")
    inbox = create_inbox(workspace)
    candidate = inbox / filename
    require(not candidate.is_symlink() and candidate.is_file() and candidate.resolve().parent == inbox,
            "No regular file by that name exists in the project inbox.", "asset_missing")
    return candidate


class LocalAsr:
    def __init__(self, port, key, provider):
        self.port = port
        self.key = key
        self.provider = provider

    def transcribe(self, workspace, asset_id, ffmpeg):
        meta = workspace.metadata(asset_id)
        require(meta["audio_stream"] is not None, "The asset has no audio stream.")
        require(meta["duration_ms"] <= MAX_ASR_MS, "Transcription supports assets up to five minutes.")
        with tempfile.TemporaryDirectory(prefix=".transcribe-", dir=workspace.outputs) as folder:
            wav = Path(folder) / "audio.wav"
            run_tool([ffmpeg, "-nostdin", "-hide_banner", "-v", "error", "-n", *input_limits(), "-threads", "2",
                      "-i", str(workspace.path(meta)), "-map", f"0:{meta['audio_stream']}", "-t", "300",
                      "-map_metadata", "-1", "-map_chapters", "-1", "-af", "aresample=16000:async=1:first_pts=0",
                      "-c:a", "pcm_s16le", "-ac", "1",
                      "-ar", "16000", "-f", "wav", str(wav)], 60)
            require(44 < wav.stat().st_size <= MAX_WAV_BYTES, "No usable audio within the transcription size limit.")
            encoded = base64.b64encode(wav.read_bytes()).decode("ascii")

        payload = json.dumps({"provider_id": self.provider, "audio_wav_base64": encoded,
                              "allow_cloud_processing": True}, separators=(",", ":"))
        # Operator-configured loopback only. No proxy, redirects, URL arguments, or network host selection.
        conn = HTTPConnection("127.0.0.1", self.port, timeout=120)
        try:
            conn.request("POST", "/v1/media/transcriptions", payload,
                         {"Content-Type": "application/json", "Authorization": "Bearer " + self.key})
            res = conn.getresponse()
            require(res.status == 200, "The local gateway did not complete transcription. Check its configuration.",
                    "transcription_failed")
            data = res.read(MAX_ASR_RESPONSE + 1)
            require(len(data) <= MAX_ASR_RESPONSE, "Gateway transcription response is too large.", "transcription_failed")
            raw = json.loads(data)
        except (OSError, HTTPException, ValueError, RecursionError) as exc:
            raise MediaError("transcription_failed", "The local gateway transcription could not be read.") from exc
        finally:
            conn.close()

        require(isinstance(raw, dict) and raw.get("time_basis") == "source" and isinstance(raw.get("text"), str)
                and len(raw["text"]) <= 100000 and isinstance(raw.get("words"), list) and len(raw["words"]) <= 10000,
                "Gateway returned invalid transcription data.", "transcription_failed")
        duration = integer(raw.get("duration_ms"), 1, MAX_ASR_MS, "transcription duration")
        words = []
        last = 0
        for word in raw["words"]:
            fields(word, {"start_ms", "end_ms", "text", "punctuation"})
            start = integer(word["start_ms"], last, duration - 1, "word start")
            end = integer(word["end_ms"], start + 1, duration, "word end")
            require(isinstance(word["text"], str) and len(word["text"]) <= 1000
                    and isinstance(word["punctuation"], str) and len(word["punctuation"]) <= 32,
                    "Gateway returned invalid transcription words.", "transcription_failed")
            words.append({"start_ms": start, "end_ms": end, "text": word["text"], "punctuation": word["punctuation"]})
            last = start
        return {"asset_id": asset_id, "text": raw["text"], "time_basis": "source", "duration_ms": duration,
                "words": words}


class EditingTools:
    def __init__(self, workspace, ffmpeg, ffprobe, asr=None):
        self.workspace = workspace
        self.ffmpeg = ffmpeg
        self.ffprobe = ffprobe
        self.asr = asr
        self.available = TOOLS + ([TRANSCRIBE] if asr is not None else [])

    def call(self, name, args):
        for directory in (self.workspace.assets, self.workspace.outputs):
            require(directory.is_dir() and not directory.is_symlink() and directory.resolve() == directory,
                    "Workspace directories cannot be links.")
        if name == "media_import":
            fields(args, {"filename"})
            return self.workspace.import_asset(load_inbox_file(self.workspace, args["filename"]), self.ffprobe)
        if name == "media_transcribe" and self.asr is not None:
            fields(args, {"asset_id", "allow_cloud_processing"})
            require(args["allow_cloud_processing"] is True, "Explicit permission to transmit audio is required.",
                    "cloud_consent_required")
            require(isinstance(args["asset_id"], str) and ASSET_ID.fullmatch(args["asset_id"]), "Invalid asset ID.")
            return self.asr.transcribe(self.workspace, args["asset_id"], self.ffmpeg)
        if name == "media_save_timeline":
            fields(args, {"timeline"})
            return self.workspace.apply_timeline(args["timeline"])

        fields(args, set())
        if name == "media_list_assets":
            assets = sorted(self.workspace.assets.glob("*.json"))
            require(len(assets) <= 512, "This project's asset list exceeds the MCP response limit.")
            return {"assets": [self.workspace.metadata(p.stem) for p in assets]}
        if name == "media_read_timeline":
            path = self.workspace.timeline
            require(path.is_file() and not path.is_symlink(), "This project has no saved timeline.", "timeline_missing")
            timeline = read_json(path)
            self.workspace.prepare_timeline(timeline)
            return {"timeline": timeline}
        if name in ("media_preview", "media_export"):
            return render(self.workspace, name.removeprefix("media_"), self.ffmpeg, self.ffprobe)
        raise MediaError("unknown_tool", "This editing tool is not available.")


def strict_json(frame):
    def unique(items):
        result = {}
        for key, value in items:
            if key in result:
                raise ValueError("duplicate key")
            result[key] = value
        return result

    def invalid_constant(_value):
        raise ValueError("invalid number")

    return json.loads(frame.decode("utf-8"), object_pairs_hook=unique, parse_constant=invalid_constant)


class Server:
    def __init__(self, editing):
        self.editing = editing
        self.protocol = None
        self.ready = False

    def message(self, request):
        request_id = request.get("id") if isinstance(request, dict) else None
        if (not isinstance(request, dict) or request.get("jsonrpc") != "2.0"
                or not isinstance(request.get("method"), str)
                or "id" in request and type(request_id) not in (int, str)):
            return self.error(None, -32600, "Invalid Request.")

        method = request["method"]
        if "id" not in request:
            if self.protocol is not None and method == "notifications/initialized":
                self.ready = True
            return None
        args = request.get("params", {})
        if not isinstance(args, dict):
            return self.error(request_id, -32602, "Invalid params.")
        if method == "initialize":
            if self.protocol is not None or not isinstance(args.get("protocolVersion"), str):
                return self.error(request_id, -32602, "Invalid initialize.")
            version = args["protocolVersion"]
            self.protocol = version if version in SUPPORTED else SUPPORTED[0]
            return self.result(request_id, {"protocolVersion": self.protocol, "capabilities": {"tools": {}},
                                           "serverInfo": {"name": "llm-gateway-media", "version": "1.0.0"}})
        if method == "ping":
            return self.result(request_id, {})
        if not self.ready:
            return self.error(request_id, -32002, "Server not initialized.")
        if method == "tools/list":
            return self.result(request_id, {"tools": self.editing.available})
        if method != "tools/call":
            return self.error(request_id, -32601, "Method not found.")
        name, payload = args.get("name"), args.get("arguments", {})
        if (not isinstance(name, str) or not isinstance(payload, dict)
                or name not in {x["name"] for x in self.editing.available}):
            return self.error(request_id, -32602, "Invalid tool name or arguments.")
        try:
            return self.tool_result(request_id, self.editing.call(name, payload))
        except MediaError as exc:
            return self.tool_result(request_id, {"error": exc.code, "message": str(exc)}, failed=True)
        except (OSError, UnicodeError, ValueError, RecursionError):
            return self.tool_result(request_id, {"error": "workspace_io", "message": "Could not process the local media request."},
                                    failed=True)

    def tool_result(self, request_id, value, failed=False):
        result = {"content": [{"type": "text", "text": json.dumps(value, ensure_ascii=True, separators=(",", ":"))}],
                  "isError": failed}
        if not failed and self.protocol != "2025-03-26":
            result["structuredContent"] = value
        return self.result(request_id, result)

    @staticmethod
    def error(request_id, code, message):
        return {"jsonrpc": "2.0", "id": request_id, "error": {"code": code, "message": message}}

    @staticmethod
    def result(request_id, value):
        return {"jsonrpc": "2.0", "id": request_id, "result": value}

    def serve(self, source, destination):
        while frame := source.readline(MAX_FRAME + 1):
            if len(frame) > MAX_FRAME:
                while frame and not frame.endswith(b"\n"):
                    frame = source.readline(MAX_FRAME + 1)
                reply = self.error(None, -32700, "Request exceeds the size limit.")
            else:
                try:
                    reply = self.message(strict_json(frame))
                except (ValueError, RecursionError):
                    reply = self.error(None, -32700, "Parse error.")
            if reply is not None:
                destination.write(json.dumps(reply, ensure_ascii=True, separators=(",", ":")).encode("utf-8") + b"\n")
                destination.flush()


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project", required=True)
    parser.add_argument("--ffmpeg", default="ffmpeg")
    parser.add_argument("--ffprobe", default="ffprobe")
    parser.add_argument("--gateway-port", default=8317, type=int)
    args = parser.parse_args(argv)

    # Do not inherit either ASR setting into child FFmpeg/ffprobe processes.
    key = os.environ.pop("LLMGATEWAY_LOCAL_API_KEY", "")
    provider = os.environ.pop("LLMGATEWAY_BAILIAN_ASR_PROVIDER_ID", "")
    try:
        workspace = Workspace(Path(args.project), create=True)
        create_inbox(workspace)
        require(1 <= args.gateway_port <= 65535, "Invalid local gateway port.")
        require(bool(key) == bool(provider), "Configure both ASR environment variables, or neither.")
        require(len(key) <= 512 and all(32 < ord(c) < 127 for c in key) and
                len(provider) <= 96 and not any(ord(c) < 32 for c in provider), "Invalid ASR configuration.")
        asr = LocalAsr(args.gateway_port, key, provider) if key else None
        Server(EditingTools(workspace, args.ffmpeg, args.ffprobe, asr)).serve(sys.stdin.buffer, sys.stdout.buffer)
        return 0
    except BrokenPipeError:
        return 0
    except (MediaError, OSError):
        print("Could not start the local media MCP server. Check its project and ASR configuration.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
