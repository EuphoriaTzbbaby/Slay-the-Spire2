import asyncio
import base64
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
import struct
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from unittest.mock import AsyncMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
from spire_voice.xiaomianhua import (
    AutoSpeech,
    XiaomianhuaServiceHost,
    XiaomianhuaSpeech,
    XiaomianhuaUnavailableError,
    derive_endpoints,
    resample_to_16k,
    split_sentences,
    transcribe_pcm,
)
from websockets.asyncio.server import serve


class FakePlayer:
    def __init__(self):
        self.chunks = []
        self.finished = False
        self.aborted = False

    def write(self, pcm: bytes) -> None:
        self.chunks.append(pcm)

    def finish(self) -> None:
        self.finished = True

    def abort(self) -> None:
        self.aborted = True


class XiaomianhuaHelperTests(unittest.TestCase):
    def test_derive_endpoints(self):
        self.assertEqual(
            derive_endpoints("ws://127.0.0.1:8000/ws/call"),
            ("http://127.0.0.1:8000", "http://127.0.0.1:8000/api/health"),
        )
        self.assertEqual(
            derive_endpoints("wss://example.ts.net:8443/ws/call"),
            ("https://example.ts.net:8443", "https://example.ts.net:8443/api/health"),
        )
        with self.assertRaises(ValueError):
            derive_endpoints("http://127.0.0.1:8000/ws/call")

    def test_split_sentences_respects_max_chars_and_punctuation(self):
        self.assertEqual(split_sentences("  "), [])
        self.assertEqual(split_sentences("你好，我是小棉花。", max_chars=20), ["你好，我是小棉花。"])
        text = "第一句比较短。第二句也在这里！第三句稍微长一点，需要拆开，确保不会超过单次限制。"
        parts = split_sentences(text, max_chars=16)
        self.assertTrue(len(parts) >= 3)
        self.assertTrue(all(len(part) <= 16 for part in parts))
        self.assertEqual("".join(parts), text)

    def test_resample_to_16k(self):
        pcm16 = struct.pack("<4h", 100, 200, 300, 400)
        self.assertEqual(resample_to_16k(pcm16, 16000), pcm16)
        pcm48 = struct.pack("<6h", 100, 100, 100, 400, 400, 400)
        self.assertEqual(struct.unpack("<2h", resample_to_16k(pcm48, 48000)), (100, 400))
        pcm8 = struct.pack("<2h", 100, 300)
        self.assertEqual(struct.unpack("<4h", resample_to_16k(pcm8, 8000)), (100, 200, 300, 300))

    def test_transcribe_pcm_sends_hotwords_and_returns_refined_text(self):
        captured = {}

        class Handler(BaseHTTPRequestHandler):
            def do_POST(self):
                length = int(self.headers.get("Content-Length", "0"))
                captured["body"] = self.rfile.read(length)
                captured["hotwords"] = self.headers.get("X-Hotwords")
                payload = json.dumps({"text": "这三张抓哪张比较好", "asr_ms": 95}, ensure_ascii=False).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)

            def log_message(self, format, *args):
                pass

        httpd = HTTPServer(("127.0.0.1", 0), Handler)
        port = httpd.server_address[1]
        thread = threading.Thread(target=httpd.serve_forever, daemon=True)
        thread.start()
        try:
            pcm = struct.pack("<8h", *([1000] * 8))
            result = transcribe_pcm(pcm, 16000, f"http://127.0.0.1:{port}/api/asr")
            self.assertEqual(result, "这三张抓哪张比较好")
            self.assertEqual(captured["body"], pcm)
            decoded = json.loads(base64.b64decode(captured["hotwords"]).decode("utf-8"))
            self.assertTrue(any(entry["word"] == "抓哪张" for entry in decoded))
            self.assertIsNone(transcribe_pcm(pcm, 16000, "http://127.0.0.1:1/api/asr", timeout=0.2))
        finally:
            httpd.shutdown()
            httpd.server_close()


