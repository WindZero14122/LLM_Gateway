import base64
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
import unittest
import wave

SERVER = Path(__file__).with_name("media_workspace_mcp.py")
TOKEN = "synthetic-key-do-not-log"
PROVIDER = "synthetic-bailian"


def req(i, method, params=None):
    result = {"jsonrpc": "2.0", "method": method}
    if i is not None:
        result["id"] = i
    if params is not None:
        result["params"] = params
    return result


def call(i, name, **args):
    return req(i, "tools/call", {"name": name, "arguments": args})


def start(version="2025-11-25"):
    return [req(1, "initialize", {"protocolVersion": version, "capabilities": {},
                                  "clientInfo": {"name": "tests", "version": "1"}}),
            req(None, "notifications/initialized")]


def as_text(reply):
    return json.loads(reply["result"]["content"][0]["text"])


class MediaMcpTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="llm gateway 剪辑 ")
        self.addCleanup(temp.cleanup)
        self.home = Path(temp.name)
        self.project = self.home / "project"

    def invoke(self, events, port=None):
        cmd = [sys.executable, str(SERVER), "--project", str(self.project)]
        settings = dict(os.environ)
        settings.pop("LLMGATEWAY_LOCAL_API_KEY", None)
        settings.pop("LLMGATEWAY_BAILIAN_ASR_PROVIDER_ID", None)
        if port is not None:
            settings.update(LLMGATEWAY_LOCAL_API_KEY=TOKEN, LLMGATEWAY_BAILIAN_ASR_PROVIDER_ID=PROVIDER)
            cmd.extend(["--gateway-port", str(port)])
        packet = b"".join((json.dumps(e, ensure_ascii=False).encode() if not isinstance(e, bytes) else e) + b"\n"
                          for e in events)
        p = subprocess.run(cmd, input=packet, capture_output=True, check=False, timeout=90, env=settings)
        self.assertEqual(0, p.returncode, p.stderr.decode(errors="replace"))
        self.assertNotIn(TOKEN.encode(), p.stdout + p.stderr)
        return [json.loads(line) for line in p.stdout.splitlines()]

    def test_protocol_and_unconfigured_cloud_tool(self):
        messages = self.invoke([req("too-early", "tools/list"), *start("2025-03-26"),
                                req(3, "tools/list"), b"not-json",
                                b" " * (256 * 1024 + 5), req(4, "ping"),
                                call(5, "media_list_assets"), call(6, "media_read_timeline")])
        self.assertEqual([-32002, -32700, -32700], [r["error"]["code"] for r in messages if "error" in r])
        by_id = {r["id"]: r for r in messages if r["id"] is not None}
        self.assertEqual("2025-03-26", by_id[1]["result"]["protocolVersion"])
        self.assertEqual({"tools": {}}, by_id[1]["result"]["capabilities"])
        self.assertNotIn("media_transcribe", [t["name"] for t in by_id[3]["result"]["tools"]])
        self.assertEqual({}, by_id[4]["result"])
        self.assertEqual({"assets": []}, as_text(by_id[5]))
        self.assertNotIn("structuredContent", by_id[5]["result"])
        self.assertEqual("timeline_missing", as_text(by_id[6])["error"])

    def test_project_boundary_rejects_paths_and_shell_arguments(self):
        self.project.mkdir()
        other = self.home / "outside.wav"
        other.write_bytes(b"not media")
        inbox = self.project / "inbox"
        inbox.mkdir()
        linked = inbox / "staged.wav"
        try:
            linked.symlink_to(other)
        except (OSError, NotImplementedError):
            linked = None
        extra = [call(8, "media_import", filename="staged.wav")] if linked else []
        messages = self.invoke([*start(),
                                call(2, "media_import", filename="../outside.wav"),
                                call(3, "media_import", filename=str(other)),
                                call(4, "media_import", filename="C:\\Users\\me\\outside.wav"),
                                call(5, "media_import", filename="abc.wav:secret"),
                                call(6, "media_export", ffmpeg="attacker-tool"),
                                call(7, "media_save_timeline", timeline={"version": 1, "clips": [
                                    {"asset_id": "../secrets", "start_ms": 0, "end_ms": 500}]}), *extra])
        for reply in messages[1:]:
            self.assertTrue(reply["result"]["isError"], reply)
        self.assertFalse((self.project / "timeline.json").exists())
        self.assertFalse(list((self.project / "assets").iterdir()))

    @unittest.skipUnless(shutil.which("ffmpeg") and shutil.which("ffprobe"), "FFmpeg required for integration")
    def test_mcp_synthetic_interview_transcribe_cut_caption_mix_and_export(self):
        def native(tool, *args):
            return subprocess.run([tool, *map(str, args)], capture_output=True, check=True, timeout=30).stdout

        inbox = self.project / "inbox"
        inbox.mkdir(parents=True)
        interview, filler, voice = (inbox / "访谈.mp4", inbox / "补镜.mp4", inbox / "旁白.wav")
        native("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "color=red:s=192x108:r=30:d=1.8",
               "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000:duration=1.8",
               "-c:v", "libx264", "-threads", "2", "-c:a", "aac", interview)
        native("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "color=blue:s=108x192:r=30:d=1",
               "-c:v", "libx264", "-threads", "2", filler)
        native("ffmpeg", "-v", "error", "-f", "lavfi", "-i",
               "sine=frequency=660:sample_rate=48000:duration=0.5", voice)
        a, b, c = (hashlib.sha256(p.read_bytes()).hexdigest() for p in (interview, filler, voice))
        words = [{"start_ms": 150, "end_ms": 450, "text": "采访开场", "punctuation": "。"},
                 {"start_ms": 600, "end_ms": 780, "text": "这句删掉", "punctuation": "。"},
                 {"start_ms": 950, "end_ms": 1200, "text": "第二段", "punctuation": "。"}]
        calls = []

        class Stub(BaseHTTPRequestHandler):
            def do_POST(self):
                payload = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
                wav = base64.b64decode(payload.pop("audio_wav_base64"), validate=True)
                with wave.open(io.BytesIO(wav)) as stream:
                    calls.append((self.path, self.headers["Authorization"], payload, stream.getparams()))
                    duration = (stream.getnframes() * 1000 + 15999) // 16000
                result = json.dumps({"text": "采访开场。这句删掉。第二段。", "time_basis": "source",
                                     "duration_ms": duration, "words": words}).encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(result)))
                self.end_headers()
                self.wfile.write(result)

            def log_message(self, *_args):
                pass

        with ThreadingHTTPServer(("127.0.0.1", 0), Stub) as server:
            worker = threading.Thread(target=server.serve_forever)
            worker.start()
            try:
                raw = self.invoke([*start(), req(2, "tools/list"),
                                   call(3, "media_import", filename=interview.name),
                                   call(4, "media_import", filename=filler.name),
                                   call(5, "media_import", filename=voice.name),
                                   call(6, "media_transcribe", asset_id=a, allow_cloud_processing=False),
                                   call(7, "media_transcribe", asset_id=a, allow_cloud_processing=True)], server.server_port)
                by_id = {r["id"]: r for r in raw}
                heard = by_id[7]["result"]["structuredContent"]["words"]
                # The test client uses returned source timings and deliberately omits the middle line.
                start_two = max(0, heard[2]["start_ms"] - 100)
                end_two = min(1800, heard[2]["end_ms"] + 150)
                offset = 500 - start_two
                timeline = {"version": 1,
                            "clips": [{"asset_id": a, "start_ms": 0, "end_ms": 500},
                                      {"asset_id": a, "start_ms": start_two, "end_ms": end_two},
                                      {"asset_id": b, "start_ms": 100, "end_ms": 600}],
                            "captions": [{"start_ms": heard[0]["start_ms"], "end_ms": heard[0]["end_ms"],
                                          "text": heard[0]["text"]},
                                         {"start_ms": heard[2]["start_ms"] + offset, "end_ms": heard[2]["end_ms"] + offset,
                                          "text": heard[2]["text"]}],
                            "narration": {"asset_id": c, "start_ms": 1000}}
                edits = self.invoke([*start(), call(8, "media_save_timeline", timeline=timeline),
                                     call(9, "media_read_timeline"), call(10, "media_preview"),
                                     call(11, "media_export")])
            finally:
                server.shutdown()
                worker.join(timeout=5)

        by_id.update({r["id"]: r for r in edits if r["id"] != 1})
        self.assertIn("media_transcribe", [t["name"] for t in by_id[2]["result"]["tools"]])
        self.assertEqual("cloud_consent_required", as_text(by_id[6])["error"])
        self.assertEqual(words, by_id[7]["result"]["structuredContent"]["words"])
        self.assertEqual({"duration_ms": 1500, "clips": 3}, as_text(by_id[8]))
        self.assertEqual(timeline, as_text(by_id[9])["timeline"])
        self.assertEqual(1, len(calls))
        route, authorization, payload, wav_params = calls[0]
        self.assertEqual("/v1/media/transcriptions", route)
        self.assertEqual("Bearer " + TOKEN, authorization)
        self.assertEqual({"provider_id": PROVIDER, "allow_cloud_processing": True}, payload)
        self.assertEqual((1, 2, 16000), wav_params[:3])

        for i, width in [(10, 640), (11, 1280)]:
            result = as_text(by_id[i])
            self.assertEqual(width, result["width"])
            path = self.project / result["file"]
            text = native("ffmpeg", "-v", "error", "-i", path, "-map", "0:s:0", "-f", "srt", "pipe:1").decode()
            self.assertIn("采访开场", text)
            self.assertIn("第二段", text)
            self.assertIn("00:00:00,600 --> 00:00:00,850", text)
            self.assertNotIn("这句删掉", text)
            # B-roll is blue, unlike the source interview.
            pixel = native("ffmpeg", "-v", "error", "-ss", "1.25", "-i", path, "-frames:v", "1",
                           "-vf", "crop=2:2:(iw-2)/2:(ih-2)/2", "-c:v", "rawvideo", "-threads", "1",
                           "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1")
            self.assertGreater(pixel[2], pixel[0] + 100)


if __name__ == "__main__":
    unittest.main()
