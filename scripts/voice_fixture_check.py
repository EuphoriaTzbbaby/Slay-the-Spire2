"""Replay the documented 30 Mandarin sentences without opening an input/output device.

Use the voice virtual environment on macOS. Requires FFmpeg, local Tingting,
and an installed Vosk model. This measures synthetic PCM, never a microphone.
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "voice/src"))

from spire_voice.common import compact, intent_for
from spire_voice.utterance import UtteranceDecoder


def corpus():
    text = (ROOT / "docs/语音模块-接口与参数分析.md").read_text(encoding="utf8")
    rows = re.findall(r"^\| (S\d\d) \| ([^|]+) \| ([^|]+) \|$", text, re.MULTILINE)
    if [row[0] for row in rows] != [f"S{i:02d}" for i in range(1, 31)]:
        raise ValueError("预期固定测试语料 S01 至 S30")
    return rows


def render(text, rate, folder):
    filename = folder / "speech.aiff"
    subprocess.run(["say", "-v", "Tingting", "-r", str(rate), "-o", str(filename), text], check=True)
    return subprocess.check_output(["ffmpeg", "-v", "error", "-i", str(filename),
                                    "-ac", "1", "-ar", "16000", "-f", "s16le", "-"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model", type=Path, default=ROOT / "voice/models/vosk-model-small-cn-0.22")
    parser.add_argument("--output", type=Path, default=ROOT / ".local/voice-fixture.json")
    args = parser.parse_args()
    if sys.platform != "darwin" or not (args.model / "am/final.mdl").exists():
        parser.error("需要 macOS 和已安装的中文 Vosk 模型")
    import vosk
    import webrtcvad
    vosk.SetLogLevel(-1)
    model = vosk.Model(str(args.model))
    rows = corpus()
    results = []
    with tempfile.TemporaryDirectory() as folder:
        for rate in (170, 210):
            for key, group, reference in rows:
                audio = render(reference, rate, Path(folder))
                decoder = UtteranceDecoder(vosk.KaldiRecognizer(model, 16000), webrtcvad.Vad(2), 16000)
                # 400 ms of leading silence, 1500 ms of trailing silence, 20 ms frames.
                pcm = bytes(12800) + audio + bytes(48000)
                events = [event for offset in range(0, len(pcm), 640)
                          for event in decoder.feed(pcm[offset:offset + 640])]
                finals = [compact(e.text) for e in events if e.kind == "final"]
                expected = {"S26": "pause", "S27": "resume", "S28": "handoff"}.get(key)
                received = [intent_for(s) for s in finals if intent_for(s)]
                exact = len(finals) == 1 and finals[0] == compact(reference.replace("…", ""))
                results.append(dict(key=key, group=group, rate=rate, reference=reference, finals=finals,
                                    exact=exact, expected=expected, received=received,
                                    intent_ok=received == ([expected] if expected else [])))
                print(rate, key, "、".join(finals) or "无结果", received, flush=True)
    args.output.parent.mkdir(exist_ok=True, parents=True)
    args.output.write_text(json.dumps(results, ensure_ascii=False, indent=2), encoding="utf8")
    print(f"合成音频 {len(results)} 条，整句匹配 {sum(x['exact'] for x in results)}，"
          f"口令路由符合预期 {sum(x['intent_ok'] for x in results)}。")


if __name__ == "__main__":
    main()
