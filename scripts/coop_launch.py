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
import secrets
import socket
import tempfile
import subprocess
import sys
import time
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
APP = Path.home() / "Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app"
MOD_OUT = ROOT / "game/legacy/SpireCompanion/bin/Release/net9.0"
VOICE_LAUNCH_SRC = APP / "Contents/MacOS/mods/SpireCompanion/voice-launch.json"
CACHE_ROOT = Path.home() / "Library/Caches/spire-companion-pair"
STATE_FILE = CACHE_ROOT / "session.json"
DEFAULT_PORT = 17870


def _ensure_prerequisites() -> None:
    if sys.platform != "darwin":
        raise SystemExit("scripts/coop_launch.py 目前仅支持 macOS 同机双开。")
    if not APP.is_dir():
        raise SystemExit(f"未找到游戏：{APP}")
    for name in ("SpireCompanion.dll", "SpireCompanion.json"):
        if not (MOD_OUT / name).is_file():
            raise SystemExit("请先运行 python3 scripts/game_dev.py build 构建 SpireCompanion。")


def _prepare_instance(role: str, client_id: str, rehearsal: bool) -> tuple[Path, Path, Path]:
    """Clone the app bundle with APFS CoW and seed an isolated profile + mod folder."""
    inst_dir = CACHE_ROOT / role
    app_copy = inst_dir / "SlayTheSpire2.app"
    inst_dir.mkdir(parents=True, exist_ok=True)

    # Never redirect clone cleanup to the installed application or another user's path.
    if inst_dir.is_symlink() or app_copy.is_symlink():
        raise SystemExit("实例缓存路径不应为符号链接。")
    # Refresh the clone when the executable or game assembly changes.
    src_bin = APP / "Contents/MacOS/Slay the Spire 2"
    dst_bin = app_copy / "Contents/MacOS/Slay the Spire 2"
    lib = Path("Contents/Resources/data_sts2_macos_arm64/sts2.dll")
    if (not dst_bin.is_file() or src_bin.stat().st_mtime_ns != dst_bin.stat().st_mtime_ns
            or not (app_copy / lib).exists() or (APP / lib).stat().st_mtime_ns != (app_copy / lib).stat().st_mtime_ns):
        if app_copy.exists():
            shutil.rmtree(app_copy)
        subprocess.run(["cp", "-cRp", str(APP), str(app_copy)], check=True, capture_output=True)

    mods = app_copy / "Contents/MacOS/mods"
    if mods.resolve().parent != app_copy.resolve() / "Contents/MacOS" or mods.is_symlink():
        raise SystemExit("实例模组路径指向了副本之外。")
    if mods.exists():
        shutil.rmtree(mods)
    target = mods / "SpireCompanion"
    target.mkdir(parents=True)
    for name in ("SpireCompanion.dll", "SpireCompanion.json"):
        shutil.copy2(MOD_OUT / name, target / name)
    shutil.copy2(ROOT / "LICENSE", target / "LICENSE")
    if role == "host" and not rehearsal and VOICE_LAUNCH_SRC.is_file():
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
        "language": "zhs",
        "fullscreen": False,
        "window_size": {"X": 1104, "Y": 621},
        "window_position": {"X": 20, "Y": 60} if role == "host" else {"X": 570, "Y": 310},
        "seen_ea_disclaimer": True,
        "skip_intro_logo": True,
    })
    if role == "bot" or rehearsal:
        settings["volume_master"] = 0
    settings_path.write_text(json.dumps(settings, ensure_ascii=False, indent=2), encoding="utf-8")

    log_file = inst_dir / "godot.log"
    return app_copy, profile, log_file


def _launch_instance(role: str, session: dict, windowed: bool, headless: bool) -> subprocess.Popen:
    client_id = session['profiles'][role]
    app, _, log_file = _prepare_instance(role, client_id, session['rehearsal'])
    executable = app / "Contents/MacOS/Slay the Spire 2"
    cmd = [str(executable), "--log-file", str(log_file), "--force-steam", "off", "--clientId", client_id]
    if session["rehearsal"] or headless:
        cmd.extend(["--max-fps", "30", "--audio-driver", "Dummy"])
    if role == "host" and session['auto']:
        cmd.extend(["--fastmp", "host_standard"])
    if headless:
        cmd.append("--headless")
    elif windowed:
        cmd.extend(["--windowed", "--resolution", "1104x621", "--position",
                    "20,60" if role == "host" else "570,310"])
    else:
        cmd.append("--fullscreen")
    env = dict(os.environ)
    if session["rehearsal"] or role == "bot":
        env.pop("SPIRE_COMPANION_API_KEY", None)
    env.update(SPIRE_COMPANION_ROLE=role, SPIRE_COMPANION_COOP_PORT=str(session['port']),
               SPIRE_COMPANION_SESSION=session['token'], SPIRE_COMPANION_GUEST=session['profiles']['bot'],
               SPIRE_COMPANION_REHEARSAL=str(int(session['rehearsal'])),
               SPIRE_COMPANION_LOBBY=session['rendezvous'] if session['auto'] else '')
    with (app.parent / "stdout.log").open("w") as log:
        proc = subprocess.Popen(cmd, cwd=executable.parent, env=env, stdout=log,
                                stderr=subprocess.STDOUT, start_new_session=True)
    print(f"[coop] {role} pid={proc.pid} log={log_file}", flush=True)
    return proc


