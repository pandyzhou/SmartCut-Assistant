# -*- coding: utf-8 -*-
"""Golden cases for the seam picker (seam_picker, longchain, the text brain's marks).

Synthetic speech: integer noise (g_transitions.make_pcm) that is loud under each word and
quiet between them. Recorded: the one-sided level/tone/shape measures and seam_axes at
random points, refine_to_valley, sentence_edges, pick_cuts without a model and with a
scripted stand-in model (every question it was asked is kept), longchain's question and
answer parsing, the text brain annotation and decision.candidate_rank.
"""
from __future__ import annotations

import random

import numpy as np

import decision
import longchain
import seam_picker

from g_transitions import make_pcm

NAME = "seam"
RATE = 16000
TEXTS = ["哈喽大家好今天我们来做火箭", "因为这个矿不够所以先去挖", "这个东西做出来了", "我们把它放在这里的",
         "那个箱子里面有什么", "但是这里不行", "然后继续往前走吧", "好了搞定", "其实它是这样的", "嗯"]
ANSWERS = ["结果：通\n理由：话题连贯\n缺口：无", "结果：勉强\n理由：略有跳跃\n缺口：一点背景",
           "结果：断\n理由：话题跳了\n缺口：前因", "我觉得是断的", "勉强能接上", "通顺", "看不出来"]


def scripted_answer(question):
    """The stand-in model's answer: chosen by the question's length (C# repeats it)."""
    return ANSWERS[len(question) % len(ANSWERS)]


class _Server:
    def __init__(self):
        self.questions = []

    def chat(self, system, user, max_tokens=600, timeout=300):
        self.questions.append({"system": system, "user": user, "max_tokens": max_tokens})
        if len(user) % 11 == 0:
            raise RuntimeError("连接被重置")
        return scripted_answer(user)


def _material(rng):
    duration = rng.choice([30.0, 50.0])
    segments, words = [], []
    t = rng.uniform(0.3, 1.0)
    while t < duration - 3.0:
        text = rng.choice(TEXTS)
        start = t
        for ch in text:
            length = rng.uniform(0.1, 0.25)
            words.append({"start": round(t, 3), "end": round(t + length, 3), "word": ch,
                          "probability": 0.9})
            t += length + rng.choice([0.0, 0.0, 0.02, 0.06])
        segments.append([round(start, 3), round(words[-1]["end"], 3), text])
        t = words[-1]["end"] + rng.uniform(0.25, 2.5)
    total = int(duration * RATE)
    loud = np.zeros(total, dtype=bool)
    for word in words:
        loud[int(word["start"] * RATE):int(word["end"] * RATE)] = True
    blocks, i = [], 0
    while i < total:
        j = i
        while j < total and loud[j] == loud[i]:
            j += 1
        blocks.append([j - i, rng.choice([40, 56, 64]) if loud[i] else rng.choice([1, 2]), 3 if loud[i] else 0])
        i = j
    seed = rng.randint(1, 2 ** 31)
    audio = np.asarray(make_pcm(seed, blocks), dtype=np.float32) / 32768.0
    return duration, segments, words, seed, blocks, audio


def _gaps(rng, segments):
    gaps = []
    k = 1
    while k < len(segments) - 1:
        if rng.random() < 0.45:
            left = segments[k - 1][1] + rng.choice([0.0, 0.08, -0.05])
            last = min(len(segments) - 1, k + rng.randint(0, 2))
            right = segments[last + 1][0] - rng.choice([0.0, 0.1]) if last + 1 < len(segments) else segments[last][1] + 0.5
            if right - left > 0.3:
                gaps.append((round(left, 3), round(right, 3)))
            k = last + 2
        else:
            k += 1
    return gaps


def _plain(value):
    if isinstance(value, np.ndarray):
        return [float(v) for v in value.tolist()]
    if isinstance(value, dict):
        return {k: _plain(v) for k, v in value.items()}
    if isinstance(value, (list, tuple)):
        return [_plain(v) for v in value]
    if isinstance(value, (np.floating,)):
        return float(value)
    if isinstance(value, (np.integer,)):
        return int(value)
    return value


