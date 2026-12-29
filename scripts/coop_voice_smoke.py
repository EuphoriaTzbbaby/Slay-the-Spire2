"""Check fixed voice commands through an isolated two-window match on macOS.

The only device replacements are synthetic PCM input and speech rendered to a
file. The speech service, C# client, game actions and state checks are live.
"""
from __future__ import annotations

import argparse
import asyncio
from collections import deque
import json
from pathlib import Path
import queue
import secrets
import subprocess
import sys
import threading
import time

import coop_smoke
from voice_fixture_check import ROOT, UtteranceDecoder, compact, render
from spire_voice.service import VoiceServer
from spire_voice.common import spoken_text


class ReplayInput:
    """Feed one fixture at a time. Never fall back to PortAudio."""

    def __init__(self, model):
        import vosk
        import webrtcvad
        vosk.SetLogLevel(-1)
        self.model = vosk.Model(str(model))
        self.make_decoder = lambda: UtteranceDecoder(
            vosk.KaldiRecognizer(self.model, 16000), webrtcvad.Vad(2), 16000)
        self.listening = threading.Event()
        self.idle = threading.Event()
        self.frames = deque()
        self.events = deque()
        self.expected = ""
        self.final = ""
        self.decoder = None

    def start(self):
        self.listening.set()
        self.idle.set()

    def stop(self):
        self.listening.clear()
        self.idle.clear()
        self.reset()

    def reset(self):
        self.frames.clear()
        self.events.clear()

    def mute(self, enabled):
        if enabled:
            self.idle.clear()
            self.reset()
        elif self.listening.is_set():
            self.idle.set()

    def play(self, reference, pcm):
        if not self.idle.is_set() or not self.listening.is_set() or self.frames:
            raise RuntimeError("测试输入还没有就绪")
        self.expected, self.final = reference, ""
        self.decoder = self.make_decoder()
        self.frames.extend(pcm[i:i+640] for i in range(0, len(pcm) - 639, 640))

    def next_event(self):
        time.sleep(.02)
        if not self.idle.is_set() or not (self.frames or self.events):
            return None
        try:
            if not self.events:
                self.events.extend(self.decoder.feed(self.frames.popleft()))
            event = self.events.popleft()
        except IndexError:
            return None
        if event.kind == "final":
            self.raw = compact(event.text)
            self.final = spoken_text(event.text)
            if self.final != self.expected:
                # Never forward unexpected text into a normal chat or model request.
                raise RuntimeError(f"转写不匹配 {self.expected} / {self.final}")
        return event


class FileOutput:
    def __init__(self, root):
        self.root = root
        self.sent = queue.Queue()
        self.index = 0

    async def speak(self, text):
        self.index += 1
        path = self.root / f"response-{self.index}.aiff"
        process = await asyncio.create_subprocess_exec(
            "say", "-v", "Tingting", "-r", "190", "-o", str(path), text)
        if await process.wait():
            raise RuntimeError("语音写入失败")
        duration = float(subprocess.check_output([
            "ffprobe", "-v", "error", "-show_entries", "format=duration",
            "-of", "csv=p=0", str(path)], text=True))
        if not 0 < duration < 25:
            raise RuntimeError("播报时长异常")
        self.sent.put((text, duration))
        # Match the service's ordinary half-duplex timing without playing sound.
        await asyncio.sleep(duration)


