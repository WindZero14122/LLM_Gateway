import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

CLI = Path(__file__).with_name("media_workspace.py")


class MediaWorkspaceTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="llm gateway 媒体 ")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.project = self.root / "project space"
        self.command("init")

    def command(self, action, *args, ok=True):
        p = subprocess.run([sys.executable, str(CLI), "--project", str(self.project), action,
                            *map(str, args)], capture_output=True, timeout=45, check=False)
        if not ok:
            self.assertNotEqual(0, p.returncode)
            return json.loads(p.stderr)
        self.assertEqual(0, p.returncode, p.stderr.decode(errors="replace"))
        return json.loads(p.stdout)

    def timeline(self, value):
        path = self.root / "draft.json"
        path.write_text(json.dumps(value, ensure_ascii=False), encoding="utf-8")
        return path

    def native(self, tool, *args):
        return subprocess.run([tool, *map(str, args)], capture_output=True, check=True, timeout=45).stdout

    def test_empty_workspace_and_unsafe_input_rejected(self):
        self.assertEqual([], self.command("list-assets")["assets"])
        for source in ("https://example.test/file.mp4", "not-video.m3u8"):
            self.assertEqual("invalid_input", self.command("import", source, ok=False)["error"])
        self.assertEqual("invalid_input", self.command("preview", ok=False)["error"])
        path = self.timeline({"version": 1, "clips": [{"asset_id": "../hidden", "start_ms": 0, "end_ms": 1000}]})
        self.assertEqual("invalid_input", self.command("set-timeline", path, ok=False)["error"])
        self.assertFalse((self.project / "timeline.json").exists())
        path.write_text('{"version":1,"version":1,"clips":[]}')
        self.assertEqual("invalid_input", self.command("set-timeline", path, ok=False)["error"])

    @unittest.skipUnless(shutil.which("ffmpeg") and shutil.which("ffprobe"), "FFmpeg required for integration")
    def test_import_trim_caption_mix_preview_and_export(self):
        red = self.root / "红色片段.mp4"
        blue = self.root / "第二段.mp4"
        narration = self.root / "旁白.wav"
        self.native("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "color=red:s=192x108:r=30:d=1.8",
                    "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000:duration=1.8",
                    "-c:v", "libx264", "-threads", "2", "-c:a", "aac", red)
        self.native("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "color=blue:s=108x192:r=30:d=1.8",
                    "-c:v", "libx264", "-threads", "2", blue)
        self.native("ffmpeg", "-v", "error", "-f", "lavfi", "-i",
                    "sine=frequency=660:sample_rate=48000:duration=0.7", narration)
        a = self.command("import", red)["asset_id"]
        self.assertEqual(a, self.command("import", red)["asset_id"])
        b = self.command("import", blue)["asset_id"]
        voice = self.command("import", narration)["asset_id"]
        self.assertEqual({a, b, voice}, {asset["asset_id"] for asset in self.command("list-assets")["assets"]})
        self.assertEqual(red.read_bytes(), (self.project / "assets" / (a + ".mp4")).read_bytes())

        doc = {"version": 1, "clips": [
            {"asset_id": a, "start_ms": 200, "end_ms": 1100},
            {"asset_id": b, "start_ms": 400, "end_ms": 1100}],
            "captions": [{"start_ms": 100, "end_ms": 700, "text": "采访：你好"},
                         {"start_ms": 950, "end_ms": 1400, "text": "插入镜头"}],
            "narration": {"asset_id": voice, "start_ms": 550}}
        self.assertEqual(1600, self.command("set-timeline", self.timeline(doc))["duration_ms"])
        kept = (self.project / "timeline.json").read_bytes()
        doc["clips"][0]["end_ms"] = 3000
        self.assertEqual("invalid_input", self.command("set-timeline", self.timeline(doc), ok=False)["error"])
        self.assertEqual(kept, (self.project / "timeline.json").read_bytes())

        for kind, size in [("preview", (640, 360)), ("export", (1280, 720))]:
            data = self.command(kind)
            path = self.project / data["file"]
            self.assertTrue(path.is_file())
            meta = json.loads(self.native("ffprobe", "-v", "error", "-show_streams", "-show_format",
                                         "-of", "json", path))
            video, audio, subtitles = meta["streams"]
            self.assertEqual(size, (video["width"], video["height"]))
            self.assertEqual(("h264", "aac", "mov_text"),
                             (video["codec_name"], audio["codec_name"], subtitles["codec_name"]))
            self.assertAlmostEqual(1.6, float(meta["format"]["duration"]), delta=0.06)

            def center(time):
                return self.native("ffmpeg", "-v", "error", "-ss", time, "-i", path, "-frames:v", "1",
                                   "-vf", "crop=2:2:(iw-2)/2:(ih-2)/2",
                                   "-c:v", "rawvideo", "-threads", "1", "-pix_fmt", "rgb24",
                                   "-f", "rawvideo", "pipe:1")[:3]

            red_pixel, blue_pixel = center("0.30"), center("1.20")
            self.assertEqual(3, len(red_pixel))
            self.assertGreater(red_pixel[0], red_pixel[2] + 100)
            self.assertGreater(blue_pixel[2], blue_pixel[0] + 100)
            srt = self.native("ffmpeg", "-v", "error", "-i", path, "-map", "0:s:0", "-f", "srt", "pipe:1")
            self.assertIn("采访：你好".encode(), srt)
            self.assertIn("插入镜头".encode(), srt)

            # The second video input is silent. During the VO it has audio, afterwards it returns to silence.
            def audio_bytes(start, duration):
                return self.native("ffmpeg", "-v", "error", "-ss", start, "-i", path, "-t", duration,
                                   "-map", "0:a:0", "-f", "s16le", "pipe:1")
            import struct
            def peak(raw):
                return max((abs(value[0]) for value in struct.iter_unpack("<h", raw)), default=0)
            self.assertGreater(peak(audio_bytes("0.98", "0.12")), 500)
            self.assertLess(peak(audio_bytes("1.39", "0.10")), 100)

    @unittest.skipUnless(shutil.which("ffmpeg") and shutil.which("ffprobe"), "FFmpeg required for integration")
    def test_off_grid_cuts_do_not_accumulate_frame_drift(self):
        source = self.root / "source.mp4"
        self.native("ffmpeg", "-v", "error", "-f", "lavfi", "-i", "color=green:s=192x108:r=30:d=1",
                    "-c:v", "libx264", "-threads", "1", source)
        asset = self.command("import", source)["asset_id"]
        cuts = [{"asset_id": asset, "start_ms": 115, "end_ms": 225}] * 12
        self.assertEqual(1320, self.command("set-timeline", self.timeline({"version": 1, "clips": cuts}))["duration_ms"])
        data = self.command("preview")
        count = self.native("ffprobe", "-v", "error", "-count_frames", "-select_streams", "v:0",
                            "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", self.project / data["file"])
        self.assertEqual(b"40", count.strip())


if __name__ == "__main__":
    unittest.main()
