"""Local speech refinements checked without audio devices, model weights or a live service."""
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import sys
import threading
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'src'))
from spire_voice.audio import Microphone
from spire_voice.common import intent_for, spoken_text
from spire_voice.utterance import AudioEvent
from spire_voice.xiaomianhua import XiaomianhuaRefiner, DEFAULT_XIAOMIANHUA_URL


class SpeechIntegrationTests(unittest.TestCase):
    def test_vosk_hand_homophone_is_only_fixed_for_readouts(self):
        self.assertEqual(spoken_text("我 现在 有 几张 手排"), "我现在有几张手牌")
        self.assertEqual(spoken_text("对 有 手排 有哪些？"), "队友手牌有哪些？")
        self.assertEqual(spoken_text("帮我点手排"), "帮我点手排")
        self.assertEqual(spoken_text("手排挡"), "手排挡")

    def test_correction_is_scoped_and_does_not_promote_uncertain_commands(self):
        self.assertEqual(spoken_text("对 有 下一步 怎么打"), "队友下一步怎么打")
        self.assertEqual(spoken_text("帮我选第二章。"), "帮我选第二张")
        self.assertEqual(spoken_text("对 有 支出 一张"), "对有支出一张")
        self.assertEqual(spoken_text("对有走一步"), "对有走一步")
        self.assertEqual(spoken_text("回忆一下第二章"), "回忆一下第二章")
        for text in ("到你了？", "暂停?", "走一步？", "不要交给队友", "先别暂停", "你来打吗"):
            self.assertIsNone(intent_for(spoken_text(text)))
        self.assertEqual(spoken_text("队 友 选 第 一 张？"), "队友选第一张？")

    def test_queued_final_is_refined_once_even_if_frame_contains_partial(self):
        refine = Mock(return_value="队友选第二张")
        mic = Microphone(Path("."), refiner=refine)
        mic.stream = Mock()
        mic.decoder = Mock()
        mic.chunks.put(b"frame")
        mic.decoder.feed.return_value = [AudioEvent("partial", "对"), AudioEvent("final", "对有", "silence", b"pcm", 48000)]
        self.assertEqual(mic.next_event().text, "对")
        refine.assert_not_called()
        self.assertEqual(mic.next_event().text, "队友选第二张")
        refine.assert_called_once_with(b"pcm", 48000)

    def test_stop_does_not_wait_for_refiner_and_drops_old_reply(self):
        busy, release = threading.Event(), threading.Event()

        def slow_refine(*_):
            busy.set()
            release.wait(4)
            return "到你了"

        mic = Microphone(Path("."), refiner=slow_refine)
        mic.stream = Mock()
        mic.decoder = Mock()
        mic.decoder.feed.return_value = [AudioEvent("final", "到", "silence", b"pcm", 16000)]
        mic.chunks.put(b"frame")
        with ThreadPoolExecutor(max_workers=2) as threads:
            old = threads.submit(mic.next_event)
            try:
                self.assertTrue(busy.wait(2))
                threads.submit(mic.stop).result(timeout=1)
                self.assertIsNone(mic.stream)
                mic.stream = Mock()
                mic.reset_requested.clear()
            finally:
                release.set()
            self.assertIsNone(old.result(timeout=2))

    def test_unknown_service_gets_no_pcm_then_recovers(self):
        refine = XiaomianhuaRefiner(DEFAULT_XIAOMIANHUA_URL)
        with patch("spire_voice.xiaomianhua.probe_health", side_effect=[False, True]) as health, \
             patch("spire_voice.xiaomianhua.transcribe_pcm", return_value="手牌") as asr:
            self.assertIsNone(refine(b"pcm", 16000))
            self.assertIsNone(refine(b"pcm", 16000))
            self.assertEqual(health.call_count, 1)
            asr.assert_not_called()
            refine.retry_after = 0
            self.assertEqual(refine(b"pcm", 16000), "手牌")
            asr.assert_called_once_with(b"pcm", 16000, "http://127.0.0.1:8000/api/asr", timeout=2.0)

    def test_failed_refinement_keeps_local_transcript_and_reset_drops_it(self):
        mic = Microphone(Path("."), refiner=Mock(side_effect=TimeoutError))
        mic.stream = Mock()
        original = AudioEvent("final", "我有多少金币", "silence", b"pcm", 16000)
        mic.events.append(original)
        self.assertEqual(mic.next_event(), original)
        mic.refiner = lambda *_: (mic.reset(), "到你了")[1]
        mic.events.append(original)
        self.assertIsNone(mic.next_event())
