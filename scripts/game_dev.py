"""Build, check, install and optionally launch the first-party game mod. Never edits saves."""
from pathlib import Path
import argparse
import json
import os
import plistlib
import shutil
import subprocess
import sys
import tempfile
from datetime import datetime

ROOT = Path(__file__).resolve().parents[1]
GAME = ROOT / 'game' / 'legacy'
APP = Path.home() / 'Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app'
DEFAULT_DATA = APP / 'Contents/Resources/data_sts2_macos_arm64'


def build_macos_voice_helper(config):
    """Build a separate app so microphone consent belongs to voice, not the game."""
    staging = ROOT / '.local/voice-macos'
    staging.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='build-', dir=staging) as temporary:
        bundle = Path(temporary) / 'SpireVoice.app'
        contents = bundle / 'Contents'
        (contents / 'MacOS').mkdir(parents=True)
        (contents / 'Resources').mkdir()
        (contents / 'Info.plist').write_bytes(plistlib.dumps({
            'CFBundleIdentifier': 'org.spirecompanion.voice',
            'CFBundleExecutable': 'SpireVoice', 'CFBundleName': 'Spire Voice',
            'CFBundleDisplayName': '尖塔语音', 'CFBundlePackageType': 'APPL',
            'CFBundleVersion': '1', 'LSUIElement': True,
            'NSMicrophoneUsageDescription': '开启语音聊天后，将你的说话在本机转成文字交给游戏；关闭语音即停止采集。',
        }))
        runner_args = [config['Script'], '--model', config['Model']]
        if config.get('TtsBackend'):
            runner_args.extend(['--tts-backend', config['TtsBackend']])
        if config.get('XiaomianhuaUrl'):
            runner_args.extend(['--xiaomianhua-url', config['XiaomianhuaUrl']])
        if config.get('XiaomianhuaDir'):
            runner_args.extend(['--xiaomianhua-dir', config['XiaomianhuaDir']])
        runner = {'Executable': config['Python'],
                  'Arguments': runner_args,
                  'WorkingDirectory': str(Path(config['Script']).parent)}
        (contents / 'Resources/runner.json').write_text(json.dumps(runner, ensure_ascii=False), encoding='utf-8')
        subprocess.run(['xcrun', 'clang', '-fobjc-arc', '-fblocks', '-O2',
                        '-framework', 'Foundation', '-framework', 'AVFoundation',
                        str(ROOT / 'voice/macos/VoiceLauncher.m'),
                        '-o', str(contents / 'MacOS/SpireVoice')], check=True)
        entitlements = Path(temporary) / 'entitlements.plist'
        entitlements.write_bytes(plistlib.dumps({'com.apple.security.device.audio-input': True}))
        subprocess.run(['/usr/bin/codesign', '--force', '--sign', '-', '--options', 'runtime',
                        '--entitlements', str(entitlements), str(bundle)], check=True)
        subprocess.run(['/usr/bin/codesign', '--verify', '--strict', str(bundle)], check=True)
        target = staging / 'SpireVoice.app'
        previous = staging / 'SpireVoice.previous.app'
        if previous.exists():
            shutil.rmtree(previous)
        if target.exists():
            target.rename(previous)
        try:
            bundle.rename(target)
        except BaseException:
            if previous.exists():
                previous.rename(target)
            raise
    return target


def build(data):
    command = ['dotnet', 'build', str(GAME / 'SpireCompanion/SpireCompanion.csproj'), '-c', 'Release', '--nologo']
    if data is not None:
        command.append(f'-p:STS2GameDataDir={data.resolve()}')
    result = subprocess.call(command)
    if result:
        return result
    return subprocess.call(['dotnet', 'run', '--project', str(GAME / 'SpireCompanion.Checks'),
        '-c', 'Release', '--', '--inspect-mod', str(GAME / 'SpireCompanion/bin/Release/net9.0/SpireCompanion.dll')])