def exercise(trial, source, output, samples):
    trial.start()
    initial = trial.send("state")
    state = trial.request()
    trial.require(not state["Paused"] and not state["Ended"], "队友状态异常")
    trial.send("listen")
    trial.require(source.listening.wait(8), "语音服务没有收到开始识别")
    trial.event("listening")
    trial.pace(1.5)
    for text, pcm in samples:
        sequence = state["Sequence"]
        trial.event("synthetic_input", text=text)
        source.play(text, pcm)
        before = state["Snapshot"]
        if text == "队友下一步怎么打":
            reply, duration = output.sent.get(timeout=15)
            state = trial.request()
            trial.require(state["Sequence"] == sequence and before["Hand"] == state["Snapshot"]["Hand"],
                          "语音提问意外出牌")
            trial.require(state["NextPlay"] and state["NextPlay"] in reply, "语音预览与队友当前决策不一致")
        else:
            state = trial.wait(lambda d, s: d["Sequence"] > sequence and not d["Busy"], 15)
            # Before its first order the bot reports 0. The host seeds its counter from UTC ticks.
            if sequence:
                trial.require(state["Sequence"] == sequence + 1, "同一语音多次交接")
            reply, duration = output.sent.get(timeout=8)
        trial.require(source.final == text, f"转写错误 {source.final!r}")
        trial.require(state["Paused"] == (text == "暂停"), "暂停状态错误")
        trial.require(state["Ended"] == (text == "到你了"), "回合交接错误")
        if text == "走一步":
            trial.require(len(state["Snapshot"]["Hand"]) == len(before["Hand"]) - 1, "语音单步出牌数量错误")
        elif not state["Ended"]:
            trial.require(state["Snapshot"]["Energy"] == 3, "暂停或恢复导致出牌")
        else:
            trial.require(state["Snapshot"]["Energy"] < 3, "未观察到队友出牌")
        trial.event("observed", raw=source.raw, final=source.final, paused=state["Paused"], ended=state["Ended"],
                    energy=state["Snapshot"]["Energy"])
        expected = {"暂停": "暂停", "恢复": "恢复", "到你了": "结束", "队友下一步怎么打": "先出", "走一步": "只出这一张"}
        trial.require("队友" in reply and expected[text] in reply,
                      "回执内容不符")
        trial.event("synthesized", text=reply, seconds=round(duration, 3))
        trial.require(source.idle.wait(duration + 4), "播报后没有恢复收音")
        trial.require(trial.request()["Sequence"] == state["Sequence"], "等待播报期间发生额外交接")
        trial.pace(.7)
    trial.send("listen")
    trial.wait(lambda d, s: not source.listening.is_set(), 6)
    after = trial.send("state")
    trial.require(initial["Hand"] == after["Hand"] and initial["Energy"] == after["Energy"], "主端被改动")
    trial.require(output.index == len(samples), "播报次数不符")
    trial.event("closed")
    trial.pace(2)
    trial.event("passed")


async def run(args):
    from websockets.asyncio.server import serve

    source = ReplayInput(args.model)
    with coop_smoke.rehearsal(args) as trial:
        root = trial.root
        output = FileOutput(root)
        config = root / "fixture-session.json"
        try:
            server = VoiceServer(config, source, output)
            async with serve(server.handler, "127.0.0.1", 0) as ws:
                token = secrets.token_hex(32)
                with config.open("x", encoding="utf-8") as f:
                    json.dump({"port": ws.sockets[0].getsockname()[1], "token": token}, f)
                samples = []
                phrases = ("暂停", "恢复", "到你了") if args.record else ("暂停", "恢复", "队友下一步怎么打", "走一步", "到你了")
                for i, text in enumerate(phrases, 1):
                    wave = render(text + "。", 170, root)
                    (root / "speech.aiff").replace(root / f"input-{i}.aiff")
                    samples.append((text, bytes(12800) + wave + bytes(48000)))
                await asyncio.to_thread(exercise, trial, source, output, samples)
        finally:
            config.unlink(missing_ok=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model", type=Path, default=ROOT / "voice/models/vosk-model-small-cn-0.22")
    parser.add_argument("--record", action="store_true", help="保存两个测试游戏视口画面")
    parser.add_argument("--port", type=int, default=coop_smoke.launch.DEFAULT_PORT)
    args = parser.parse_args()
    if sys.platform != "darwin" or not (args.model / "am/final.mdl").exists():
        parser.error("需要 macOS 和已安装的中文 Vosk 模型")
    asyncio.run(run(args))
