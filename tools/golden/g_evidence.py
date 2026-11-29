# -*- coding: utf-8 -*-
"""Reference outputs of index.py's recognition evidence helpers.

_split_long_segment (with the evidence rows it appends, timing flags and
diagnostics included), looks_like_loop and align_segment_evidence, on random
recogniser segments shaped like faster-whisper's.
"""
from __future__ import annotations

import random
from types import SimpleNamespace as NS

import index

NAME = "evidence"

CHARS = "我们今天来做一个新的机器然后把矿石放进去就可以了这个东西很好用对吧硅"
TEMPLATES = ["感谢观看", "请不吝点赞订阅转发打赏支持明镜与点点栏目", "字幕由Amara.org社区提供", "中文字幕志愿者",
             "以下是中文游戏实况解说，语言为普通话。"]
TRACKS = [None, 0, 2, [1, 3], [], [True], True, [0]]


def _words(rng, start, count):
    words, t = [], start
    for _ in range(count):
        text = "".join(rng.choice(CHARS) for _ in range(rng.choice([1, 1, 1, 2, 2, 3])))
        if rng.random() < 0.1:
            text = " " + text
        if rng.random() < 0.03:
            text = ""
        duration = rng.choice([0.0, 0.005, 0.014, 0.12, 0.2, 0.3, 0.5, 1.2, 3.0, 4.6, rng.uniform(0.05, 0.6)])
        gap = rng.choice([0.0, 0.0, 0.02, 0.1, 0.3, 0.35, 0.45, 0.46, 0.8, 2.0, 9.0, rng.uniform(0, 0.6)])
        probability = rng.choice([None, 0.001, 0.009, 0.04, 0.3, 0.9, 0.99, rng.random()])
        end = t + duration if rng.random() > 0.02 else t - 0.1  # now and then reversed
        words.append(NS(start=t, end=end, word=text, probability=probability))
        t += duration + gap
    return words


def _segment(rng):
    start = round(rng.uniform(0, 3000), rng.choice([2, 3, 6]))
    words = _words(rng, start + rng.choice([0.0, 0.05, 0.3]), rng.choice([0, 1, 2, 3, 5, 8, 14, 25]))
    end = (words[-1].end if words else start) + rng.choice([0.0, 0.02, 0.3, 25.0])
    if rng.random() < 0.15:
        end = start + rng.choice([0.2, 0.39, 6.5, 13.0, 30.0, 120.0])
    text = "".join(str(w.word) for w in words)
    roll = rng.random()
    if roll < 0.08 and len(text) > 2:
        text = text[:-1]  # word list no longer spells the sentence
    elif roll < 0.14:
        text = rng.choice(TEMPLATES)
    elif roll < 0.2:
        text = rng.choice(["硅", "哈哈", "好的我们", "abc"]) * rng.randint(2, 9)
    elif roll < 0.25:
        text = " ".join(text)
    text = text.strip()
    seg = NS(start=start, end=end, text=text, words=words,
             avg_logprob=rng.choice([None, -0.2, -1.5, rng.uniform(-3, 0)]),
             no_speech_prob=rng.choice([None, 0.01, 0.9, rng.random()]))
    return seg, text


def _seg_json(seg):
    return {"start": seg.start, "end": seg.end, "text": seg.text,
            "words": [{"start": w.start, "end": w.end, "word": w.word, "probability": w.probability} for w in seg.words],
            "avg_logprob": seg.avg_logprob, "no_speech_prob": seg.no_speech_prob}


