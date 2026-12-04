# -*- coding: utf-8 -*-
"""Golden cases for subtitle proofreading and caption edge refinement (phase 5 of the port).

proofread: accept_correction (glossary changes and same-sound character fixes), parse_batch,
the batch prompts with and without a knowledge base, select_entries' literal and weak hits,
and correct_texts with a scripted stand-in model (every prompt it was given is kept);
subtitle_quality.correct_rows on top. audiofeat_bounds.refine_caption_segments on synthetic
speech built from g_transitions' integer noise.
"""
from __future__ import annotations

import random
import shutil
import tempfile
from unittest import mock

import numpy as np

import audiofeat_bounds
import proofread
import subtitle_quality

from g_transitions import make_pcm

NAME = "proofread"

TABLE = "六氟化铀 ← 六伏化油、六幅化油\n子枫 ← 子凤\n富硅岩燃料\n量子锭 ← 量子定"
PAIRS_SOURCE = [("六伏化油做出来了", "六氟化铀做出来了"), ("这个东西", "这个东锡"), ("我们去挖矿", "你们去挖矿"),
                ("做三个", "做四个"), ("他说：好的", "她说：好的"), ("放在这里吧", "放在这里吧。"), ("量子定", "量子锭"),
                ("这里是熔炉", "这里是融炉"), ("长度不够", "常度不够"), ("绿色的方块", "律色的方块"), ("我先去", "我先去吧"),
                ("子凤来了", "子枫来了"), ("呃那个", "饿那个"), ("一二三四五", "一二三四五"), ("机器坏了", "机器怀了"),
                ("这个", "抱歉，这个"), ("用钻石镐", "用钻石搞"), ("A2", "A3"), ("…好", "好"), ("东西", "冬西")]
ANSWERS = ["1. {0}\n2. {1}", "1. {0}", "我不知道", "1、{0}\n2、{1}\n3、{2}"]


class _Server:
    def __init__(self, rows):
        self.rows = rows
        self.prompts = []

    def complete(self, prompt, n_predict=512, timeout=180):
        self.prompts.append({"prompt": prompt, "n_predict": n_predict})
        count = prompt.split("【待校对（只输出这些编号）】\n", 1)[1].split("\n\n", 1)[0].count("\n") + 1
        if len(prompt) % 5 == 0:
            return "格式不对"
        lines = []
        for k in range(count):
            mutated = self.rows[(len(prompt) + k) % len(self.rows)]
            lines.append("%d. %s" % (k + 1, mutated))
        return "\n".join(lines)


def _accept_cases():
    pairs = proofread.known_pairs_from_table(TABLE)
    rows = []
    for old, new in PAIRS_SOURCE:
        rows.append({"old": old, "new": new,
                     "violation": proofread.correction_violation(old, new, pairs),
                     "plain": proofread.accept_correction(old, new, pairs),
                     "homophone": proofread.accept_correction(old, new, pairs, allow_homophone=True)})
    parses = []
    for raw, n in (("1. 甲\n2. 乙", 2), ("1. 甲\n\n2. 乙\n", 2), ("2. 乙\n1. 甲", 2), ("1. 甲", 2), ("1、甲\n2：乙", 2),
                   ("  3 . 丙", 1), ("1. ", 1), ("说明：\n1. 甲", 1), ("", 0), ("1.甲 ", 1)):
        parses.append({"raw": raw, "n": n, "result": proofread.parse_batch(raw, n)})
    return [{"fn": "accept", "table": TABLE, "rows": rows, "parses": parses}]


def _kb():
    return [("六氟化铀", ["六伏化油", "六幅化油"], "03_材料化学"), ("熔炉", ["融炉"], "02_机器设备"),
            ("钻石镐", ["钻石搞"], "02_机器设备"), ("哈喽", [], "05_口头语"), ("富硅岩燃料", ["含氟硅岩燃料"], "03_材料化学"),
            ("子枫", ["子凤"], "自定义"), ("单", ["丹"], "07_单位与符号")]


def _batch_cases(rng):
    out = []
    texts = [old for old, _new in PAIRS_SOURCE]
    for _ in range(8):
        items = [(i, rng.choice(texts)) for i in range(rng.randint(1, 5))]
        before = [(100 + i, rng.choice(texts)) for i in range(rng.randint(0, 3))]
        after = [(200 + i, rng.choice(texts)) for i in range(rng.randint(0, 3))]
        prompt_kb, hits, used = proofread.build_batch_kb(items, None, _kb(), before=before, after=after)
        chosen, used2 = proofread.select_entries([t for _c, t in before + items + after], _kb())
        out.append({"fn": "batch", "items": items, "before": before, "after": after,
                    "plain": proofread.build_batch(items, TABLE, before=before, after=after),
                    "kb": prompt_kb, "hits": hits, "used": used,
                    "chosen": [list(e[:2]) + [e[2]] for e in chosen], "used2": used2})
    return out


