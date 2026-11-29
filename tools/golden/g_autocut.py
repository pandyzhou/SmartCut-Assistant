# -*- coding: utf-8 -*-
"""Reference outputs of autocut.py's span arithmetic and sequence timeline."""
from __future__ import annotations

import random

import autocut

NAME = "autocut"


def _spans(rng, count, lo=0.0, hi=120.0, digits=(0, 1, 2, 3, 6)):
    out = []
    for _ in range(count):
        start = round(rng.uniform(lo, hi), rng.choice(digits))
        length = rng.choice([-0.3, 0.0, 0.02, 0.05, 0.29, 0.3, 0.31, 0.5,
                             round(rng.uniform(0.1, 20.0), 3)])
        out.append([start, start + length])
    return out


def _pieces(rng):
    pieces = []
    t = round(rng.uniform(0.0, 50.0), 3)
    for _ in range(rng.randint(0, 8)):
        kind = rng.choice(["trim", "trim", "trim", "bridge", "audio_bridge", "chapter"])
        if kind == "chapter":
            pieces.append(["chapter", rng.choice([0.0, 1.5, 2.0, -1.0])])
            continue
        length = round(rng.uniform(0.1, 30.0), 3)
        if kind == "trim":
            pieces.append(["trim", t, round(t + length, 3)])
        else:
            fade = round(rng.uniform(0.05, 0.6), 3)
            left = [round(t + length - fade, 3), round(t + length, 3)]
            right_start = round(t + length + rng.uniform(0.5, 5.0), 3)
            right = [right_start, round(right_start + fade * rng.choice([1.0, 0.8, 1.2]), 3)]
            pieces.append([kind, left, right])
        t = round(t + length + rng.uniform(0.0, 6.0), 3)
    return pieces


def _seam_pieces(rng):
    pieces = []
    t = 0.0
    for _ in range(rng.randint(0, 7)):
        length = round(rng.uniform(0.2, 20.0), 3)
        if rng.random() < 0.35:
            fade = round(rng.uniform(0.05, 0.5), 3)
            pieces.append(["bridge", [t, round(t + fade, 3)],
                           [round(t + 2.0, 3), round(t + 2.0 + fade * 0.9, 3)]])
        else:
            pieces.append(["trim", t, round(t + length, 3)])
        t = round(t + length + 1.0, 3)
    return pieces


def _as_tuples(pieces):
    out = []
    for piece in pieces:
        if piece[0] in ("bridge", "audio_bridge"):
            out.append((piece[0], tuple(piece[1]), tuple(piece[2])))
        else:
            out.append(tuple(piece))
    return out


def cases():
    rng = random.Random(20261130)
    out = []
    for _ in range(200):
        spans = _spans(rng, rng.randint(0, 10))
        gap = rng.choice([0.05, 0.0, 0.5])
        out.append({"fn": "_merge", "spans": spans, "gap": gap,
                    "result": autocut._merge([tuple(s) for s in spans], gap=gap)})
    for _ in range(200):
        segments = sorted(_spans(rng, rng.randint(0, 6)))
        remove = _spans(rng, rng.randint(0, 6))
        out.append({"fn": "subtract", "segments": segments, "remove": remove,
                    "result": autocut.subtract(segments, remove)})
        keep = _spans(rng, rng.randint(0, 5))
        out.append({"fn": "intersect", "segments": segments, "keep": keep,
                    "result": autocut.intersect(segments, keep)})
    for _ in range(200):
        cuts = _spans(rng, rng.randint(0, 8), lo=-5.0, hi=130.0)
        duration = rng.choice([0.0, 30.0, 60.0, 125.5, round(rng.uniform(1.0, 200.0), 3)])
        out.append({"fn": "keep_segments", "cuts": cuts, "duration": duration,
                    "result": autocut.keep_segments([tuple(c) for c in cuts], duration)})
    for _ in range(150):
        pieces = _seam_pieces(rng)
        out.append({"fn": "seam_out_times", "pieces": pieces,
                    "result": autocut.seam_out_times(_as_tuples(pieces))})
    track_choices = [None, [], [0], [1], [0, 2], [3, 1]]
    for _ in range(250):
        pieces = _pieces(rng)
        tracks = rng.choice(track_choices)
        fixed = rng.choice([None, [], [0], [1, 2]])
        free = rng.choice([None, [], [2], [0, 3]])
        offsets = rng.choice([None, [], [round(rng.uniform(0, 100), 3) for _ in pieces]])
        result = autocut.build_sequence_timeline(
            _as_tuples(pieces), tracks=tracks, fixed_tracks=fixed,
            free_tracks=free, piece_offsets=offsets)
        out.append({"fn": "build_sequence_timeline", "pieces": pieces,
                    "tracks": tracks, "fixed_tracks": fixed, "free_tracks": free,
                    "piece_offsets": offsets, "result": result})
    return out