def install(mods, tts_backend=None, xiaomianhua_url=None, xiaomianhua_dir=None):
    output = GAME / 'SpireCompanion/bin/Release/net9.0'
    sources = [output / 'SpireCompanion.dll', output / 'SpireCompanion.json', ROOT / 'LICENSE']
    if any(not source.is_file() for source in sources):
        raise SystemExit('Build successfully before install.')
    python = ROOT / 'voice/.venv' / ('Scripts/python.exe' if sys.platform == 'win32' else 'bin/python')
    script = ROOT / 'voice/voice_service.py'
    model = ROOT / 'voice/models/vosk-model-small-cn-0.22'
    launch_config = None
    if python.is_file() and script.is_file() and (model / 'am/final.mdl').is_file():
        launch_config = {'Python': str(python), 'Script': str(script), 'Model': str(model)}
        helper_config = dict(launch_config)
        if tts_backend:
            helper_config['TtsBackend'] = tts_backend
        if xiaomianhua_url:
            helper_config['XiaomianhuaUrl'] = xiaomianhua_url
        if xiaomianhua_dir:
            helper_config['XiaomianhuaDir'] = str(Path(xiaomianhua_dir).resolve())
        if sys.platform == 'darwin':
            launch_config['MacApp'] = str(build_macos_voice_helper(helper_config))
    destination = mods / 'SpireCompanion'
    if destination.exists():
        if not destination.is_dir() or destination.is_symlink():
            raise SystemExit('Existing target is not a regular directory.')
        backup_root = ROOT / '.local/mod-backups'
        backup_root.mkdir(parents=True, exist_ok=True)
        backup = backup_root / ('SpireCompanion-' + datetime.now().strftime('%Y%m%d-%H%M%S-%f'))
        shutil.copytree(destination, backup)
        print(f'Previous mod backed up to {backup}')
    destination.mkdir(exist_ok=True)
    # Validate all inputs before mutation; replace each file atomically. No other mod is altered.
    for source in sources:
        fd, temporary = tempfile.mkstemp(prefix='.install-', dir=destination)
        os.close(fd)
        try:
            shutil.copy2(source, temporary)
            os.replace(temporary, destination / source.name)
        finally:
            if os.path.exists(temporary):
                os.unlink(temporary)
    # Local development wiring stays on this machine, never in the release zip or Git.
    if launch_config:
        config = destination / 'voice-launch.json'
        temporary = config.with_suffix('.json.tmp')
        temporary.write_text(json.dumps(launch_config, ensure_ascii=False), encoding='utf-8')
        os.replace(temporary, config)
        print('Local voice launch configured: QQ starts the service without a terminal.')
    elif not (destination / 'voice').is_dir():
        print('Voice runtime is not installed; text chat remains available. Developers: voice_dev.py setup, then reinstall.')
    # Only retire the obsolete dependency owned by this Mod, after backing up the old install.
    obsolete = destination / 'SpireCompanion.Core.dll'
    if obsolete.is_file():
        obsolete.unlink()
    print(f'Installed development mod in {destination}')
    return destination


def launch():
    if sys.platform != 'darwin':
        raise SystemExit('Automatic launch is macOS only; start the game yourself on this platform.')
    if not APP.is_dir():
        raise SystemExit(f'Game app not found at {APP}')
    return subprocess.call(['open', str(APP)])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=['build', 'check', 'install', 'run'])
    parser.add_argument('--game-data', type=Path, help='Directory containing sts2.dll and GodotSharp.dll')
    parser.add_argument('--mods-dir', type=Path, help='Game mods directory; Windows requires this option for install')
    parser.add_argument('--no-launch', action='store_true', help='run: build and install without starting the game')
    parser.add_argument('--tts-backend', choices=['auto', 'xiaomianhua', 'system'], default=None,
                        help='install/run: local voice TTS backend override (service defaults to auto)')
    parser.add_argument('--xiaomianhua-url', help='install/run: optional Xiaomianhua WebSocket URL override')
    parser.add_argument('--xiaomianhua-dir', type=Path,
                        help='install/run: optional local VoiceChat AI directory for on-demand background launch')
    args = parser.parse_args()
    if shutil.which('dotnet') is None:
        parser.error('Install .NET 9 SDK first.')
    if args.action == 'check':
        return subprocess.call(['dotnet', 'run', '--project', str(GAME / 'SpireCompanion.Checks'), '-c', 'Release'])
    data = args.game_data
    if data is None and sys.platform == 'darwin':
        data = DEFAULT_DATA
    if args.action == 'build':
        return build(data)
    mods = args.mods_dir
    if mods is None and sys.platform == 'darwin' and data == DEFAULT_DATA:
        mods = DEFAULT_DATA.parent.parent / 'MacOS/mods'
    if mods is None or not mods.is_dir():
        parser.error('Provide an existing game mods directory with --mods-dir.')
    if args.action == 'install':
        install(mods, tts_backend=args.tts_backend, xiaomianhua_url=args.xiaomianhua_url,
                xiaomianhua_dir=args.xiaomianhua_dir)
        print('Restart the game, enable SpireCompanion, and press F9. Runtime behavior still requires in-game verification.')
        return 0
    # run: build first, so a broken build never replaces a working install or launches stale code.
    result = build(data)
    if result:
        return result
    install(mods, tts_backend=args.tts_backend, xiaomianhua_url=args.xiaomianhua_url,
            xiaomianhua_dir=args.xiaomianhua_dir)
    if args.no_launch:
        print('Skipped launching the game (--no-launch).')
        return 0
    print('Launching the game; the Mod loads on startup and F9 toggles the window.')
    return launch()


if __name__ == '__main__':
    raise SystemExit(main())
