from __future__ import annotations

import os
import re
import sys
from pathlib import Path

INTENTS = {
    "暂停": "pause", "等一下": "pause", "停": "pause",
    "恢复": "resume", "继续": "resume", "继续操作": "resume",
    "到你了": "handoff", "你来打": "handoff", "你来": "handoff",
}


def compact(text: str) -> str:
    return re.sub(r"[\s，。！？、,.!?：:；;]+", "", text)


def spoken_text(text: str) -> str:
    """Keep questions read-only and correct unambiguous game vocabulary in complete phrases."""
    clean = compact(text)
    if not clean:
        return ""
    # Vosk can hear 手牌 as 手排. Only rewrite a complete read-only hand query.
    if re.fullmatch(r"(?:(?:我|我的|队友|对[有友油])?(?:现在|当前)?(?:还剩|还有|有)?(?:几|多少)张手排|"
                    r"(?:我|我的|队友|对[有友油])?(?:现在|当前)?的?手排(?:有哪些牌?|有什么牌?|有啥牌?|是什么|还有什么牌))", clean):
        clean = clean.replace("手排", "手牌")
    # Limit uncertain homophones of 队友 to read-only questions, never an imperative.
    clean = re.sub(r"^对[有友油](?=(?:手牌|下一步|奖励|状态|能量|还有多少|现在有))", "队友", clean)
    clean = re.sub(r"^((?:帮我|替我|队友|让队友)?选(?:择)?第[一二三四五六七八九十1-9])章$", r"\1张", clean)
    return clean + ("？" if re.search(r"[?？]", text) else "")


def intent_for(text: str) -> str | None:
    # Punctuation must not turn "到你了？" into a handoff.
    return None if re.search(r"[?？]", text) else INTENTS.get(compact(text))


def speech_text(text: str) -> str:
    text = re.sub(r"```[\s\S]*?```", "", text)
    text = re.sub(r"!\[[^\]]*\]\([^)]*\)", "", text)
    text = re.sub(r"\[([^\]]+)\]\([^)]*\)", r"\1", text)
    text = re.sub(r"https?://\S+", "", text)
    text = re.sub(r"\[/?(?:b|i|u|s|color|url|font_size)(?:=[^\]]*)?\]", "", text)
    text = re.sub(r"\b(?:c\d+@\w+|(?:card|option|enemy|select|reward):[\w:-]+)\b", "", text)
    text = re.sub(r"(?m)^\s*(?:#{1,6}\s*|[-*>]\s+|\d+[.)]\s+)", "", text)
    text = re.sub(r"[*_`|]", "", text)
    return re.sub(r"\s+", " ", text).strip()[:2000]


def default_token_file() -> Path:
    if sys.platform == "darwin":
        root = Path.home() / "Library/Application Support/SlayTheSpire2"
    elif sys.platform == "win32":
        root = Path(os.environ.get("APPDATA", Path.home() / "AppData/Roaming")) / "SlayTheSpire2"
    else:
        root = Path(os.environ.get("XDG_DATA_HOME", Path.home() / ".local/share")) / "SlayTheSpire2"
    return root / "spire-companion/voice-session.json"
