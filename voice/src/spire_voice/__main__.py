from __future__ import annotations

import argparse
import asyncio
import os
import sys
import urllib.request
import zipfile
from pathlib import Path

from .audio import Microphone, SystemSpeech, system_audio_status
from .common import default_token_file
from .xiaomianhua import AutoSpeech, DEFAULT_XIAOMIANHUA_URL, XiaomianhuaSpeech, derive_endpoints, transcribe_pcm

ROOT = Path(__file__).resolve().parents[2]
MODEL_NAME = "vosk-model-small-cn-0.22"
DEFAULT_MODEL = ROOT / "models" / MODEL_NAME


def download_model():
    destination = ROOT / "models"
    destination.mkdir(parents=True, exist_ok=True)
    archive = destination / (MODEL_NAME + ".zip")
    if archive.exists() and not zipfile.is_zipfile(archive):
        archive.unlink()
    if not archive.exists():
        print("下载官方中文模型（约 42 MB）…", flush=True)
        temporary = archive.with_suffix(".download")
        try:
            with urllib.request.urlopen(f"https://alphacephei.com/vosk/models/{MODEL_NAME}.zip", timeout=60) as source:
                with temporary.open("wb") as target:
                    while chunk := source.read(1024 * 1024):
                        target.write(chunk)
            temporary.replace(archive)
        finally:
            temporary.unlink(missing_ok=True)
    with zipfile.ZipFile(archive) as bundle:
        for member in bundle.infolist():
            path = (destination / member.filename).resolve()
            if not path.is_relative_to(destination.resolve()) or not member.filename.startswith(MODEL_NAME + "/"):
                raise RuntimeError("模型压缩包路径不符合预期。")
        bundle.extractall(destination)
    print(f"模型已准备：{DEFAULT_MODEL}")


def build_speaker(backend: str, xiaomianhua_url: str, xiaomianhua_dir: Path | None = None):
    if backend == "system":
        return SystemSpeech()
    if backend == "xiaomianhua":
        return XiaomianhuaSpeech(xiaomianhua_url, service_dir=xiaomianhua_dir)
    return AutoSpeech(XiaomianhuaSpeech(xiaomianhua_url, service_dir=xiaomianhua_dir), SystemSpeech())


async def warmup_speaker(speaker) -> None:
    warmup = getattr(speaker, "warmup", None)
    if warmup is not None:
        await warmup()


async def close_speaker(speaker) -> None:
    close = getattr(speaker, "close", None)
    if close is not None:
        await close()


