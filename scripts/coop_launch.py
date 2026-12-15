"""macOS isolated dual-instance launcher for Slay the Spire 2 AI Co-op (Host + CoopBot).

Uses APFS copy-on-write (`cp -cR`) and `--force-steam off --clientId <id>` so the
second instance never touches Steam cloud saves or conflicts with the main profile.
"""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
import time
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
APP = Path.home() / "Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app"
MOD_OUT = ROOT / "game/legacy/SpireCompanion/bin/Release/net9.0"
VOICE_LAUNCH_SRC = APP / "Contents/MacOS/mods/SpireCompanion/voice-launch.json"
CACHE_ROOT = Path.home() / "Library/Caches/spire-companion-coop"
STATE_FILE = CACHE_ROOT / "pids.json"
DEFAULT_PORT = 17870


def _ensure_prerequisites() -> None:
    if sys.platform != "darwin":
        raise SystemExit("scripts/coop_launch.py 目前仅支持 macOS 同机双开。")
    if not APP.is_dir():
        raise SystemExit(f"未找到游戏：{APP}")
    for name in ("SpireCompanion.dll", "SpireCompanion.json"):
        if not (MOD_OUT / name).is_file():
            raise SystemExit("请先运行 python3 scripts/game_dev.py build 构建 SpireCompanion。")


def _prepare_instance(role: str, client_id: str, port: int) -> tuple[Path, Path, Path]:
    """Clone the app bundle with APFS CoW and seed an isolated profile + mod folder."""
    inst_dir = CACHE_ROOT / role
    app_copy = inst_dir / "SlayTheSpire2.app"
    inst_dir.mkdir(parents=True, exist_ok=True)

    # Refresh app clone only if missing or main app binary is newer.
    src_bin = APP / "Contents/MacOS/Slay the Spire 2"
    dst_bin = app_copy / "Contents/MacOS/Slay the Spire 2"
    if not dst_bin.is_file() or src_bin.stat().st_mtime > dst_bin.stat().st_mtime:
        if app_copy.exists():
            shutil.rmtree(app_copy)
        subprocess.run(["cp", "-cR", str(APP), str(app_copy)], check=True, capture_output=True)

    mods = app_copy / "Contents/MacOS/mods"
    if mods.exists():
        shutil.rmtree(mods)
    target = mods / "SpireCompanion"
    target.mkdir(parents=True)
    for name in ("SpireCompanion.dll", "SpireCompanion.json"):
        shutil.copy2(MOD_OUT / name, target / name)
    shutil.copy2(ROOT / "LICENSE", target / "LICENSE")
    if role == "host" and VOICE_LAUNCH_SRC.is_file():
        shutil.copy2(VOICE_LAUNCH_SRC, target / "voice-launch.json")

    profile = Path.home() / "Library/Application Support/SlayTheSpire2/default" / client_id
    profile.mkdir(parents=True, exist_ok=True)
    settings_path = profile / "settings.save"
    settings = {}
    if settings_path.is_file():
        try:
            settings = json.loads(settings_path.read_text(encoding="utf-8"))
        except ValueError:
            settings = {}
    settings.update({
        "schema_version": max(int(settings.get("schema_version", 8)), 8),
        "mod_settings": {
            "mods_enabled": True,
            "mod_list": [{"id": "SpireCompanion", "is_enabled": True, "source": "mods_directory"}],
        },
        "seen_ea_disclaimer": True,
        "skip_intro_logo": True,
    })
    if role == "bot":
        settings["volume_master"] = 0
    settings_path.write_text(json.dumps(settings, ensure_ascii=False, indent=2), encoding="utf-8")

    log_file = inst_dir / "godot.log"
    return app_copy, profile, log_file


