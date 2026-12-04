# -*- coding: utf-8 -*-
"""Golden cases for the audio director's relisten-and-repair loop.

autopilot._WorkflowRun.direct_audio_rework (with audio_review, the edge anchors, the issue
ledger, report settling and boundary repair) runs on a stand-in run object whose audio cache
serves two synthetic PCM tracks: the speech track is loud under the transcript's words and
quiet between them, the other track is game noise. Cuts are placed into words on purpose.
Everything the loop logs, returns and saves is recorded.
"""
from __future__ import annotations

import json
import math
import os
import random
import shutil
import tempfile
from unittest import mock

import numpy as np

import llm_gateway
from autopilot import _WorkflowRun as Run

from g_transitions import make_pcm

NAME = "director_loop"
RATE = 16000


class _Cache:
    sample_rate = RATE

    def __init__(self, tracks):
        self.tracks = tracks

    def review_samples(self, track, start, end):
        pcm = self.tracks[int(track)]
        duration = round(len(pcm) / float(RATE), 9)
        start = max(0.0, float(start))
        end = min(duration, float(end))
        if end <= start:
            return np.zeros(0, dtype=np.float32)
        first = max(0, int(math.floor(start * RATE)))
        last = min(len(pcm), int(math.ceil(end * RATE)))
        return pcm[first:last]


def _index(rng, duration):
    segments, evidence = [], []
    t = rng.uniform(0.3, 1.5)
    k = 0
    while t < duration - 2.0:
        words = []
        w = t
        for _ in range(rng.randint(2, 7)):
            length = rng.uniform(0.12, 0.45)
            if w + length > duration - 0.5:
                break
            words.append({"start": round(w, 3), "end": round(w + length, 3), "text": "字",
                          "probability": round(rng.uniform(0.4, 1.0), 3)})
            w += length + rng.choice([0.0, 0.03, 0.08])
        if not words:
            break
        segments.append([words[0]["start"], words[-1]["end"], "这是第%d句话" % k])
        evidence.append({"segment_id": "s%04d" % k, "start": words[0]["start"], "end": words[-1]["end"],
                         "text": "这是第%d句话" % k, "words": words, "source_audio_tracks": [0]})
        k += 1
        t = words[-1]["end"] + rng.uniform(0.4, 3.0)
    return {"duration": duration, "fps": 30.0, "segments": segments, "segment_evidence": evidence,
            "audio_streams": [{"ordinal": 0}, {"ordinal": 1}], "audio_stream_used": 0}


def _speech_pcm(rng, data, seed):
    duration = data["duration"]
    total = int(duration * RATE)
    loud = np.zeros(total, dtype=bool)
    for segment in data["segment_evidence"]:
        for word in segment["words"]:
            loud[int(word["start"] * RATE):int(word["end"] * RATE)] = True
    blocks, i = [], 0
    while i < total:
        j = i
        while j < total and loud[j] == loud[i]:
            j += 1
        blocks.append([j - i, rng.choice([48, 64]) if loud[i] else 1, 3 if loud[i] else 0])
        i = j
    return np.asarray(make_pcm(seed, blocks), dtype=np.float32) / 32768.0, blocks


def _game_pcm(rng, duration, seed):
    blocks, total = [], 0
    while total < int(duration * RATE):
        count = min(rng.randint(2000, 20000), int(duration * RATE) - total)
        blocks.append([count, rng.choice([1, 4, 20, 64]), rng.choice([0, 3, 15])])
        total += count
    return np.asarray(make_pcm(seed, blocks), dtype=np.float32) / 32768.0, blocks