class XiaomianhuaSpeechTests(unittest.IsolatedAsyncioTestCase):
    async def test_streaming_speak_checks_origin_filters_stale_turn_and_reuses_connection(self):
        seen_origins = []
        seen_requests = []
        connections = 0

        async def handler(ws):
            nonlocal connections
            connections += 1
            seen_origins.append(ws.request.headers.get("Origin"))
            await ws.send(json.dumps({"type": "ready", "voice": "xiaomianhua"}))
            async for raw in ws:
                msg = json.loads(raw)
                seen_requests.append(msg)
                if msg.get("type") == "speak":
                    turn = msg["turn"]
                    await ws.send(json.dumps({"type": "transcript", "turn": turn, "text": msg["text"]}))
                    await ws.send(json.dumps({"type": "audio_start", "turn": turn, "tts_ms": 120}))
                    # Stale turn frame and malformed odd-length frame must be ignored.
                    await ws.send(struct.pack("<I", turn + 99) + b"\x01\x02\x03\x04")
                    await ws.send(struct.pack("<I", turn) + b"\x01\x02\x03")
                    await ws.send(struct.pack("<I", turn) + b"\x10\x00\x20\x00")
                    await ws.send(json.dumps({"type": "done", "turn": turn}))

        server = await serve(handler, "127.0.0.1", 0)
        port = server.sockets[0].getsockname()[1]
        players = []

        def make_player():
            player = FakePlayer()
            players.append(player)
            return player

        speaker = XiaomianhuaSpeech(
            f"ws://127.0.0.1:{port}/ws/call",
            ready_timeout=3,
            segment_timeout=3,
            max_segment_chars=12,
            player_factory=make_player,
        )
        try:
            with patch("spire_voice.xiaomianhua.system_audio_status", return_value={}):
                await speaker.speak("先打打击。再加防御。")
                await speaker.speak("下一回合继续。")
        finally:
            await speaker.close()
            server.close()
            await server.wait_closed()

        self.assertEqual(connections, 1)
        self.assertEqual(seen_origins, [f"http://127.0.0.1:{port}"])
        self.assertEqual([req["turn"] for req in seen_requests], [1, 2])
        self.assertEqual(len(players), 2)
        self.assertEqual(players[0].chunks, [b"\x10\x00\x20\x00"])
        self.assertTrue(players[0].finished and not players[0].aborted)
        self.assertEqual(players[1].chunks, [b"\x10\x00\x20\x00"])
        self.assertTrue(players[1].finished and not players[1].aborted)

    async def test_cancel_aborts_player_and_sends_interrupt(self):
        interrupt_received = asyncio.Event()
        first_chunk_sent = asyncio.Event()

        async def handler(ws):
            await ws.send(json.dumps({"type": "ready", "voice": "xiaomianhua"}))
            async for raw in ws:
                msg = json.loads(raw)
                if msg.get("type") == "speak":
                    turn = msg["turn"]
                    await ws.send(struct.pack("<I", turn) + b"\x11\x00\x22\x00")
                    first_chunk_sent.set()
                elif msg.get("type") == "interrupt":
                    interrupt_received.set()

        server = await serve(handler, "127.0.0.1", 0)
        port = server.sockets[0].getsockname()[1]
        player = FakePlayer()
        speaker = XiaomianhuaSpeech(
            f"ws://127.0.0.1:{port}/ws/call",
            ready_timeout=3,
            segment_timeout=10,
            player_factory=lambda: player,
        )
        try:
            with patch("spire_voice.xiaomianhua.system_audio_status", return_value={}):
                task = asyncio.create_task(speaker.speak("这一句会在播报中途被打断。"))
                await asyncio.wait_for(first_chunk_sent.wait(), timeout=3)
                await asyncio.sleep(0.05)
                task.cancel()
                with self.assertRaises(asyncio.CancelledError):
                    await task
                await asyncio.wait_for(interrupt_received.wait(), timeout=2)
        finally:
            await speaker.close()
            server.close()
            await server.wait_closed()

        self.assertTrue(player.aborted)
        self.assertFalse(player.finished)

    async def test_auto_speech_falls_back_when_health_is_unavailable(self):
        primary = XiaomianhuaSpeech("ws://127.0.0.1:1/ws/call", player_factory=FakePlayer)
        fallback = AsyncMock()
        auto = AutoSpeech(primary, fallback, health_probe=lambda _url: False)
        with patch("spire_voice.xiaomianhua.system_audio_status", return_value={}):
            await auto.speak("回退测试")
        fallback.speak.assert_awaited_once_with("回退测试")

    async def test_auto_speech_falls_back_when_primary_unreachable_before_audio(self):
        primary = AsyncMock()
        primary.connected = False
        primary.health_url = "http://127.0.0.1:8000/api/health"
        primary.speak.side_effect = XiaomianhuaUnavailableError("连接失败")
        fallback = AsyncMock()
        auto = AutoSpeech(primary, fallback, health_probe=lambda _url: True)
        with patch("spire_voice.xiaomianhua.system_audio_status", return_value={}):
            await auto.speak("连接失败时自动回退")
        primary._close_socket.assert_awaited_once()
        fallback.speak.assert_awaited_once_with("连接失败时自动回退")

    async def test_service_host_launches_only_when_not_running_and_stops_owned(self):
        class FakeProc:
            def __init__(self):
                self.pid = 999999
                self.terminated = False
                self._rc = None

            def poll(self):
                return self._rc

            def terminate(self):
                self.terminated = True
                self._rc = 0

            def wait(self, timeout=None):
                self._rc = 0
                return 0

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            py = root / ".venv" / ("Scripts/python.exe" if sys.platform == "win32" else "bin/python")
            py.parent.mkdir(parents=True)
            py.write_text("", encoding="utf-8")

            launched = []
            proc = FakeProc()

            def fake_launcher(cmd, cwd):
                launched.append((cmd, cwd))
                return proc

            host_external = XiaomianhuaServiceHost(root, "http://127.0.0.1:8000/api/health",
                                                   health_probe=lambda _u: True, launcher=fake_launcher)
            self.assertFalse(host_external.start_background())
            self.assertEqual(launched, [])

            host = XiaomianhuaServiceHost(root, "http://127.0.0.1:8000/api/health",
                                          health_probe=lambda _u: False, launcher=fake_launcher)
            self.assertTrue(host.start_background())
            self.assertEqual(len(launched), 1)
            # Second call is idempotent while owned process is still running.
            self.assertTrue(host.start_background())
            self.assertEqual(len(launched), 1)
            with patch.dict(os.environ, {"PATH": "/usr/bin:/bin", "STEAM_APP_BUNDLE_PATH": "/Applications/Steam.app",
                                         "SENTRY_GODOT_LIB_PATH": "/tmp/sentry"}):
                built = host._build_env()
                self.assertNotIn("STEAM_APP_BUNDLE_PATH", built)
                self.assertNotIn("SENTRY_GODOT_LIB_PATH", built)
                if sys.platform == "darwin":
                    self.assertIn("/opt/homebrew/bin", built["PATH"].split(":"))

            if sys.platform != "win32" and hasattr(os, "killpg"):
                with patch("os.killpg", side_effect=lambda _pid, _sig: proc.terminate()):
                    host.stop()
            else:
                host.stop()
            self.assertTrue(proc.terminated)
            self.assertFalse(host.is_running_owned())

    async def test_warmup_preconnects_ws_in_background(self):
        ready_sent = asyncio.Event()

        async def handler(ws):
            await ws.send(json.dumps({"type": "ready", "voice": "xiaomianhua"}))
            ready_sent.set()
            try:
                async for _ in ws:
                    pass
            except Exception:
                pass

        server = await serve(handler, "127.0.0.1", 0)
        port = server.sockets[0].getsockname()[1]
        speaker = XiaomianhuaSpeech(
            f"ws://127.0.0.1:{port}/ws/call",
            ready_timeout=3,
            health_probe=lambda _url: True,
            player_factory=FakePlayer,
        )
        try:
            await speaker.warmup()
            await asyncio.wait_for(ready_sent.wait(), timeout=3)
            await asyncio.sleep(0.05)
            self.assertTrue(speaker.connected)
        finally:
            await speaker.close()
            server.close()
            await server.wait_closed()

    async def test_auto_speech_does_not_fallback_on_cancel(self):
        primary = AsyncMock()
        primary.connected = True
        primary.health_url = "http://127.0.0.1:8000/api/health"
        primary.speak.side_effect = asyncio.CancelledError()
        fallback = AsyncMock()
        auto = AutoSpeech(primary, fallback, health_probe=lambda _url: True)
        with patch("spire_voice.xiaomianhua.system_audio_status", return_value={}):
            with self.assertRaises(asyncio.CancelledError):
                await auto.speak("取消不回退")
        fallback.speak.assert_not_awaited()

    async def test_muted_system_blocks_before_network(self):
        primary = AsyncMock()
        primary.connected = False
        primary.health_url = "http://127.0.0.1:8000/api/health"
        fallback = AsyncMock()
        probe_called = False

        def probe(_url):
            nonlocal probe_called
            probe_called = True
            return True

        auto = AutoSpeech(primary, fallback, health_probe=probe)
        with patch("spire_voice.xiaomianhua.system_audio_status", return_value={"output_muted": True}):
            with self.assertRaisesRegex(RuntimeError, "静音"):
                await auto.speak("静音不播报")
        self.assertFalse(probe_called)
        primary.speak.assert_not_awaited()
        fallback.speak.assert_not_awaited()


if __name__ == "__main__":
    unittest.main()