def _loop_texts(rng):
    texts = ["", "硅硅硅", "硅硅硅硅硅硅", "我们我们我们我们", "abcabcabcabc", "这是一句正常的话没有重复",
             "  哈哈哈哈哈  ", "    ", "a a a a a a", "好的好的好的好的好的", "一二三四五六七八九十",
             "啊啊啊啊啊啊啊啊啊啊啊啊啊啊啊啊啊啊啊啊", "第一句。第二句。第三句。", "xyxyxyxy", "xyzxyzxyzxy"]
    for _ in range(300):
        pool = rng.choice(["硅矿", "我们的", "ab ", CHARS, "哈"])
        if rng.random() < 0.5:
            unit = "".join(rng.choice(pool) for _ in range(rng.randint(1, 4)))
            texts.append(("".join(rng.choice(CHARS) for _ in range(rng.randint(0, 14)))
                          + unit * rng.randint(1, 6)
                          + "".join(rng.choice(CHARS) for _ in range(rng.randint(0, 6)))))
        else:
            texts.append("".join(rng.choice(pool) for _ in range(rng.randint(0, 30))))
    return texts


def _align_case(rng, rows):
    segs = []
    for row in rows:
        roll = rng.random()
        start, end, text = row["start"], row["end"], row["text"]
        if roll < 0.15:
            continue  # sentence dropped
        if roll < 0.3:
            start, end = start + rng.choice([0.03, -0.5, 1.0]), end + rng.choice([0.0, 0.5])
        if roll < 0.4:
            text = text.replace("矿石", "硅岩") + "了"
        segs.append((start, end, text))
    for _ in range(rng.randint(0, 2)):
        at = rng.uniform(0, 3000)
        segs.insert(rng.randint(0, len(segs)), (at, at + rng.uniform(0.2, 4.0), "新加的句子"))
    if rng.random() < 0.2:
        rng.shuffle(segs)
    evidence = [dict(row) for row in rows]
    for row in evidence:
        if rng.random() < 0.05:
            row.pop("start", None)
        if rng.random() < 0.1:
            row["source_audio_tracks"] = rng.choice([[], [4], [1, 2], None])
    tracks = rng.choice(TRACKS)
    return {"fn": "align", "segs": [list(s) for s in segs], "evidence": evidence,
            "tracks": index._audio_track_ids(tracks),
            "result": index.align_segment_evidence(segs, evidence, tracks)}


def cases():
    rng = random.Random(20261201)
    out = []
    pool = []
    for _ in range(700):
        seg, text = _segment(rng)
        for max_len, prefer_gap in ((12.0, 0.45), (8.0, 0.35)):
            tracks = rng.choice(TRACKS)
            evidence = []
            result = index._split_long_segment(seg, text, max_len, prefer_gap, evidence_out=evidence,
                                               source_audio_track=tracks)
            out.append({"fn": "split", "seg": _seg_json(seg), "text": text, "max_len": max_len,
                        "prefer_gap": prefer_gap, "tracks": index._audio_track_ids(tracks),
                        "result": [list(row) for row in result], "evidence": evidence})
            pool.extend(evidence)
    out += [{"fn": "loop", "text": text, "result": index.looks_like_loop(text)} for text in _loop_texts(rng)]
    for _ in range(150):
        start = rng.randrange(0, max(1, len(pool) - 12))
        out.append(_align_case(rng, pool[start:start + rng.randint(0, 12)]))
    for _ in range(120):
        start = rng.randrange(0, max(1, len(pool) - 10))
        rows = [dict(row) for row in pool[start:start + rng.randint(0, 10)]]
        for row in rows:
            roll = rng.random()
            if roll < 0.2:
                row["source_audio_tracks"] = rng.choice([[], [3], [0, 2], [1]])
            elif roll < 0.3:
                row["source_audio_track"] = rng.choice([0, 2, None])
                row["source_audio_tracks"] = []
            if rng.random() < 0.25 and rows:
                twin = rng.choice(rows)
                row["start"], row["end"] = twin["start"], twin["end"]
        segs = [(row["start"], row["end"], row["text"]) for row in rows]
        pairs = list(zip(segs, rows))
        rng.shuffle(pairs)
        segs, rows = [p[0] for p in pairs], [p[1] for p in pairs]
        if rng.random() < 0.1 and segs:
            segs = segs[:-1]
        result = index.sort_segment_evidence_pairs(segs, rows)
        out.append({"fn": "sort", "segs": [list(s) for s in segs], "rows": rows,
                    "result": [[list(s) for s in result[0]], result[1], result[2]]})
    return out