def _spans(rng, data):
    spans = []
    for segment in data["segment_evidence"]:
        if rng.random() < 0.3:
            continue
        words = segment["words"]
        start, end = words[0]["start"] - 0.15, words[-1]["end"] + 0.2
        if rng.random() < 0.35:
            start = words[0]["start"] + (words[0]["end"] - words[0]["start"]) * 0.5   # cut into the first word
        if rng.random() < 0.35:
            end = words[-1]["start"] + (words[-1]["end"] - words[-1]["start"]) * 0.4  # cut into the last word
        start, end = round(max(0.0, start), 3), round(end, 3)
        if spans and start <= spans[-1][1] + 0.05:
            spans[-1] = (spans[-1][0], max(spans[-1][1], end))
        elif end > start:
            spans.append((start, end))
    return spans


def _run(folder, tracks, data, conf, logs):
    run = object.__new__(Run)
    run.idx = folder
    run.task_id = "TASK-LOOP"
    run.src = os.path.join(folder, "src.mkv")
    run.tracks = tracks
    run.mode = "gameplay"
    run.director_conf = conf
    run.should_cancel = lambda: False
    run._sink = logs.append
    run._progress_sink = None
    run.memory = None
    run._director_issue_ledger = None
    run._director_issue_orders = {}
    run._director_audio_review_cache = {}
    run._director_audio_attempts = {}
    run._director_audio_rounds = 0
    run._director_audio_lineage = []
    run._director_audio_anchor_serial = 0
    run._director_review_spans = []
    run._learning_guidance = {"audio_guard_sec": conf.get("guard", 0.0), "roles": {"boundary": ["mem1"]}}
    run._applied_memory_ids = set()
    run._audio_cache = None
    run._audio_cache_tracks = ()
    return run


def cases():
    rng = random.Random(121)
    out = []
    for case in range(6):
        duration = rng.choice([14.0, 22.0, 30.0])
        data = _index(rng, duration)
        seed = rng.randint(1, 2 ** 31)
        speech, speech_blocks = _speech_pcm(rng, data, seed)
        game, game_blocks = _game_pcm(rng, duration, seed + 3)
        pcm = {0: speech, 1: game}
        spans = _spans(rng, data) or [(1.0, 3.0)]
        tracks = [None, [0], [0, 1], [1]][case % 4]
        conf = {"audio_review_enabled": True, "director_audio_rework_rounds": rng.choice([12, 2]),
                "director_max_review_windows": rng.choice([28, 3]), "guard": rng.choice([0.0, 0.0, 0.06])}
        logs = []
        folder = tempfile.mkdtemp(prefix="golden_loop_")
        try:
            run = _run(folder, tracks, data, conf, logs)
            words = Run.words(data)
            cache = _Cache(pcm)    # one object, as ensure_audio_cache keeps it (review cache keys use its id)
            with mock.patch.object(llm_gateway, "api_enabled", return_value=False), \
                    mock.patch.object(run, "ensure_audio_cache", lambda _data: cache, create=True):
                first = run.direct_audio_rework(data, spans, words)
                second = run.direct_audio_rework(data, first[0], words, progress_total=first[6],
                                                 round_offset=first[4])
            path = os.path.join(folder, "director_issues", "TASK-LOOP.json")
            with open(path, encoding="utf-8") as handle:
                saved = json.load(handle)
        finally:
            shutil.rmtree(folder, ignore_errors=True)

        def pack(result):
            spans_, windows, reports, error, rounds, modifications, total = result
            return {"spans": [list(s) for s in spans_], "windows": windows, "reports": reports,
                    "error": error, "rounds": rounds, "modifications": modifications, "progress_total": total}

        out.append({"fn": "loop", "seed": seed, "speech_blocks": speech_blocks, "game_blocks": game_blocks, "data": data, "spans": [list(s) for s in spans],
                    "tracks": tracks, "conf": conf, "first": pack(first), "second": pack(second),
                    "logs": logs, "attempts": run._director_audio_attempts,
                    "lineage": [{"span": list(row["span"]), "anchors": row["anchors"]} for row in run._director_audio_lineage],
                    "serial": run._director_audio_anchor_serial, "applied_memory": sorted(run._applied_memory_ids),
                    "saved": saved})
    return out
