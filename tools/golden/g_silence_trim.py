# -*- coding: utf-8 -*-
"""Reference outputs of silence_trim.py.

The audio is described by a recipe both sides can rebuild sample for sample:
int16 segments of silence, square waves or LCG noise, divided by 32768 as the
production decoder does.  Levels stay far from the -45 dB threshold so the
float32 rounding numpy uses can't flip a frame.
"""
from __future__ import annotations

import random

import numpy as np

import silence_trim

NAME = "silence_trim"
FRAME = 320  # samples per 20 ms frame at 16 kHz


def audio_from(recipe):
    parts = []
    for seg in recipe:
        n = int(seg["samples"])
        kind = seg["kind"]
        amp = int(seg.get("amp", 0))
        if kind == "silence" or amp == 0:
            parts.append(np.zeros(n, dtype=np.int16))
        elif kind == "square":
            half = int(seg["half"])
            index = np.arange(n)
            parts.append(np.where((index // half) % 2 == 0, amp, -amp).astype(np.int16))
        elif kind == "noise":
            state = int(seg["seed"])
            values = np.empty(n, dtype=np.int16)
            span = 2 * amp + 1
            for i in range(n):
                state = (state * 1103515245 + 12345) % 2147483648
                values[i] = state % span - amp
            parts.append(values)
        else:
            raise ValueError(kind)
    pcm = np.concatenate(parts) if parts else np.zeros(0, dtype=np.int16)
    return pcm.astype(np.float32) / 32768.0


def _segment(rng, aligned=True):
    frames = rng.choice([1, 2, 5, 10, 30, 60, 61, 70, 100, 150])
    samples = frames * FRAME if aligned else frames * FRAME + rng.randint(-150, 150)
    samples = max(1, samples)
    kind = rng.choice(["silence", "silence", "square", "square", "quiet_noise", "loud_noise"])
    if kind == "silence":
        return {"kind": "silence", "samples": samples}
    if kind == "square":
        return {"kind": "square", "samples": samples, "amp": rng.choice([2000, 3000, 8000]),
                "half": rng.choice([20, 40, 80])}
    if not aligned:
        return {"kind": "square", "samples": samples, "amp": 2000, "half": 40}
    amp = 40 if kind == "quiet_noise" else 4000
    return {"kind": "noise", "samples": samples, "amp": amp, "seed": rng.randint(1, 10 ** 6)}


FIXED_RECIPES = [
    [],
    [{"kind": "silence", "samples": 16000}],
    [{"kind": "silence", "samples": 32000},
     {"kind": "square", "samples": 16000, "amp": 3000, "half": 40},
     {"kind": "silence", "samples": 800},
     {"kind": "square", "samples": 8000, "amp": 3000, "half": 40},
     {"kind": "silence", "samples": 48000},
     {"kind": "noise", "samples": 32000, "amp": 40, "seed": 7},
     {"kind": "square", "samples": 16000, "amp": 8000, "half": 20},
     {"kind": "silence", "samples": 20800}],
    [{"kind": "square", "samples": 15990, "amp": 2000, "half": 40},
     {"kind": "silence", "samples": 40010},
     {"kind": "square", "samples": 3203, "amp": 2000, "half": 40}],
]


def _words(rng, duration):
    words = []
    for _ in range(rng.randint(0, 6)):
        start = round(rng.uniform(-1.0, duration + 1.0), 3)
        words.append({"start": start, "end": round(start + rng.uniform(0.05, 0.8), 3)})
    return words


def _intervals(rng, count, hi=60.0):
    out = []
    for _ in range(count):
        start = round(rng.uniform(0.0, hi), rng.choice([1, 2, 3]))
        out.append([start, round(start + rng.choice([-0.5, 0.0, 0.3, 1.0, 1.2, 4.0,
                                                    rng.uniform(0.0, 15.0)]), 3)])
    return out


def cases():
    rng = random.Random(20261130)
    out = []
    recipes = list(FIXED_RECIPES)
    for _ in range(40):
        aligned = rng.random() < 0.75
        recipes.append([_segment(rng, aligned) for _ in range(rng.randint(1, 9))])
    for recipe in recipes:
        audio = audio_from(recipe)
        duration = audio.size / 16000.0
        env, _win = silence_trim._env(audio)
        words = _words(rng, duration)
        min_silence = rng.choice([silence_trim.MIN_SILENCE, 0.5, 2.0])
        out.append({"fn": "find_silence", "recipe": recipe, "words": words,
                    "min_silence": min_silence, "env": env.tolist(),
                    "result": silence_trim.find_silence(
                        audio, words=words, min_silence=min_silence)})
        spans = sorted(_intervals(rng, rng.randint(0, 5), hi=max(duration, 1.0)))
        pad = rng.choice([silence_trim.EDGE_PAD, 0.0, 0.5])
        new_spans, silences = silence_trim.trim(
            None, None, spans, 0, words=words, min_silence=min_silence,
            pad=pad, audio=audio)
        out.append({"fn": "trim", "recipe": recipe, "spans": spans, "words": words,
                    "min_silence": min_silence, "pad": pad,
                    "result": {"spans": new_spans, "silences": silences}})
    for _ in range(300):
        spans = sorted(_intervals(rng, rng.randint(0, 6)))
        silences = _intervals(rng, rng.randint(0, 6))
        pad = rng.choice([0.2, 0.25, 0.0, 0.6])
        min_remain = rng.choice([0.5, 0.0, 1.0])
        out.append({"fn": "apply", "spans": spans, "silences": silences, "pad": pad,
                    "min_remain": min_remain,
                    "result": silence_trim.apply(spans, silences, pad=pad,
                                                 min_remain=min_remain)})
    for _ in range(300):
        segments = _intervals(rng, rng.randint(0, 10))
        bridge = rng.choice([0.35, 0.0, 1.0])
        out.append({"fn": "speech_intervals", "segments": segments, "bridge": bridge,
                    "result": silence_trim._speech_intervals(segments, bridge=bridge)})
        spans = sorted(_intervals(rng, rng.randint(0, 5)))
        min_gap = rng.choice([4.0, 1.8, 2.5, 6.0, 0.2])
        out.append({"fn": "find_no_dialogue", "spans": spans, "segments": segments,
                    "min_gap": min_gap,
                    "result": silence_trim.find_no_dialogue(spans, segments,
                                                            min_gap=min_gap)})
        pad = rng.choice([silence_trim.NO_DIALOGUE_PAD, 0.0])
        new_spans, gaps = silence_trim.trim_no_dialogue(spans, segments,
                                                       min_gap=min_gap, pad=pad)
        out.append({"fn": "trim_no_dialogue", "spans": spans, "segments": segments,
                    "min_gap": min_gap, "pad": pad,
                    "result": {"spans": new_spans, "gaps": gaps}})
    return out