async def run(args):
    tts_backend = getattr(args, "tts_backend", "auto")
    xiaomianhua_url = getattr(args, "xiaomianhua_url", DEFAULT_XIAOMIANHUA_URL)
    xiaomianhua_dir = getattr(args, "xiaomianhua_dir", None)
    if args.test_tts:
        speaker = build_speaker(tts_backend, xiaomianhua_url, xiaomianhua_dir)
        try:
            await speaker.speak("你好，我是你的尖塔搭子。语音播报测试成功。")
            print(f"播报完成（后端：{tts_backend}）；请确认实际听到声音。")
        finally:
            await close_speaker(speaker)
        return
    if args.list_devices:
        import sounddevice as sd
        print(sd.query_devices())
        status = system_audio_status()
        if status:
            print("系统输出状态：" + str(status))
        return
    from .lifecycle import watch_parent_pipe
    parent_closed = watch_parent_pipe(sys.stdin.buffer) if args.managed else asyncio.Event()
    device = args.input_device
    if device is not None and device.isdecimal():
        device = int(device)
    refiner = None
    if tts_backend != "system":
        origin, _ = derive_endpoints(xiaomianhua_url)
        asr_url = f"{origin}/api/asr"
        refiner = lambda pcm, rate: transcribe_pcm(pcm, rate, asr_url)
    microphone = Microphone(args.model, device, diagnostics=args.test_mic, refiner=refiner)
    print(f"[voice] 加载本地中文模型：{args.model}", flush=True)
    await asyncio.to_thread(microphone.load)
    if parent_closed.is_set():
        return
    if args.test_mic:
        await asyncio.to_thread(microphone.start)
        print("麦克风已打开；请说一句中文，静默结束。最多等待 15 秒，不保存录音。", flush=True)
        try:
            async with asyncio.timeout(15):
                while True:
                    event = await asyncio.to_thread(microphone.next_event)
                    if event and event.kind == 'started':
                        print('检测到说话，正在听…', flush=True)
                    elif event and event.kind == 'partial':
                        print('临时转写：' + event.text, flush=True)
                    elif event and event.kind == 'final':
                        print("识别结果：" + event.text)
                        return
        except TimeoutError:
            print(f"输入诊断：{microphone.samples_seen} 个采样，峰值 {microphone.peak}/32768；没有得到有效最终文本。", flush=True)
            raise
        finally:
            await asyncio.to_thread(microphone.stop)
    from websockets.asyncio.server import serve
    from .service import VoiceServer
    speaker = build_speaker(tts_backend, xiaomianhua_url, xiaomianhua_dir)
    await warmup_speaker(speaker)
    server = VoiceServer(args.token_file, microphone, speaker)
    print(f"[voice] 会话文件：{args.token_file}（令牌不打印）；TTS 后端：{tts_backend}", flush=True)
    async with serve(server.handler, "127.0.0.1", args.port, max_size=65536):
        print(f"[voice] 已就绪 ws://127.0.0.1:{args.port}；游戏开启语音后才采集。", flush=True)
        try:
            await parent_closed.wait()
        finally:
            if server.owner:
                await server.owner.close()
            await close_speaker(speaker)


def main():
    parser = argparse.ArgumentParser(description="尖塔本地语音基本调试：Vosk 中文识别 + 系统/小棉花 TTS")
    parser.add_argument("--port", type=int, default=17860)
    parser.add_argument("--token-file", type=Path, default=default_token_file())
    parser.add_argument("--model", type=Path, default=DEFAULT_MODEL)
    parser.add_argument("--input-device", help="设备编号或名称；默认使用系统输入")
    default_backend = os.environ.get("SPIRE_VOICE_TTS_BACKEND", "auto")
    if default_backend not in ("auto", "xiaomianhua", "system"):
        default_backend = "auto"
    parser.add_argument("--tts-backend", choices=["auto", "xiaomianhua", "system"], default=default_backend,
                        help="播报后端：auto（小棉花开着优先用，否则回退系统 TTS）、xiaomianhua 或 system")
    parser.add_argument("--xiaomianhua-url", default=os.environ.get("SPIRE_VOICE_XIAOMIANHUA_URL", DEFAULT_XIAOMIANHUA_URL),
                        help="小棉花流式语音 WebSocket 地址")
    default_dir = os.environ.get("SPIRE_VOICE_XIAOMIANHUA_DIR")
    parser.add_argument("--xiaomianhua-dir", type=Path, default=Path(default_dir) if default_dir else None,
                        help="可选：本机 VoiceChat AI 目录，用于在需要时后台按需拉起小棉花后端并在退出时回收")
    parser.add_argument("--managed", action="store_true", help="由游戏管理：父进程标准输入关闭后退出")
    actions = parser.add_mutually_exclusive_group()
    actions.add_argument("--download-model", action="store_true")
    actions.add_argument("--list-devices", action="store_true")
    actions.add_argument("--test-tts", action="store_true")
    actions.add_argument("--test-mic", action="store_true")
    args = parser.parse_args()
    if not 1 <= args.port <= 65535:
        parser.error("端口必须在 1–65535。")
    try:
        if args.download_model:
            download_model()
        else:
            asyncio.run(run(args))
    except KeyboardInterrupt:
        pass
    except TimeoutError:
        sys.exit("语音测试超时；请检查麦克风权限、设备和输入音量。")
    except Exception as error:
        sys.exit(f"语音服务未就绪：{error}")


if __name__ == "__main__":
    main()
