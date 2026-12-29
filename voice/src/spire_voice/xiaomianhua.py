from __future__ import annotations

import asyncio
import base64
import json
import os
import re
import signal
import struct
import subprocess
import sys
import time
import urllib.error
import urllib.request
from array import array
from pathlib import Path
from urllib.parse import urlparse

from .audio import SystemSpeech, system_audio_status

DEFAULT_XIAOMIANHUA_URL = "ws://127.0.0.1:8000/ws/call"
PCM_SAMPLE_RATE = 24000
PCM_CHANNELS = 1
MAX_SEGMENT_CHARS = 60
_TURN_MASK = 0xFFFFFFFF


STS2_HOTWORDS = [
    {"word": "铁甲战士", "aliases": ["铁甲战神", "铁甲"]},
    {"word": "静默猎手", "aliases": ["沉默猎手", "静默"]},
    {"word": "故障机器人", "aliases": ["故障机器", "机器人"]},
    {"word": "储君", "aliases": ["除军", "出君"]},
    {"word": "亡灵契约师", "aliases": ["亡灵契约"]},
    {"word": "愚者", "aliases": ["鱼者", "余者"]},
    {"word": "涅奥", "aliases": ["捏奥", "聂奥", "你奥"]},
    {"word": "羽翼之靴", "aliases": ["雨翼之靴", "羽翼之鞋"]},
    {"word": "抓哪张", "aliases": ["抓那张", "拿哪张", "选哪张"]},
    {"word": "删牌", "aliases": ["山牌", "三牌"]},
    {"word": "遗物", "aliases": ["义务", "衣物", "异物"]},
    {"word": "药水", "aliases": ["要水", "药睡"]},
    {"word": "篝火", "aliases": ["狗火", "勾火"]},
    {"word": "精英", "aliases": ["金英", "京英"]},
    {"word": "到你了", "aliases": ["倒你了", "道你了"]},
    {"word": "你来打", "aliases": ["你来大"]},
    {"word": "跳过", "aliases": ["条过", "调过"]},
    {"word": "只说答案", "aliases": ["自说答案"]},
    {"word": "奶龙", "aliases": ["乃龙", "耐龙"]},
    {"word": "小棉花", "aliases": ["小绵花", "小棉华"]},
    {"word": "队友", "aliases": ["对友", "队有"]},
    {"word": "队友手牌", "aliases": ["对有手牌", "队友手排"]},
    {"word": "队友奖励", "aliases": ["对有奖励", "队友讲理"]},
    {"word": "队友下一步", "aliases": ["对有下一步"]},
    {"word": "只出一张", "aliases": ["只出一章"]},
    {"word": "先叠甲", "aliases": ["先迭甲"]},
    {"word": "集火", "aliases": ["集伙"]},
    {"word": "格挡", "aliases": ["格档"]},
]


