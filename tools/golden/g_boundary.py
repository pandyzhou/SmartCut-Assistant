# -*- coding: utf-8 -*-
"""Reference outputs of boundary_refiner.py."""
from __future__ import annotations

import random

import boundary_refiner
from g_silence_trim import audio_from

NAME = "boundary"

ACTIVITY_RECIPES = [
    [],
    [{"kind": "silence", "samples": 16000}],
    [{"kind": "silence", "samples": 8000},
     {"kind": "square", "samples": 4800, "amp": 3000, "half": 40},
     {"kind": "silence", "samples": 1000},
     {"kind": "square", "samples": 3200, "amp": 8000, "half": 20},
     {"kind": "silence", "samples": 12000}],
    [{"kind": "noise", "samples": 9600, "amp": 40, "seed": 3},
     {"kind": "square", "samples": 6400, "amp": 3000, "half": 40},
     {"kind": "noise", "samples": 9600, "amp": 40, "seed": 5},
     {"kind": "square", "samples": 960, "amp": 3000, "half": 40},
     {"kind": "noise", "samples": 16000, "amp": 40, "seed": 9}],
    [{"kind": "square", "samples": 100, "amp": 3000, "half": 10}],
    [{"kind": "square", "samples": 32000, "amp": 3000, "half": 40}],
]


def _activity_recipe(rng):
    segments = []
    for _ in range(rng.randint(1, 8)):
        samples = rng.choice([160, 320, 800, 1600, 3200, 4800, 9600]) + rng.randint(0, 300)
        # Silence and square waves only: their frame levels take a few discrete values, so the
        # percentile threshold can't land within float32 rounding of a frame. The fixed recipes
        # cover a noise floor.
        if rng.random() < 0.4:
            segments.append({"kind": "silence", "samples": samples})
        else:
            segments.append({"kind": "square", "samples": samples,
                             "amp": rng.choice([3000, 8000]), "half": rng.choice([20, 40])})
    return segments


def _maybe(rng, value):
    return value if rng.random() < 0.7 else None


def _activity_rows(rng, lo, hi, count, kinds=("speech",), tracks=("primary",)):
    rows = []
    for _ in range(count):
        start = round(rng.uniform(lo, hi), rng.choice([2, 3, 6]))
        end = round(start + rng.uniform(0.02, 3.0), 3)
        style = rng.random()
        if style < 0.2:
            rows.append([start, end])
            continue
        row = {"start": start, "end": end}
        if rng.random() < 0.7:
            row["confidence"] = round(rng.uniform(0.0, 1.2), 3)
        if rng.random() < 0.5:
            row["track"] = rng.choice(tracks)
        if rng.random() < 0.5:
            row["kind"] = rng.choice(kinds)
        if rng.random() < 0.3:
            row["source"] = rng.choice(["energy", "vad", ""])
        rows.append(row)
    return rows


def _words(rng, lo, hi, count):
    words = []
    for index in range(count):
        start = round(rng.uniform(lo, hi), 3)
        word = {"start": start, "end": round(start + rng.uniform(0.04, 0.6), 3)}
        choice = rng.random()
        if choice < 0.5:
            word["text"] = rng.choice(["好", "我们", "然后", "B", ""])
        elif choice < 0.7:
            word["word"] = "w%d" % index
        prob = rng.random()
        if prob < 0.4:
            word["probability"] = round(rng.uniform(0.2, 1.0), 3)
        elif prob < 0.6:
            word["confidence"] = round(rng.uniform(0.2, 1.0), 3)
        if rng.random() < 0.3:
            word["track"] = rng.choice(["A1", "A2"])
        elif rng.random() < 0.2:
            word["source_track"] = rng.choice([0, 1, 2])
        if rng.random() < 0.1:
            word["required"] = False
        words.append(word)
    return words


def _visuals(rng, lo, hi, count):
    rows = []
    for _ in range(count):
        time = round(rng.uniform(lo, hi), 3)
        if rng.random() < 0.3:
            rows.append(time)
        else:
            row = {"time": time, "confidence": round(rng.uniform(0.2, 1.0), 3)}
            if rng.random() < 0.5:
                row["kind"] = rng.choice(["motion_change", "activity_run_start", "cut"])
            rows.append(row)
    return rows


