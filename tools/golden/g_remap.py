# -*- coding: utf-8 -*-
"""Reference outputs of subtitle remapping onto the edited timeline (subtitles.py, pr_subtitles.py)."""
from __future__ import annotations

import difflib
import json
import os
import random
import re
import shutil
import tempfile

import autocut
import pr_subtitles
import subtitles

NAME = "remap"

PIECES = ["我们", "然后", "这个", "材料", "放进去", "看看", "效果", "所以", "OK", "嗯", "呃",
          "好的", "其实", "机器", "合成", "一下", "😀", "，", "。", " ", "因为", "123", "test"]


def _sentence(rng, lo=1, hi=14):
    return "".join(rng.choice(PIECES) for _ in range(rng.randint(lo, hi)))


def _words(rng, compact, start, end):
    tokens = []
    i = 0
    while i < len(compact):
        n = rng.randint(1, 3)
        tokens.append(compact[i:i + n])
        i += n
    words = []
    if not tokens:
        return words
    step = max(end - start, 0.01) / len(tokens)
    t = start
    for token in tokens:
        word = {"start": round(t, 3), "end": round(t + step * rng.uniform(0.3, 1.0), 3)}
        word["word" if rng.random() < 0.5 else "text"] = token
        if rng.random() < 0.6:
            word["probability"] = round(rng.uniform(0.0, 1.0), 3)
        if rng.random() < 0.2:
            word["extra"] = rng.randint(0, 9)
        words.append(word)
        t += step
    return words


def _segment(rng, start):
    text = _sentence(rng)
    end = round(start + rng.choice([0.03, 0.3, 1.0, 2.5, rng.uniform(0.5, 9.0)]), 3)
    compact = re.sub(r"\s+", "", text)
    evidence = {"segment_id": "s%03d" % rng.randint(0, 999)}
    style = rng.random()
    if style < 0.45:
        evidence["words"] = _words(rng, compact, start, end)
        evidence["text"] = text
    elif style < 0.65:
        # A glossary correction changed the length: text_original keeps what ASR heard.
        original = compact
        if len(original) >= 2:
            cut = rng.randint(0, len(original) - 1)
            text = original[:cut] + rng.choice(["材料包", "X", "", "机"]) + original[cut + 1:]
        evidence["words"] = _words(rng, original, start, end)
        evidence["text_original"] = original
        evidence["text"] = text
    elif style < 0.75:
        evidence["words"] = _words(rng, compact[:-1] or "a", start, end)
    elif style < 0.85:
        evidence["words"] = [{"start": start, "word": compact}]
    if rng.random() < 0.05:
        evidence["asr_flags"] = [rng.choice(["timestamp_alignment_suspected", "other"])]
    return [start, end, text], evidence


def _segments(rng, count):
    rows, evidence = [], []
    t = round(rng.uniform(0.0, 3.0), 3)
    for _ in range(count):
        row, ev = _segment(rng, t)
        rows.append(row)
        evidence.append(ev)
        t = round(row[1] + rng.choice([-0.3, 0.0, 0.1, 0.8, 2.0]), 3)
    return rows, evidence


def _keep(rng, hi):
    spans = []
    t = 0.0
    while t < hi:
        start = round(t + rng.uniform(0.0, 3.0), 3)
        end = round(start + rng.uniform(0.02, 6.0), 3)
        spans.append([start, end])
        t = end
    if rng.random() < 0.2:
        spans.append([5.0, 4.0])
    return spans


def _pieces(spans, rng):
    pieces = []
    for start, end in spans:
        if end <= start:
            continue
        if pieces and rng.random() < 0.2 and pieces[-1][0] == "trim":
            last = pieces.pop()
            fade = min(0.2, (last[2] - last[1]) / 2, (end - start) / 2)
            pieces.append(("trim", last[1], round(last[2] - fade, 6)))
            pieces.append((rng.choice(["bridge", "audio_bridge"]),
                           (round(last[2] - fade, 6), last[2]), (start, round(start + fade, 6))))
            pieces.append(("trim", round(start + fade, 6), end))
        else:
            pieces.append(("trim", start, end))
    return pieces


def _issue_cases(rng):
    cases = [
        (0.0, 10.0, "好", {}), (0.0, 3.0, "好", {"asr_flags": ["alignment_repair_failed"]}),
        (0.0, 1.0, "你好世界", {"words": [{"start": 0.0, "end": 5.0, "word": "你"}]}),
        (0.0, 0.2, "你好世界啊", {"words": [{"start": 0.1, "end": 0.1, "word": "你", "probability": 0.01},
                                       {"start": 0.1, "end": 0.105, "word": "好", "probability": 0.5}]}),
        (0.0, 3.0, "请不吝点赞订阅", {"words": [{"start": 0.0, "end": 1.0, "word": "请", "probability": 0.001}]}),
        (0.0, 30.0, "a b c d e f g h i j k l", {"words": [{"start": 0.0, "end": 0.5, "word": "a"},
                                                       {"start": 20.0, "end": 20.5, "word": "b"}]}),
        (0.0, 2.0, "Amara.org 字幕", {"words": [{"start": 0.0, "end": 1.0, "text": "x", "probability": "0.005"}]}),
        (1.0, 1.0, "", None), (0.0, 1.0, "...", {"words": "notalist"}),
    ]
    for _ in range(80):
        row, ev = _segment(rng, round(rng.uniform(0.0, 10.0), 3))
        cases.append((row[0], row[1], row[2], ev))
    return cases