def _measure_cases(rng):
    out = []
    for _ in range(6):
        duration, segments, words, seed, blocks, audio = _material(rng)
        points = []
        for _ in range(40):
            t = round(rng.uniform(-0.05, duration + 0.05), 3)
            win = rng.choice([0.1, 0.02, 0.05])
            points.append({
                "t": t, "win": win,
                "db_at": float(seam_picker.db_at(audio, t, win=win)),
                "tone_at": float(seam_picker.tone_at(audio, t, win=win)),
                "side_db": [float(seam_picker.side_db(audio, t, side)) for side in ("before", "after")],
                "side_tone": [float(seam_picker.side_tone(audio, t, side)) for side in ("before", "after")],
                "side_shape": [_plain(seam_picker.side_shape(audio, t, side)) for side in ("before", "after")],
                "shape_at": _plain(seam_picker.shape_at(audio, t)),
            })
        axes = []
        for _ in range(30):
            a = round(rng.uniform(0.0, duration), 3)
            b = round(min(duration, a + rng.uniform(0.3, 8.0)), 3)
            axes.append({"left": a, "right": b, "axes": _plain(seam_picker.seam_axes(audio, a, b))})
        valleys = []
        for _ in range(30):
            t = round(rng.uniform(0.0, duration), 3)
            lo = rng.choice([None, round(t - rng.uniform(0.0, 0.2), 3)])
            hi = rng.choice([None, round(t + rng.uniform(0.0, 0.2), 3)])
            valleys.append({"t": t, "lo": lo, "hi": hi,
                            "result": _plain(seam_picker.refine_to_valley(audio, t, lo=lo, hi=hi))})
        out.append({"fn": "measures", "seed": seed, "blocks": blocks, "points": points, "axes": axes,
                    "valleys": valleys, "edges": seam_picker.sentence_edges(segments
                                                                             + [[5.0, 5.0, "空"], [7.0, "x", "坏"]])})
    return out


def _pick_cases(rng):
    out = []
    for case in range(10):
        duration, segments, words, seed, blocks, audio = _material(rng)
        gaps = _gaps(rng, segments)
        use_words = words if case % 3 else None
        server = _Server() if case % 2 else None
        cuts = seam_picker.pick_cuts(segments, audio, gaps, words=use_words, lc_server=server)
        out.append({"fn": "pick", "seed": seed, "blocks": blocks, "segments": segments, "words": use_words,
                    "gaps": [list(g) for g in gaps], "server": server is not None,
                    "questions": server.questions if server else [], "cuts": _plain(cuts)})
    return out


def _longchain_cases(rng):
    out = []
    raws = ANSWERS + ["结果：通顺\n理由：x", "  结果: 勉强  \n理由: 有点跳\n缺口: 背景", "", "理由：没说结果\n断",
                      "结果：断\n理由：" + "很长" * 30 + "\n缺口：" + "缺" * 50]
    for raw in raws:
        class _Fixed:
            def chat(self, system, user, max_tokens=600):
                return raw
        before = rng.choice(TEXTS) + "[逻辑:因为]"
        after = rng.choice(TEXTS)
        level = rng.choice(["sentence", "paragraph", "article"])
        out.append({"fn": "longchain", "raw": raw, "before": before, "after": after, "level": level,
                    "question": longchain.build_question(before, "（中间省略）", after, level),
                    "result": longchain.judge(before, "（中间省略）", after, level=level, server=_Fixed())})
    out.append({"fn": "levels", "rows": [[s, longchain.level_for_removed(s)] for s in (None, 0.0, 1.99, 2.0, 11.9, 12.0, 40.0)],
                "system": longchain.SYSTEM, "clip": longchain.build_question("a\nb" * 400, "c" * 500, "", "sentence")})
    return out


def _annotate_cases(rng):
    from brains.base import WordSource
    from brains.text_brain import TextBrain
    ws = WordSource("")
    ws.set_words([{"start": 0.0, "end": 0.2, "word": "好"}])
    brain = TextBrain(words=ws)
    texts = TEXTS + ["", "  这 个 的 ", "因为所以但是然而", "那些东西们", "第一"]
    return [{"fn": "annotate", "rows": [[t, seam_picker._annotate(brain, t), seam_picker._annotate(None, t)] for t in texts],
             "texts_around": [[l, r, list(seam_picker._texts_around([(0.0, 1.0, "一"), (1.5, 2.0, "二"), (3.0, 4.0, "三")], l, r))]
                              for l, r in ((1.0, 3.0), (0.5, 1.45), (2.1, 2.95), (4.5, 5.0), (-1.0, 0.0))],
             "rank": list(decision.candidate_rank())}]


def cases():
    rng = random.Random(5150)
    return _measure_cases(rng) + _pick_cases(rng) + _longchain_cases(rng) + _annotate_cases(rng)