def _correct_cases(rng):
    out = []
    mutated = [new for _old, new in PAIRS_SOURCE]
    for case in range(8):
        items = [(i, rng.choice([old for old, _new in PAIRS_SOURCE])) for i in range(rng.randint(1, 30))]
        server = _Server(mutated)
        logs = []
        kb = _kb() if case % 2 else None
        with mock.patch.object(proofread, "log", logs.append):
            changes, lowconf = proofread.correct_texts(items, TABLE, server, batch=rng.choice([8, 16, 4]), kb_all=kb,
                                                       context=rng.choice([4, 0, 2]), progress=logs.append)
        out.append({"fn": "correct", "items": items, "kb": bool(kb), "batch": None, "prompts": server.prompts,
                    "changes": {str(k): v for k, v in changes.items()}, "lowconf": {str(k): v for k, v in lowconf.items()},
                    "logs": logs})
    return out


def _caption_cases(rng):
    out = []
    for _ in range(8):
        rate = 16000
        words, evidence, segments = [], [], []
        t = rng.uniform(0.3, 1.0)
        for k in range(rng.randint(1, 6)):
            row_words = []
            for _w in range(rng.randint(1, 5)):
                length = rng.uniform(0.12, 0.35)
                row_words.append({"start": round(t, 3), "end": round(t + length, 3), "word": "字"})
                t += length + rng.choice([0.0, 0.03])
            start = round(row_words[0]["start"] + rng.choice([0.0, 0.05, -0.08]), 3)
            end = round(row_words[-1]["end"] + rng.choice([0.0, -0.04, 0.1]), 3)
            segments.append((start, end, "字幕"))
            evidence.append({"words": row_words, "source_audio_tracks": rng.choice([[0], [1], [0, 1], None])})
            words.extend(row_words)
            t += rng.uniform(0.2, 1.2)
        total = int((t + 1.0) * rate)
        loud = np.zeros(total, dtype=bool)
        for w in words:
            a = int((w["start"] - rng.choice([0.0, 0.06])) * rate)
            b = int((w["end"] + rng.choice([0.0, 0.08])) * rate)
            loud[max(0, a):b] = True
        blocks, i = [], 0
        while i < total:
            j = i
            while j < total and loud[j] == loud[i]:
                j += 1
            blocks.append([j - i, 56 if loud[i] else 1, 3 if loud[i] else 0])
            i = j
        seed = rng.randint(1, 2 ** 31)
        audio = np.asarray(make_pcm(seed, blocks), dtype=np.float32) / 32768.0
        tracks = rng.choice([[0], [1], None])
        refined = audiofeat_bounds.refine_caption_segments(audio, segments, evidence, tracks)
        out.append({"fn": "caption", "seed": seed, "blocks": blocks, "segments": [list(s) for s in segments],
                    "evidence": evidence, "tracks": tracks, "refined": [list(r) for r in refined]})
    return out


def _rows_case():
    home = tempfile.mkdtemp(prefix="golden_proofread_")
    try:
        rows = [{"a": 1.0, "b": 2.0, "text": old} for old, _new in PAIRS_SOURCE[:12]]
        server = _Server([new for _old, new in PAIRS_SOURCE])

        class _Context:
            def __init__(self, *args, **kwargs):
                pass

            def __enter__(self):
                return server

            def __exit__(self, *exc):
                return False

        logs = []
        with mock.patch.object(proofread, "Server", _Context), \
                mock.patch.object(proofread, "load_resources", return_value=(TABLE, set(), _kb())), \
                mock.patch.object(proofread, "log", logs.append):
            result = subtitle_quality.correct_rows([dict(r) for r in rows], log=logs.append, use_model=True)
        return [{"fn": "rows", "rows": rows, "result": result, "prompts": server.prompts, "logs": logs}]
    finally:
        shutil.rmtree(home, ignore_errors=True)


def cases():
    rng = random.Random(7070)
    return _accept_cases() + _batch_cases(rng) + _correct_cases(rng) + _caption_cases(rng) + _rows_case()