def cases():
    rng = random.Random(20261130)
    out = []
    for _ in range(300):
        a = "".join(rng.choice("我们然后材料机器abcab") for _ in range(rng.randint(0, 14)))
        b = "".join(rng.choice("我们然后材料机器abcab") for _ in range(rng.randint(0, 14)))
        if rng.random() < 0.4 and a:
            cut = rng.randint(0, len(a))
            b = a[:cut] + rng.choice(["", "X", "材料包", "abc"]) + a[cut + rng.randint(0, 2):]
        opcodes = difflib.SequenceMatcher(None, a, b, autojunk=False).get_opcodes()
        out.append({"fn": "sequence_matcher", "a": a, "b": b, "result": [list(op) for op in opcodes]})
    for start, end, text, evidence in _issue_cases(rng):
        out.append({"fn": "timing_alignment_issue", "start": start, "end": end, "text": text,
                    "evidence": evidence,
                    "result": subtitles.timing_alignment_issue(start, end, text, evidence)})
    for _ in range(150):
        rows, evidence = _segments(rng, rng.randint(0, 6))
        mode = rng.random()
        ws = evidence if mode < 0.7 else (evidence[:-1] if mode < 0.8 and evidence else None)
        kept, kept_evidence, blocked = subtitles.sanitize_source_segments(rows, ws)
        out.append({"fn": "sanitize_source_segments", "segments": rows, "word_segments": ws,
                    "result": {"kept": kept, "kept_evidence": kept_evidence, "blocked": blocked}})
        for row, ev in zip(rows, evidence):
            a, b = row[0], row[1]
            ws_ = round(rng.uniform(a - 1.0, b), 3)
            we_ = round(ws_ + rng.uniform(0.0, b - a + 1.0), 3)
            out.append({"fn": "_crop_text_to_window", "text": row[2], "evidence": ev,
                        "window": [ws_, we_], "segment": [a, b],
                        "result": subtitles._crop_text_to_window(row[2], ev, ws_, we_, a, b)})
            out.append({"fn": "_corrected_char_words", "text": row[2], "evidence": ev,
                        "result": subtitles._corrected_char_words(row[2], ev)})
    for _ in range(200):
        rows, evidence = _segments(rng, rng.randint(0, 8))
        hi = rows[-1][1] + 2.0 if rows else 10.0
        keep = _keep(rng, hi)
        use_evidence = rng.random() < 0.8
        timeline, total = pr_subtitles._timeline(keep)
        mapped, mapped_evidence = subtitles.remap(rows, timeline, word_segments=evidence if use_evidence else None,
                                                  return_evidence=True)
        out.append({"fn": "remap", "segments": rows, "keep": keep,
                    "word_segments": evidence if use_evidence else None,
                    "result": {"rows": mapped, "evidence": mapped_evidence,
                               "timeline": timeline, "total": total}})
        pieces = _pieces(keep, rng)
        sequence = autocut.build_sequence_timeline(pieces, tracks=rng.choice([[0], [0, 1]]))
        mapped, mapped_evidence = subtitles.remap(rows, sequence, word_segments=evidence if use_evidence else None,
                                                  return_evidence=True)
        out.append({"fn": "remap_sequence", "segments": rows, "pieces": [list(p) for p in pieces],
                    "tracks": sequence["selected_audio_tracks"],
                    "word_segments": evidence if use_evidence else None,
                    "result": {"rows": mapped, "evidence": mapped_evidence}})
        index_dir = tempfile.mkdtemp()
        try:
            with open(os.path.join(index_dir, "index.json"), "w", encoding="utf-8") as handle:
                json.dump({"segment_evidence": evidence}, handle, ensure_ascii=False)
            cleaned, cleaned_evidence, diagnostics = pr_subtitles.mapped_segments(
                index_dir, keep, source_segments=rows,
                source_evidence=evidence if use_evidence else None,
                return_evidence=True, return_diagnostics=True)
        finally:
            shutil.rmtree(index_dir, ignore_errors=True)
        out.append({"fn": "mapped_segments", "segments": rows, "keep": keep,
                    "word_segments": evidence if use_evidence else None,
                    "result": {"rows": cleaned, "evidence": cleaned_evidence,
                               "blocked": diagnostics["blocked_rows"]}})
    for _ in range(200):
        rows, evidence = _segments(rng, rng.randint(0, 6))
        if rng.random() < 0.3:
            rows.insert(rng.randint(0, len(rows)), [rows[-1][1] + 0.1 if rows else 0.0,
                                                    (rows[-1][1] if rows else 0.0) + 0.4, "嗯"])
            evidence.insert(0, {})
            evidence = evidence[:len(rows)]
        target, maximum, minimum = rng.choice([(15, 15, 6), (8, 10, 3), (4, 4, 2)])
        use_evidence = rng.random() < 0.8
        cues, cue_evidence = subtitles.semantic_segment_cues(
            rows, word_segments=evidence if use_evidence else None, target_chars=target,
            max_chars=maximum, min_chars=minimum, return_evidence=True)
        out.append({"fn": "semantic_segment_cues", "segments": rows,
                    "word_segments": evidence if use_evidence else None,
                    "target": target, "max": maximum, "min": minimum,
                    "result": {"rows": cues, "evidence": cue_evidence}})
    return out