def _launch_instance(role: str, client_id: str, port: int, windowed: bool, headless: bool) -> subprocess.Popen:
    app_copy, _profile, log_file = _prepare_instance(role, client_id, port)
    executable = app_copy / "Contents/MacOS/Slay the Spire 2"
    cmd = [
        str(executable),
        "--log-file", str(log_file),
        "--force-steam", "off",
        "--clientId", client_id,
    ]
    if headless:
        cmd.extend(["--headless", "--max-fps", "30"])
    elif windowed:
        if role == "host":
            cmd.extend(["--windowed", "--resolution", "960x640", "--position", "20,60"])
        else:
            cmd.extend(["--windowed", "--resolution", "960x640", "--position", "1000,60"])
    env = dict(os.environ)
    env["SPIRE_COMPANION_ROLE"] = role
    env["SPIRE_COMPANION_COOP_PORT"] = str(port)
    stdout_log = (app_copy.parent / "stdout.log").open("w", encoding="utf-8")
    proc = subprocess.Popen(cmd, cwd=str(executable.parent), env=env, stdout=stdout_log, stderr=subprocess.STDOUT)
    print(f"[coop] 已启动 {role} (pid={proc.pid}, clientId={client_id}, port={port})，日志：{log_file}")
    return proc


def _save_pids(pids: dict[str, int]) -> None:
    CACHE_ROOT.mkdir(parents=True, exist_ok=True)
    existing = _load_pids()
    existing.update(pids)
    STATE_FILE.write_text(json.dumps(existing, indent=2), encoding="utf-8")


def _load_pids() -> dict[str, int]:
    if not STATE_FILE.is_file():
        return {}
    try:
        data = json.loads(STATE_FILE.read_text(encoding="utf-8"))
        return {k: int(v) for k, v in data.items()}
    except (OSError, ValueError):
        return {}


def _is_alive(pid: int) -> bool:
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


def _stop_all() -> None:
    pids = _load_pids()
    if not pids:
        print("[coop] 没有由本脚本启动的运行中双开实例。")
        return
    for role, pid in list(pids.items()):
        if _is_alive(pid):
            try:
                os.kill(pid, signal.SIGTERM)
                print(f"[coop] 已发送终止信号给 {role} (pid={pid})")
            except OSError:
                pass
    time.sleep(1.0)
    for role, pid in list(pids.items()):
        if _is_alive(pid):
            try:
                os.kill(pid, signal.SIGKILL)
            except OSError:
                pass
    STATE_FILE.write_text("{}", encoding="utf-8")


def _check_status(port: int) -> None:
    pids = _load_pids()
    for role in ("host", "bot"):
        pid = pids.get(role)
        alive = bool(pid and _is_alive(pid))
        print(f"[coop] {role}: {'RUNNING (pid=' + str(pid) + ')' if alive else 'STOPPED'}")
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(f"http://127.0.0.1:{port}/status", timeout=1.0) as resp:
            print(f"[coop] CoopBot HTTP ({port}): {resp.read().decode('utf-8')[:300]}")
    except Exception as err:
        print(f"[coop] CoopBot HTTP ({port}): 未就绪 ({err})")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["pair", "bot", "host", "status", "stop"])
    parser.add_argument("--port", type=int, default=DEFAULT_PORT)
    parser.add_argument("--headless-bot", action="store_true", help="以无头模式启动 AI 队友实例（更省内存）")
    parser.add_argument("--no-windowed", action="store_true", help="不使用默认并排小窗参数")
    args = parser.parse_args()

    if args.action == "stop":
        _stop_all()
        return 0
    if args.action == "status":
        _check_status(args.port)
        return 0

    _ensure_prerequisites()
    pids: dict[str, int] = {}
    windowed = not args.no_windowed
    if args.action in ("pair", "host"):
        proc = _launch_instance("host", "20260001", args.port, windowed=windowed, headless=False)
        pids["host"] = proc.pid
    if args.action in ("pair", "bot"):
        proc = _launch_instance("bot", "20260002", args.port, windowed=windowed, headless=args.headless_bot)
        pids["bot"] = proc.pid
    _save_pids(pids)
    print("[coop] 联机提示：在 Host 窗口选「多人模式 -> 主持游戏（局域网/ENet）」，在 Bot 窗口选「多人模式 -> 加入（127.0.0.1）」即可同机双排。")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
