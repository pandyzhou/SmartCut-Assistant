# -*- coding: utf-8 -*-
"""Reference outputs of index.py's audio analysis.

The audio comes from integer-only recipes (silence, square waves, LCG noise and
on/off bursts of them), so the C# side rebuilds exactly the same int16 samples.
Covered: audio_energy, _otsu_threshold, speech_runs, _fold_db, peak_score,
normalize_for_asr, and through a stand-in audio cache, probe_tracks' track kinds
and pick_audio_stream's choice with its status lines.
"""
from __future__ import annotations

import random

import numpy as np

import index

NAME = "audio"
RATE = 16000


def build(recipe):
    out = []
    for part in recipe:
        n, kind, amp = part["samples"], part["kind"], part.get("amp", 0)
        if kind == "silence":
            out.extend([0] * n)
        elif kind == "square":
            half = max(1, part["period"] // 2)
            out.extend(amp if (i // half) % 2 == 0 else -amp for i in range(n))
        elif kind == "noise":
            x = part["seed"]
            for _ in range(n):
                x = (1103515245 * x + 12345) & 0xFFFFFFFF
                out.append((((x >> 16) & 0xFFFF) - 32768) * amp // 32768)
        elif kind == "burst":
            on, off, half = part["on"], part["off"], max(1, part["period"] // 2)
            for i in range(n):
                phase = i % (on + off)
                out.append((amp if (phase // half) % 2 == 0 else -amp) if phase < on else 0)
    return np.array(out, dtype=np.int16).astype(np.float32) / 32768.0


def _part(rng, kind, seconds):
    n = int(seconds * RATE)
    if kind == "silence":
        return {"kind": "silence", "samples": n}
    if kind == "square":
        return {"kind": "square", "samples": n, "amp": rng.choice([30, 300, 3000, 12000]),
                "period": rng.choice([40, 80, 160, 320])}
    if kind == "noise":
        return {"kind": "noise", "samples": n, "amp": rng.choice([3, 30, 300, 3000, 20000]),
                "seed": rng.randrange(1, 2 ** 31)}
    return {"kind": "burst", "samples": n, "amp": rng.choice([1500, 6000, 15000]),
            "period": rng.choice([60, 100, 200]), "on": int(rng.choice([0.4, 0.9, 1.5, 3.0]) * RATE),
            "off": int(rng.choice([0.3, 0.7, 1.2, 2.5]) * RATE)}


def _recipe(rng):
    style = rng.random()
    if style < 0.4:  # talking over a noise floor
        floor = rng.choice([0, 3, 30])
        parts = []
        for _ in range(rng.randint(2, 8)):
            parts.append(_part(rng, "burst", rng.uniform(1.0, 8.0)))
            gap = _part(rng, "noise", rng.uniform(0.2, 3.0)) if floor else _part(rng, "silence", rng.uniform(0.2, 3.0))
            if floor:
                gap["amp"] = floor
            parts.append(gap)
        return parts
    if style < 0.55:  # constant sound (music, game)
        return [_part(rng, rng.choice(["square", "noise"]), rng.uniform(3.0, 30.0))]
    if style < 0.65:  # almost empty
        return [_part(rng, "silence", rng.uniform(0.5, 25.0))] + ([_part(rng, "burst", 0.6)] if rng.random() < 0.5 else [])
    return [_part(rng, rng.choice(["silence", "square", "noise", "burst"]), rng.uniform(0.1, 6.0))
            for _ in range(rng.randint(1, 6))]


class _Cache:
    """Just enough of AudioEvidenceCache for probe_tracks and pick_audio_stream."""

    def __init__(self, tracks):
        self.tracks = tracks

    def entry(self, track):
        return {"duration": len(self.tracks[track]) / RATE}

    def review_samples(self, track, start, end):
        audio = self.tracks[track]
        return audio[int(start * RATE):int(end * RATE)]


def _signal_case(rng):
    recipe = _recipe(rng)
    audio = build(recipe)
    rms, hop = index.audio_energy(audio)
    db = (20 * np.log10(np.maximum(rms, 1e-6)) if rms.size else np.zeros(0, dtype=np.float32))
    spans = [(round(rng.uniform(0, 30), 2), round(rng.uniform(0, 40), 2)) for _ in range(3)]
    levelled = index.normalize_for_asr(audio)
    return {
        "fn": "signal", "recipe": recipe,
        "rms": [float(v) for v in rms], "hop": hop,
        "otsu": index._otsu_threshold(np.maximum(db, -100.0)) if db.size else None,
        "runs": [list(r) for r in index.speech_runs(rms, hop)],
        "fold": index._fold_db(db, hop),
        "peaks": [[a, b, index.peak_score(db, a, b, hop)] for a, b in spans],
        "levelled": {"n": int(levelled.size), "head": [float(v) for v in levelled[:8]],
                     "peak": float(np.abs(levelled).max()) if levelled.size else 0.0,
                     "energy": float(np.square(levelled.astype(np.float64)).sum())},
    }


def _tracks_case(rng):
    recipes = {k: _recipe(rng) for k in range(rng.randint(1, 4))}
    tracks = {k: build(recipe) for k, recipe in recipes.items()}
    cache = _Cache(tracks)
    streams = [{"ordinal": k, "label": "音轨 %d · aac 立体声 48kHz" % (k + 1)} for k in tracks]
    messages = []
    kinds = index.probe_tracks("x.mp4", list(tracks), max_seconds=180, audio_cache=cache)
    picked = index.pick_audio_stream("x.mp4", streams, audio_cache=cache, on_status=messages.append)
    return {"fn": "tracks", "recipes": {str(k): recipe for k, recipe in recipes.items()},
            "kinds": {str(k): v for k, v in kinds.items()}, "picked": picked, "messages": messages}


def cases():
    rng = random.Random(20261203)
    out = [_signal_case(rng) for _ in range(160)]
    out += [_tracks_case(rng) for _ in range(60)]
    return out