def _load():
    if not STATE_FILE.exists():
        return {}
    return json.loads(STATE_FILE.read_text())


def _save(session):
    with tempfile.NamedTemporaryFile('w', dir=CACHE_ROOT, delete=False) as out:
        json.dump(session, out)
    os.replace(out.name, STATE_FILE)


def _owned(role, session):
    pid = session.get('pids', {}).get(role)
    if not isinstance(pid, int) or pid < 2:
        return False
    result = subprocess.run(['ps', '-ww', '-p', str(pid), '-o', 'command='], text=True, capture_output=True)
    exe = CACHE_ROOT / role / 'SlayTheSpire2.app/Contents/MacOS/Slay the Spire 2'
    return (result.returncode == 0 and result.stdout.strip().startswith(str(exe) + ' ')
            and f" --clientId {session['profiles'][role]} " in (result.stdout.strip() + ' '))


def _stop_all(session):
    for sig in (signal.SIGTERM, signal.SIGKILL):
        active = [role for role in ('host', 'bot') if _owned(role, session)]
        if not active:
            break
        for role in active:
            try:
                os.kill(session['pids'][role], sig)
            except ProcessLookupError:
                pass
        time.sleep(2 if sig == signal.SIGTERM else .3)
    if any(_owned(role, session) for role in ('host', 'bot')):
        raise SystemExit('实例仍在退出，请稍后重试。')
    if session:
        signal_file = Path(session['rendezvous'])
        if signal_file.parent == CACHE_ROOT and signal_file.name.startswith('lobby-'):
            signal_file.unlink(missing_ok=True)
        session['pids'] = {}
        _save(session)


def _check_status(session):
    for role in ('host', 'bot'):
        print(role, '运行中' if _owned(role, session) else '已停止')
    if not session or not _owned('bot', session):
        return
    req = urllib.request.Request(f"http://127.0.0.1:{session['port']}/status",
                                 headers={'Authorization': 'Bearer ' + session['token']})
    try:
        with urllib.request.build_opener(urllib.request.ProxyHandler({})).open(req, timeout=3) as response:
            status = json.load(response)
        snap = status.get('Snapshot') or {}
        print(status.get('LastAction'), snap.get('Scene'), snap.get('CombatTurn'),
              '队友人数', len(snap.get('Teammates') or []))
    except OSError as err:
        print('队友服务未就绪', err)


def main(argv=None, *, expected_session=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["pair", "bot", "host", "status", "stop"])
    parser.add_argument("--port", type=int, default=DEFAULT_PORT)
    parser.add_argument("--headless-bot", action="store_true", help="副端不显示窗口")
    parser.add_argument("--no-windowed", action="store_true")
    parser.add_argument("--manual", action="store_true", help="只启动实例，手动建房和加入")
    parser.add_argument("--rehearsal", action="store_true", help="隔离演示档案，双方自动选铁甲战士并准备，关闭游戏音频")
    args = parser.parse_args(argv)
    if sys.platform != 'darwin':
        parser.error('仅支持 macOS 同机双开')
    CACHE_ROOT.mkdir(mode=0o700, parents=True, exist_ok=True)
    import fcntl
    with (CACHE_ROOT / 'launch.lock').open('a') as lock:
        fcntl.flock(lock.fileno(), fcntl.LOCK_EX)
        session = _load()
        if expected_session is not None and expected_session != session.get("token"):
            return
        if args.action == 'status':
            return _check_status(session)
        if args.action == 'stop':
            return _stop_all(session)
        _ensure_prerequisites()
        if not 1024 <= args.port <= 65535:
            parser.error('无效端口')
        roles = ['host', 'bot'] if args.action == 'pair' else [args.action]
        living = [r for r in ('host', 'bot') if _owned(r, session)]
        if any(r in living for r in roles):
            parser.error('已有运行中的实例，请先执行 status 或 stop')
        if not living:
            try:
                with socket.socket() as probe:
                    probe.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
                    probe.bind(('127.0.0.1', args.port))
                if not args.manual:
                    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
                        probe.bind(('0.0.0.0', 33771))
            except OSError as error:
                parser.error(f'双人端口无法使用，请检查 {args.port}/TCP 与 33771/UDP。{error}')
            root = Path.home() / 'Library/Application Support/SlayTheSpire2/default'
            profiles = {}
            for role in ('host', 'bot'):
                value = str(1_000_000_000 + secrets.randbelow(900_000_000))
                (root / value).mkdir(parents=True, exist_ok=False)
                profiles[role] = value
            session = dict(profiles=profiles, token=secrets.token_hex(32), port=args.port,
                           pids={}, auto=not args.manual, rehearsal=args.rehearsal,
                           rendezvous=str(CACHE_ROOT / ('lobby-' + secrets.token_hex(12))))
        elif args.port != session['port'] or args.rehearsal != session['rehearsal'] or args.manual == session['auto']:
            parser.error('请使用相同的启动参数')
        started = []
        try:
            for role in roles:
                process = _launch_instance(role, session, not args.no_windowed, role == 'bot' and args.headless_bot)
                started.append(process)
                session['pids'][role] = process.pid
                _save(session)
        except BaseException:
            for proc in started:
                if proc.poll() is None:
                    proc.terminate()
            raise
        print('请手动在两个窗口建房和加入。' if args.manual else '正在本机组队。' +
              ('演示档案将自动准备。' if args.rehearsal else '请在主窗口确认出发。'))


if __name__ == '__main__':
    raise SystemExit(main())
