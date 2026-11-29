# -*- coding: utf-8 -*-
"""Reference outputs of the cut guards in autopilot._WorkflowRun."""
from __future__ import annotations

import random

from autopilot import _WorkflowRun as Run

NAME = "spans"


def _spans(rng, count, hi=60.0):
    out = []
    for _ in range(count):
        start = round(rng.uniform(0.0, hi), rng.choice([2, 3, 6]))
        out.append([start, round(start + rng.choice([-0.2, 0.0, 0.01, 0.3,
                                                     rng.uniform(0.0, 9.0)]), 4)])
    return out


def _words(rng, count, hi=60.0):
    words = []
    t = rng.uniform(0.0, 2.0)
    for _ in range(count):
        start = round(t, 3)
        end = round(t + rng.uniform(0.05, 0.5), 3)
        words.append({"start": start, "end": end})
        t = end + rng.choice([0.0, 0.0, 0.02, 0.2, 1.0, rng.uniform(0.0, 3.0)])
        if t > hi:
            break
    rng.shuffle(words)
    return words


def _segments(rng, count, hi=60.0):
    rows = []
    t = rng.uniform(0.0, 3.0)
    for index in range(count):
        start = round(t, 2)
        end = round(t + rng.uniform(0.02, 6.0), 2)
        rows.append([start, end, "句子%d" % index])
        t = end + rng.uniform(0.0, 2.0)
        if t > hi:
            break
    return rows


def cases():
    rng = random.Random(20261130)
    out = []
    for _ in range(200):
        spans = _spans(rng, rng.randint(0, 8))
        out.append({"fn": "timeline_revision", "spans": spans,
                    "result": Run.timeline_revision(spans)})
        extra = _spans(rng, rng.randint(0, 4))
        out.append({"fn": "apply_expansions", "spans": spans, "intervals": extra,
                    "result": Run.apply_expansions(spans, extra)})
        fps = rng.choice([30.0, 25.0, 29.97, 60.0, 0.0, 0.5])
        duration = rng.choice([0.0, 30.0, round(rng.uniform(10.0, 80.0), 3)])
        out.append({"fn": "frame_safe_spans", "spans": spans, "fps": fps,
                    "duration": duration,
                    "result": Run.frame_safe_spans(spans, fps, duration)})
    for _ in range(300):
        spans = sorted(_spans(rng, rng.randint(0, 8)))
        segments = _segments(rng, rng.randint(0, 25))
        min_keep = rng.choice([0.3, 0.5, 0.1])
        duration = rng.choice([0.0, 40.0, round(rng.uniform(20.0, 80.0), 3)])
        result, stats = Run.sentence_safe_spans(spans, segments, min_keep=min_keep,
                                                duration=duration)
        out.append({"fn": "sentence_safe_spans", "spans": spans, "segments": segments,
                    "min_keep": min_keep, "duration": duration,
                    "result": {"spans": result, "stats": stats}})
    for _ in range(300):
        spans = sorted(_spans(rng, rng.randint(0, 8)))
        words = _words(rng, rng.randint(0, 60))
        duration = rng.choice([0.0, 0.0, 50.0])
        margin = rng.choice([0.002, 0.0, 0.01])
        merged, changes = Run.word_safe_spans(spans, words, edge_margin=margin,
                                              duration=duration)
        out.append({"fn": "word_safe_spans", "spans": spans, "words": words,
                    "edge_margin": margin, "duration": duration,
                    "result": {"spans": merged, "changes": changes}})
    for _ in range(150):
        count = rng.randint(0, 40)
        times = [round(i * 0.5 + rng.uniform(-0.1, 0.1), 3) for i in range(count)]
        diffs = [rng.choice([0.0, round(rng.uniform(0.0, 30.0), 2)]) for _ in range(count)]
        runs = [[round(rng.uniform(0.0, 20.0), 2), round(rng.uniform(20.0, 40.0), 2)]
                for _ in range(rng.randint(0, 3))]
        spans = _spans(rng, rng.randint(0, 5), hi=20.0)
        data = {"analysis": {"times": times, "diffs": diffs, "runs": runs}}
        out.append({"fn": "visual_boundaries", "times": times, "diffs": diffs,
                    "runs": runs, "spans": spans,
                    "result": Run.visual_boundaries(data, spans)})
    return out