def _spans(rng, count, lo=0.0, hi=60.0):
    spans = []
    for _ in range(count):
        start = round(rng.uniform(lo, hi), rng.choice([2, 3]))
        spans.append([start, round(start + rng.uniform(0.3, 8.0), 3)])
    return spans


def _call(fn, *args, **kwargs):
    try:
        return {"result": fn(*args, **kwargs)}
    except ValueError as exc:
        return {"error": str(exc)}


def cases():
    rng = random.Random(20261130)
    out = []
    recipes = list(ACTIVITY_RECIPES) + [_activity_recipe(rng) for _ in range(40)]
    for recipe in recipes:
        audio = audio_from(recipe)
        track = rng.choice(["primary", "A2"])
        kind = rng.choice(["speech", "audio_event"])
        case = {"fn": "detect_activity_intervals", "recipe": recipe, "sample_rate": 16000,
                "track": track, "kind": kind}
        case.update(_call(boundary_refiner.detect_activity_intervals, audio, 16000,
                          track=track, kind=kind))
        out.append(case)

    for _ in range(250):
        spans = sorted(_spans(rng, rng.randint(0, 6)))
        if rng.random() < 0.1:
            spans.append([5.0, 4.0])
        activity = _activity_rows(rng, 0.0, 70.0, rng.randint(0, 12),
                                  tracks=("primary", "A1", "A2"))
        words = [[w["start"], w["end"]] for w in _words(rng, 0.0, 70.0, rng.randint(0, 15))]
        duration = rng.choice([None, 80.0, 30.0, round(rng.uniform(40.0, 90.0), 3)])
        search = rng.choice([0.8, 0.3, 1.2])
        preroll = rng.choice([0.04, 0.0, 0.08])
        postroll = rng.choice([0.07, 0.1])
        config = boundary_refiner.WaveformEdgeConfig(
            search_seconds=search, preroll_seconds=preroll, postroll_seconds=postroll)
        case = {"fn": "snap_spans_to_activity_edges", "spans": spans, "activity": activity,
                "words": words, "duration": duration,
                "config": {"search_seconds": search, "preroll_seconds": preroll,
                           "postroll_seconds": postroll}}
        called = _call(boundary_refiner.snap_spans_to_activity_edges, spans, activity,
                       words=words, duration=duration, config=config)
        if "result" in called:
            snapped, changes = called["result"]
            called = {"result": {"spans": snapped, "changes": changes}}
        case.update(called)
        out.append(case)

    for _ in range(250):
        spans = sorted(_spans(rng, rng.randint(1, 5)))
        hi = spans[-1][1] + 2.0
        words = _words(rng, 0.0, hi, rng.randint(0, 20))
        primary = _activity_rows(rng, 0.0, hi, rng.randint(0, 8))
        if rng.random() < 0.5:
            secondary = _activity_rows(rng, 0.0, hi, rng.randint(0, 6),
                                       kinds=("breath", "laughter", "music", "audio_event"),
                                       tracks=("A2", "A3"))
        else:
            secondary = {track: _activity_rows(rng, 0.0, hi, rng.randint(0, 4),
                                               kinds=("laugh", "music"))
                         for track in rng.sample(["A2", "A3", "10", "9"], rng.randint(1, 3))}
        visuals = _visuals(rng, 0.0, hi, rng.randint(0, 8))
        fps = rng.choice([30.0, 25.0, 60.0, 29.97, 23.976])
        duration = rng.choice([None, round(hi + rng.uniform(0.5, 20.0), 3)])
        seed = rng.choice([None, "PR-abc", 12345])
        merge_gap = rng.choice([0.0, 0.0, 0.5])
        config = boundary_refiner.BoundaryConfig(merge_gap=merge_gap)
        semantic = [dict({"start": s[0], "end": s[1]}, confidence=round(rng.uniform(0.3, 1.0), 2))
                    if rng.random() < 0.3 else s for s in spans]
        case = {"fn": "refine_spans", "spans": semantic, "words": words,
                "primary": primary, "secondary": secondary, "visuals": visuals,
                "fps": fps, "duration": duration, "task_seed": seed, "merge_gap": merge_gap}
        case.update(_call(boundary_refiner.refine_spans, semantic, words=words,
                          primary_activity=primary, secondary_activity=secondary,
                          visual_boundaries=visuals, fps=fps, duration=duration,
                          task_seed=seed, config=config))
        out.append(case)
    return out