def resample_to_16k(pcm: bytes, sample_rate: int) -> bytes:
    """Convert mono s16le PCM from 8/16/32/48 kHz to 16 kHz without external dependencies."""
    if not pcm or sample_rate == 16000:
        return pcm
    samples = array("h")
    samples.frombytes(pcm[:len(pcm) - (len(pcm) % 2)])
    if not samples:
        return b""
    if sample_rate in (32000, 48000):
        step = sample_rate // 16000
        out = array("h", (sum(samples[i:i + step]) // step for i in range(0, len(samples) - step + 1, step)))
        return out.tobytes()
    if sample_rate == 8000:
        out = array("h")
        for i in range(len(samples) - 1):
            a, b = samples[i], samples[i + 1]
            out.append(a)
            out.append((a + b) // 2)
        out.append(samples[-1])
        out.append(samples[-1])
        return out.tobytes()
    return pcm


def transcribe_pcm(
    pcm: bytes,
    sample_rate: int,
    asr_url: str,
    *,
    hotwords: list[dict] | None = STS2_HOTWORDS,
    timeout: float = 4.0,
) -> str | None:
    """Refine a completed utterance with local Paraformer /api/asr; returns None on any failure."""
    pcm16k = resample_to_16k(pcm, sample_rate)
    if not pcm16k:
        return None
    headers = {"Content-Type": "application/octet-stream", "Accept": "application/json"}
    if hotwords:
        encoded = base64.b64encode(json.dumps(hotwords, ensure_ascii=False).encode("utf-8")).decode("ascii")
        headers["X-Hotwords"] = encoded
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    request = urllib.request.Request(asr_url, data=pcm16k, headers=headers, method="POST")
    try:
        with opener.open(request, timeout=timeout) as response:
            if response.status != 200:
                return None
            data = json.loads(response.read().decode("utf-8"))
        text = data.get("text") if isinstance(data, dict) else None
        return text.strip() if isinstance(text, str) and text.strip() else None
    except (OSError, ValueError, urllib.error.URLError):
        return None


def derive_endpoints(ws_url: str) -> tuple[str, str]:
    """Derive WebSocket Origin and HTTP health URL from the ws/wss endpoint."""
    parsed = urlparse(ws_url)
    if parsed.scheme not in ("ws", "wss") or not parsed.netloc:
        raise ValueError(f"无效的小棉花服务地址：{ws_url}")
    http_scheme = "https" if parsed.scheme == "wss" else "http"
    origin = f"{http_scheme}://{parsed.netloc}"
    return origin, f"{origin}/api/health"


def split_sentences(text: str, max_chars: int = MAX_SEGMENT_CHARS) -> list[str]:
    """Split Chinese/English text into natural chunks to stay below the 450-token TTS cap."""
    cleaned = re.sub(r"\s+", " ", text).strip()
    if not cleaned:
        return []
    if len(cleaned) <= max_chars:
        return [cleaned]

    strong_parts = [part.strip() for part in re.findall(r"[^。！？!?\n；;]+[。！？!?\n；;]*", cleaned) if part.strip()]
    units: list[str] = []
    for part in strong_parts:
        if len(part) <= max_chars:
            units.append(part)
            continue
        weak_parts = [sub.strip() for sub in re.findall(r"[^，、,:：]+[，、,:：]*", part) if sub.strip()]
        for sub in weak_parts:
            if len(sub) <= max_chars:
                units.append(sub)
            else:
                for start in range(0, len(sub), max_chars):
                    chunk = sub[start:start + max_chars].strip()
                    if chunk:
                        units.append(chunk)

    merged: list[str] = []
    for unit in units:
        if merged and len(merged[-1]) + len(unit) <= max_chars:
            merged[-1] += unit
        else:
            merged.append(unit)
    return merged


def probe_health(health_url: str, timeout: float = 0.5) -> bool:
    """Check local VoiceChat AI /api/health without going through any system proxy."""
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    request = urllib.request.Request(health_url, headers={"Accept": "application/json"})
    try:
        with opener.open(request, timeout=timeout) as response:
            if response.status != 200:
                return False
            data = json.loads(response.read().decode("utf-8"))
        return isinstance(data, dict) and data.get("app") == "voicechat-ai" and data.get("realtime") is True
    except (OSError, ValueError, urllib.error.URLError):
        return False


class XiaomianhuaRefiner:
    """Verify the local voice endpoint before sending speech. Briefly back off when offline."""

    def __init__(self, ws_url: str):
        origin, self.health_url = derive_endpoints(ws_url)
        self.asr_url = f"{origin}/api/asr"
        self.retry_after = 0.0

    def __call__(self, pcm: bytes, rate: int) -> str | None:
        if time.monotonic() < self.retry_after:
            return None
        if not probe_health(self.health_url, timeout=.25):
            self.retry_after = time.monotonic() + 2
            return None
        return transcribe_pcm(pcm, rate, self.asr_url, timeout=2.0)


class _SoundDevicePlayer:
    """Low-latency 24 kHz mono s16le PCM output via sounddevice, supporting instant abort."""

    def __init__(self, sample_rate: int = PCM_SAMPLE_RATE, channels: int = PCM_CHANNELS):
        import sounddevice as sd
        self._stream = sd.RawOutputStream(
            samplerate=sample_rate,
            channels=channels,
            dtype="int16",
            blocksize=1200,
        )
        self._stream.start()
        self._closed = False

    def write(self, pcm: bytes) -> None:
        if not self._closed and pcm:
            self._stream.write(pcm)

    def finish(self) -> None:
        if self._closed:
            return
        self._closed = True
        try:
            self._stream.stop()
        finally:
            self._stream.close()

    def abort(self) -> None:
        if self._closed:
            return
        self._closed = True
        try:
            self._stream.abort()
        finally:
            self._stream.close()


class XiaomianhuaUnavailableError(RuntimeError):
    """Raised when the Xiaomianhua service cannot be reached before any audio starts."""


class XiaomianhuaServiceHost:
    """Optionally starts and reaps a local VoiceChat AI backend without touching external instances."""

    def __init__(self, service_dir: Path | str | None, health_url: str, *, health_probe=probe_health, launcher=None):
        self.service_dir = Path(service_dir) if service_dir else None
        self.health_url = health_url
        self._health_probe = health_probe
        self._launcher = launcher
        self._process = None
        self._started_once = False

    def _python_executable(self) -> Path | None:
        if self.service_dir is None:
            return None
        candidate = self.service_dir / ".venv" / ("Scripts/python.exe" if sys.platform == "win32" else "bin/python")
        return candidate if candidate.is_file() else None

    def is_running_owned(self) -> bool:
        return self._process is not None and self._process.poll() is None

    def _build_env(self) -> dict[str, str]:
        env = dict(os.environ)
        for key in list(env):
            if key.startswith(("STEAM_", "Steam", "DYLD_", "LD_")) or key == "SENTRY_GODOT_LIB_PATH":
                env.pop(key, None)
        if sys.platform == "darwin":
            extra = ["/opt/homebrew/bin", "/opt/homebrew/sbin", "/usr/local/bin"]
            current = [p for p in env.get("PATH", "").split(":") if p]
            merged = []
            for p in extra + current + ["/usr/bin", "/bin", "/usr/sbin", "/sbin"]:
                if p not in merged:
                    merged.append(p)
            env["PATH"] = ":".join(merged)
        env["PYTHONUTF8"] = "1"
        env["PYTHONUNBUFFERED"] = "1"
        return env

    def start_background(self) -> bool:
        if self.service_dir is None or self.is_running_owned():
            return self.is_running_owned()
        if self._health_probe(self.health_url):
            return False
        python = self._python_executable()
        if python is None:
            return False
        cmd = [str(python), "-m", "backend.desktop_service"]
        if self._launcher is not None:
            self._process = self._launcher(cmd, self.service_dir)
        else:
            kwargs = {
                "cwd": str(self.service_dir),
                "env": self._build_env(),
                "stdin": subprocess.DEVNULL,
                "stdout": subprocess.DEVNULL,
                "stderr": subprocess.DEVNULL,
            }
            if sys.platform != "win32":
                kwargs["start_new_session"] = True
            self._process = subprocess.Popen(cmd, **kwargs)
        self._started_once = True
        print("[voice] 已在后台按需启动小棉花语音后端。", flush=True)
        return True

    async def wait_until_ready(self, timeout: float = 30.0) -> bool:
        deadline = asyncio.get_running_loop().time() + timeout
        while asyncio.get_running_loop().time() < deadline:
            if await asyncio.to_thread(self._health_probe, self.health_url):
                return True
            if self._process is not None and self._process.poll() is not None:
                return False
            await asyncio.sleep(0.3)
        return await asyncio.to_thread(self._health_probe, self.health_url)

    def stop(self) -> None:
        process, self._process = self._process, None
        if process is None or process.poll() is not None:
            return
        try:
            if sys.platform != "win32" and hasattr(os, "killpg"):
                try:
                    os.killpg(process.pid, signal.SIGTERM)
                except ProcessLookupError:
                    return
            else:
                process.terminate()
            try:
                process.wait(timeout=3)
            except subprocess.TimeoutExpired:
                if sys.platform != "win32" and hasattr(os, "killpg"):
                    try:
                        os.killpg(process.pid, signal.SIGKILL)
                    except ProcessLookupError:
                        return
                else:
                    process.kill()
                process.wait(timeout=3)
        except Exception:
            pass


class XiaomianhuaSpeech:
    """Streaming TTS client for local VoiceChat AI (Xiaomianhua) over WebSocket /ws/call."""

    def __init__(
        self,
        ws_url: str = DEFAULT_XIAOMIANHUA_URL,
        *,
        service_dir: Path | str | None = None,
        ready_timeout: float = 90.0,
        segment_timeout: float = 60.0,
        open_timeout: float = 5.0,
        startup_timeout: float = 30.0,
        max_segment_chars: int = MAX_SEGMENT_CHARS,
        player_factory=_SoundDevicePlayer,
        health_probe=probe_health,
        service_host: XiaomianhuaServiceHost | None = None,
    ):
        self.ws_url = ws_url
        self.origin, self.health_url = derive_endpoints(ws_url)
        self.asr_url = f"{self.origin}/api/asr"
        self.ready_timeout = ready_timeout
        self.segment_timeout = segment_timeout
        self.open_timeout = open_timeout
        self.startup_timeout = startup_timeout
        self.max_segment_chars = max_segment_chars
        self._player_factory = player_factory
        self._health_probe = health_probe
        self.host = service_host if service_host is not None else (
            XiaomianhuaServiceHost(service_dir, self.health_url, health_probe=health_probe) if service_dir else None
        )
        self._ws = None
        self._turn = 0
        self._lock = asyncio.Lock()
        self._warmup_task: asyncio.Task | None = None

    async def _warmup_connection(self) -> None:
        try:
            if self.host is not None:
                await asyncio.to_thread(self.host.start_background)
                ready = await self.host.wait_until_ready(self.startup_timeout)
                if not ready:
                    return
            elif not await asyncio.to_thread(self._health_probe, self.health_url):
                return
            async with self._lock:
                await self._ensure_connected()
            print("[voice] 小棉花流式语音已预热就绪。", flush=True)
        except asyncio.CancelledError:
            raise
        except Exception:
            pass

    async def warmup(self) -> None:
        if self.connected:
            return
        if self.host is not None:
            await asyncio.to_thread(self.host.start_background)
        if self._warmup_task is None or self._warmup_task.done():
            self._warmup_task = asyncio.create_task(self._warmup_connection())

    @property
    def connected(self) -> bool:
        return self._ws is not None and getattr(self._ws, "state", None) is not None and self._ws.state.name == "OPEN"

    def _next_turn(self) -> int:
        self._turn = (self._turn + 1) & _TURN_MASK
        if self._turn == 0:
            self._turn = 1
        return self._turn

    async def _close_socket(self) -> None:
        ws, self._ws = self._ws, None
        if ws is not None:
            try:
                await ws.close()
            except Exception:
                pass

    async def close(self) -> None:
        task, self._warmup_task = self._warmup_task, None
        if task is not None and not task.done():
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)
        async with self._lock:
            await self._close_socket()
        if self.host is not None:
            await asyncio.to_thread(self.host.stop)

    async def _ensure_connected(self):
        if self.connected:
            return self._ws
        if self.host is not None and not await asyncio.to_thread(self._health_probe, self.health_url):
            await asyncio.to_thread(self.host.start_background)
            ready = await self.host.wait_until_ready(self.startup_timeout)
            if not ready:
                raise XiaomianhuaUnavailableError("小棉花语音后端启动超时，暂不可用。")
        await self._close_socket()
        from websockets.asyncio.client import connect
        try:
            ws = await connect(
                self.ws_url,
                origin=self.origin,
                proxy=None,
                open_timeout=self.open_timeout,
                max_size=None,
            )
        except Exception as error:
            raise XiaomianhuaUnavailableError(f"无法连接小棉花语音服务（{self.ws_url}）：{error}") from error

        try:
            async with asyncio.timeout(self.ready_timeout):
                while True:
                    raw = await ws.recv()
                    if isinstance(raw, bytes):
                        continue
                    event = json.loads(raw)
                    if event.get("type") == "error":
                        raise XiaomianhuaUnavailableError(event.get("message", "小棉花语音服务初始化失败。"))
                    if event.get("type") == "ready":
                        self._ws = ws
                        return ws
        except BaseException:
            try:
                await ws.close()
            except Exception:
                pass
            raise

    async def _send_interrupt(self) -> None:
        ws = self._ws
        if ws is None:
            return
        try:
            async with asyncio.timeout(0.5):
                await ws.send(json.dumps({"type": "interrupt"}))
        except Exception:
            await self._close_socket()

    async def _speak_segment(self, segment: str, player, audio_started_ref: list[bool]) -> None:
        for attempt in range(2):
            ws = await self._ensure_connected()
            turn = self._next_turn()
            try:
                await ws.send(json.dumps({"type": "speak", "turn": turn, "text": segment}, ensure_ascii=False))
                received_audio = False
                async with asyncio.timeout(self.segment_timeout):
                    while True:
                        message = await ws.recv()
                        if isinstance(message, bytes):
                            if len(message) < 6 or len(message) % 2:
                                continue
                            if struct.unpack_from("<I", message)[0] != turn:
                                continue
                            received_audio = True
                            audio_started_ref[0] = True
                            await asyncio.to_thread(player.write, message[4:])
                            continue
                        event = json.loads(message)
                        event_type = event.get("type")
                        if event_type == "error":
                            raise RuntimeError(event.get("message", "小棉花语音合成失败。"))
                        if event.get("turn") == turn and event_type == "done":
                            break
                if not received_audio:
                    raise RuntimeError("小棉花本轮结束，但没有收到音频。")
                return
            except asyncio.CancelledError:
                raise
            except XiaomianhuaUnavailableError:
                raise
            except Exception as error:
                await self._close_socket()
                if attempt == 0 and not audio_started_ref[0]:
                    continue
                if not audio_started_ref[0]:
                    raise XiaomianhuaUnavailableError(f"小棉花语音连接中断：{error}") from error
                raise

    async def speak(self, text: str) -> None:
        status = await asyncio.to_thread(system_audio_status)
        if status.get("output_muted"):
            raise RuntimeError("系统扬声器已静音，请解除系统静音后重试；语音服务不会修改系统音量。")
        if status.get("output_volume") == 0:
            raise RuntimeError("系统输出音量为 0，请调高音量后重试。")

        segments = split_sentences(text, self.max_segment_chars)
        if not segments:
            return

        async with self._lock:
            # Connect before opening the output stream so unavailable service fails cleanly.
            await self._ensure_connected()
            player = await asyncio.to_thread(self._player_factory)
            audio_started = [False]
            aborted = False
            try:
                for segment in segments:
                    await self._speak_segment(segment, player, audio_started)
            except asyncio.CancelledError:
                aborted = True
                await asyncio.to_thread(player.abort)
                await self._send_interrupt()
                self._next_turn()
                raise
            except BaseException:
                aborted = True
                await asyncio.to_thread(player.abort)
                raise
            finally:
                if not aborted:
                    await asyncio.to_thread(player.finish)


class AutoSpeech:
    """Use Xiaomianhua when its local realtime service is running; fall back to SystemSpeech otherwise."""

    def __init__(
        self,
        primary: XiaomianhuaSpeech,
        fallback: SystemSpeech | None = None,
        *,
        health_probe=probe_health,
    ):
        self.primary = primary
        self.fallback = fallback or SystemSpeech()
        self._health_probe = health_probe

    async def warmup(self) -> None:
        await self.primary.warmup()

    async def close(self) -> None:
        await self.primary.close()

    async def speak(self, text: str) -> None:
        status = await asyncio.to_thread(system_audio_status)
        if status.get("output_muted"):
            raise RuntimeError("系统扬声器已静音，请解除系统静音后重试；语音服务不会修改系统音量。")
        if status.get("output_volume") == 0:
            raise RuntimeError("系统输出音量为 0，请调高音量后重试。")

        use_primary = self.primary.connected or await asyncio.to_thread(self._health_probe, self.primary.health_url)
        if not use_primary:
            if getattr(self.primary, "host", None) is not None:
                await self.primary.warmup()
            await self.fallback.speak(text)
            return
        try:
            await self.primary.speak(text)
        except XiaomianhuaUnavailableError as error:
            print(f"[voice] 小棉花语音不可用，已自动回退系统语音：{error}", flush=True)
            await self.primary._close_socket()
            await self.fallback.speak(text)
