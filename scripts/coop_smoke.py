"""Run one real, offline, dual-client integration test on macOS.

This builds the separate CoopSmoke configuration. The normal mod does not
contain the test input driver. Only use a fresh, isolated rehearsal session.
"""
from __future__ import annotations

import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request

import coop_launch as launch


class Trial:
    def __init__(self, root: Path, recording: bool):
        self.root = root
        self.recording = recording
        self.trace = []
        self.http = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        self.session = launch._load()

    def request(self, path="/status", body=None, auth=True):
        headers = {"Content-Type": "application/json"}
        if auth:
            headers["Authorization"] = "Bearer " + self.session["token"]
        req = urllib.request.Request(
            f"http://127.0.0.1:{self.session['port']}{path}", headers=headers,
            data=json.dumps(body).encode() if body is not None else None)
        with self.http.open(req, timeout=4) as response:
            return json.load(response)

    def event(self, name, **fields):
        row = dict(at_ms=time.time_ns() // 1_000_000, event=name, **fields)
        self.trace.append(row)
        with (self.root / "trace.jsonl").open("a", encoding="utf8") as out:
            out.write(json.dumps(row, ensure_ascii=False) + "\n")
        print(name, *fields.values(), flush=True)

    @staticmethod
    def require(condition, reason):
        if not condition:
            raise RuntimeError(reason)

    def wait(self, predicate, timeout=18):
        start = time.monotonic()
        last = "尚未连接"
        while time.monotonic() - start < timeout:
            try:
                d = self.request()
                s = d["Snapshot"] or {}
                last = (s.get("Scene"), s.get("CombatTurn"), d["LastAction"], s.get("BlockReason"))
                if predicate(d, s):
                    return d
            except (OSError, ValueError) as error:
                last = str(error)
            time.sleep(.14)
        raise TimeoutError(f"等待状态超时，最后状态 {last}")

    def send(self, code):
        path = self.root / "host"
        reply = path / "response"
        reply.unlink(missing_ok=True)
        temp = path / "next"
        temp.write_text(code, encoding="utf8")
        temp.replace(path / "request")
        until = time.monotonic() + 5
        while not reply.exists():
            if time.monotonic() > until:
                raise TimeoutError("测试主窗口无响应")
            time.sleep(.02)
        value = reply.read_text(encoding="utf8")
        if value.startswith("error "):
            raise RuntimeError(code + " " + value)
        return json.loads(value) if code in ("state", "team_reply") else None

    def pace(self, seconds):
        if self.recording:
            time.sleep(seconds)

    def ready(self, d, s):
        return d["Stamp"] and not d["Paused"] and not d["Busy"] and s.get("CanEndTurn") and not d["Ended"]

    def start(self):
        self.event("start")
        self.wait(lambda d, s: d["Stamp"] and d["Shared"] and (s.get("Room") or {}).get("Kind") == "Map", 130)
        self.event("paired")
        for path, body in [("/status", None), ("/order", {})]:
            try:
                self.request(path, body, auth=False)
            except urllib.error.HTTPError as error:
                self.require(error.code == 401, "未认证请求应返回 401")
            else:
                raise RuntimeError("意外接受了未认证请求")
        self.event("auth_checked")
        time.sleep(5 if self.recording else 3.8)
        until = time.monotonic() + 20
        while True:
            snap = self.send("state")
            if (snap.get("Room") or {}).get("Kind") == "Map" and snap["BlockReason"] != "游戏加载中":
                break
            self.require(time.monotonic() < until, "主端地图未就绪")
            time.sleep(.2)
        self.send("room 0")
        self.event("map_vote")
        d = self.wait(self.ready, 40)
        self.require(len(d["Snapshot"]["Teammates"]) == 1, "双人身份错误")
        self.require(d["LastAction"].startswith("已跟随玩家投票"), "未观察到跟票")
        self.event("combat", enemies=[x["Name"] for x in d["Snapshot"]["Enemies"]])
        time.sleep(.9)

    def ask_team(self, text):
        before = self.request()
        self.send("text " + text)
        end = time.monotonic() + 5
        reply = ""
        while not reply and time.monotonic() < end:
            reply = self.send("team_reply")
        self.require(reply and self.request()["Sequence"] == before["Sequence"], "查询未返回或误触发队友行动")
        self.event("team_readout", question=text, answer=reply)
        return reply

    def check_single_step(self):
        initial = self.wait(self.ready)
        guest = initial["Snapshot"]
        before = self.send("state")
        hand = self.ask_team("队友手牌有哪些")
        self.require(guest["Hand"] and all(name in hand for name in guest["Hand"]), "队友手牌播报错误")
        preview = self.ask_team("队友下一步怎么打")
        self.require(initial["NextPlay"] and initial["NextPlay"] in preview, "队友预览不一致")
        self.send("text 队友只出一张")
        done = self.wait(lambda d, s: d["Sequence"] > initial["Sequence"] and not d["Busy"])
        self.require(not done["Ended"] and "只出这一张" in done["LastAction"], "单步意外结束或没有回执")
        time.sleep(.85)
        check = self.request()
        after = self.send("state")
        played = done["LastAction"].split("。")[0]
        self.require(played in preview and len(check["Snapshot"]["Hand"]) == len(guest["Hand"]) - 1 and
                     check["Sequence"] == done["Sequence"] and not check["Ended"], "出牌和预览不符或多打了一张")
        self.require(before["Hand"] == after["Hand"] and before["Energy"] == after["Energy"], "单步改动主端")
        self.event("one_card_only", played=played, energy=check["Snapshot"]["Energy"])

    def check_pause(self):
        initial = self.request()
        before = self.send("state")
        self.pace(3)
        if self.recording:
            self.send("chat")
            self.pace(2)
        self.event("tactic", text="先叠甲")
        self.send("text 先叠甲")
        self.wait(lambda d, s: d["Busy"] and s.get("Energy", 3) < 3, 6)
        self.send("pause")
        paused = self.wait(lambda d, s: d["Paused"] and not d["Busy"])
        self.event("paused", energy=paused["Snapshot"]["Energy"], block=paused["Snapshot"]["Block"])
        old = dict(Sequence=initial["Sequence"], Stamp=initial["Stamp"], Cue=1)
        self.require(not self.request("/order", old)["Ok"], "旧序号被接受")
        time.sleep(2.8 if self.recording else 1.3)
        check = self.request()
        self.require(paused["Snapshot"]["Hand"] == check["Snapshot"]["Hand"] and
                     check["Snapshot"]["Energy"] == paused["Snapshot"]["Energy"], "暂停后仍在出牌")
        self.send("pause")
        self.wait(self.ready)
        self.event("resumed")
        time.sleep(2.7 if self.recording else .85)
        self.require(self.request()["Snapshot"]["Hand"] == check["Snapshot"]["Hand"], "恢复时自动重放了计划")
        if not self.recording:
            self.check_single_step()
        self.send("act")
        self.event("button_handoff")
        done = self.wait(lambda d, s: d["Ended"] and not d["Busy"])
        after = self.send("state")
        self.require(after["Hand"] == before["Hand"] and after["Energy"] == before["Energy"], "主端手牌或能量被改动")
        self.event("bot_end", hand=done["Snapshot"]["Hand"], energy=done["Snapshot"]["Energy"],
                   message=done["LastAction"])
        if self.recording:
            self.pace(4)
            self.send("hide")

    def play_host(self, turn):
        for _ in range(28):
            d = self.request()
            s = d["Snapshot"]
            if s["CombatTurn"] != turn or s["Teammates"][0]["EndedTurn"]:
                return
            host = self.send("state")
            if host["CombatTurn"] == turn and host["CanEndTurn"]:
                self.send("step")
                time.sleep(1.05 if self.recording else .55)
            else:
                time.sleep(.15)
        raise TimeoutError("主端未正常结束回合")

    def combat(self):
        handoffs = 0
        for n in range(1, 13):
            d = self.wait(lambda d, s: s.get("CanEndTurn") or d["Ended"] or s.get("Room"), 30)
            s = d["Snapshot"]
            if s["Room"]:
                break
            turn = s["CombatTurn"]
            if ":Play" not in turn:
                d = self.wait(lambda d, s: self.ready(d, s) or s.get("Room"))
                if d["Snapshot"]["Room"]:
                    break
                turn = d["Snapshot"]["CombatTurn"]
            self.event("round", number=n, turn=turn, hp=s["Hp"], enemy_hp=[e["Hp"] for e in s["Enemies"]])
            self.pace(1)
            self.play_host(turn)
            self.event("host_end", number=n)
            self.wait(lambda d, s: s["CombatTurn"] != turn or s["Room"], 22)
            settled = self.wait(lambda d, s: not d["Busy"])
            if n > 1 and settled["Sequence"] > d["Sequence"]:
                handoffs += 1
                self.event("auto_handoff", result=settled["LastAction"])
            self.wait(lambda d, s: s.get("CanEndTurn") or s.get("Room"), 25)
        self.require(handoffs > 0, "缺少玩家结束回合后自动交接的记录")
        return self.wait(lambda d, s: (s.get("Room") or {}).get("Kind") == "Rewards")

    def reward(self, reward):
        self.event("rewards", hp=reward["Snapshot"]["Hp"])
        self.pace(2)
        # Choose each window's card reward even if their other loot differs.
        for index in range(8):
            d = self.request()
            room = d["Snapshot"]["Room"]
            if room["Kind"] == "Reward":
                break
            first = next((x for x in room["Options"] if not x["Locked"] and x["Id"] != "proceed"), None)
            self.require(first is not None, "未找到个人选牌奖励")
            self.event("bot_loot", loot=first["Name"])
            time.sleep(.85)
            self.send("act")
            self.wait(lambda nxt, s: nxt["Sequence"] > d["Sequence"] and not nxt["Busy"] and nxt["Stamp"] != d["Stamp"])
            self.pace(1)
        self.wait(lambda d, s: (s.get("Room") or {}).get("Kind") == "Reward")
        for _ in range(8):
            room = self.send("state")["Room"]
            if room["Kind"] == "Reward":
                break
            first = next(x for x in room["Options"] if x["Id"] != "proceed" and not x["Locked"])
            self.send("room " + first["Id"])
            time.sleep(1.25)
        host = self.send("state")
        bot = self.request()["Snapshot"]
        host_card = host["Room"]["Options"][0]["Name"]
        bot_card = bot["Room"]["Options"][1]["Name"]
        self.event("cards", host=host_card, bot=bot_card)
        if self.recording:
            self.pace(2)
            self.send("menu")
            self.pace(3)
            self.send("dismiss")
        picks = [item["Name"] for item in bot["Room"]["Options"] if item["Id"] != "skip"]
        if not self.recording:
            reply = self.ask_team("队友奖励有哪些")
            self.require(all(name in reply for name in picks), "奖励播报缺少队友实际选项")
            self.require(host_card in picks or host_card not in reply, "主端奖励混入队友播报")
        self.send("text 队友选第二张" if self.recording or picks.count(bot_card) != 1 else "text 队友选" + bot_card)
        settled = self.wait(lambda d, s: not d["Busy"] and len(s["Deck"]) == len(bot["Deck"]) + 1)
        self.require(bot_card in settled["LastAction"] and "已加入" in settled["LastAction"], "缺少队友牌组确认")
        self.event("guest_receipt", result=settled["LastAction"])
        self.pace(2)
        self.send("room 0")
        time.sleep(1.8)
        host_after = self.send("state")
        bot_after = self.request()["Snapshot"]
        for card, old, new in [(host_card, host, host_after), (bot_card, bot, bot_after)]:
            def copies(snap):
                return sum(x["Name"] == card for x in snap["Deck"])
            self.require(len(new["Deck"]) == len(old["Deck"]) + 1 and copies(new) == copies(old) + 1, "新牌未进入对应牌组")
        self.event("decks_checked", host=len(host_after["Deck"]), bot=len(bot_after["Deck"]))
        for _ in range(6):
            d = self.request()
            room = d["Snapshot"]["Room"]
            if room["Kind"] == "Map":
                break
            self.send("act")
            time.sleep(1.2)
        self.send("room proceed")
        self.wait(lambda d, s: d["Shared"] and (s.get("Room") or {}).get("Kind") == "Map")
        until = time.monotonic() + 10
        while (self.send("state").get("Room") or {}).get("Kind") != "Map":
            self.require(time.monotonic() < until, "主窗口还没有返回地图")
            time.sleep(.2)
        self.event("map_return")
        self.pace(4)

    def run(self):
        self.start()
        self.check_pause()
        final = self.combat()
        self.reward(final)
        current = self.request()
        for i, stamp, option in [(1, "old", "0"), (2, current["Stamp"], "999")]:
            result = self.request("/order", dict(Sequence=current["Sequence"] + i, Stamp=stamp, Cue=10, Option=option))
            self.require(not result["Ok"], "意外接受错误状态或越权地图选项")
        self.require(self.request()["Stamp"] == current["Stamp"], "拒绝的指令改变了地图")
        self.event("passed")


@contextmanager
def rehearsal(args):
    project = launch.ROOT / "game/legacy/SpireCompanion"
    subprocess.run(["dotnet", "build", str(project / "SpireCompanion.csproj"), "-c", "CoopSmoke",
                    "--nologo", "-v:q"], check=True)
    launch.MOD_OUT = project / "bin/CoopSmoke/net9.0"
    out = launch.ROOT / ".local/coop-checks"
    out.mkdir(parents=True, exist_ok=True)
    root = Path(tempfile.mkdtemp(dir=out))
    if args.record:
        (root / "record").touch()
    print(f"Test output: {root}", flush=True)
    os.environ["SPIRE_COOP_TEST_DIR"] = str(root)
    launch.main(["pair", "--rehearsal", "--port", str(args.port)])
    trial = Trial(root, args.record)
    try:
        yield trial
    finally:
        # Ask Godot to free its objects before the launcher's fallback termination.
        for role in ("bot", "host"):
            path = root / role
            if path.is_dir():
                temp = path / "shutdown"
                temp.write_text("quit", encoding="utf8")
                temp.replace(path / "request")
        deadline = time.monotonic() + 6
        while time.monotonic() < deadline and any(launch._owned(r, trial.session) for r in ("host", "bot")):
            time.sleep(.2)
        # Don't touch a new pair the user might have started in the meantime.
        launch.main(["stop"], expected_session=trial.session["token"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--record", action="store_true", help="仅保存两个测试游戏窗口的画面，不采集桌面和音频")
    parser.add_argument("--port", type=int, default=launch.DEFAULT_PORT)
    args = parser.parse_args()
    if sys.platform != "darwin":
        parser.error("实机双开检查需要 macOS、本机游戏和 .NET 9")
    with rehearsal(args) as trial:
        trial.run()


if __name__ == "__main__":
    main()
