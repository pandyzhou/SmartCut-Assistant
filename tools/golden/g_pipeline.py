# -*- coding: utf-8 -*-
"""Reference outputs of the deterministic editing chain on real media.

The C# rule pipeline replaces only the editor (keep every spoken stretch, drop long
transcript-free gaps); every later step is the Python workflow's own code.  Here the
real ``_WorkflowRun`` methods run on a golden recording (g_media's obs.mkv) with a
synthetic transcript, so the C# steps can be compared on exactly the same input.
Also the editing configuration (autocut.load_conf + edit_modes) the stages receive.
"""
from __future__ import annotations

import copy
import json
import os
import random
import tempfile

import autocut
import autopilot
import cut_strength
import edit_modes
import edit_plan
import silence_trim
from unittest import mock

import g_seam


class _SeamServer:
    """proofread.Server stand-in for the seam picker: scripted answers, no model."""

    def __init__(self, *args, **kwargs):
        pass

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False

    def chat(self, system, user, max_tokens=600, timeout=300):
        return g_seam.scripted_answer(user)

NAME = "pipeline"

TEXTS = ["我们先把这一关的机器做好", "好的", "然后去拿金块", "这里要小心",
         "最后一组金块给他全部处理完", "完美", "再来", "看这个", "结束了今天就到这里"]

SEGMENTS = [(2.0, 5.2), (6.05, 7.15), (20.0, 25.2), (26.1, 27.0), (40.0, 49.2),
            (52.3, 53.1), (60.0, 61.2), (62.0, 63.2), (64.0, 69.2)]


def _index(speech_track):
    rng = random.Random(7)
    segments, evidence = [], []
    for number, ((start, end), text) in enumerate(zip(SEGMENTS, TEXTS), 1):
        step = (end - start) / len(text)
        words = []
        for i, char in enumerate(text):
            a = round(start + i * step, 3)
            b = round(a + step * 0.8, 3)
            words.append({"text": char, "start": a, "end": b,
                          "probability": round(rng.uniform(0.4, 0.99), 3)})
        segments.append([start, end, text])
        evidence.append({"segment_id": "s%06d" % number, "start": start, "end": end,
                         "text": text, "words": words,
                         "source_audio_tracks": [speech_track]})
    times = [round(0.5 * i, 3) for i in range(150)]
    diffs = [round(rng.uniform(0.0, 0.2), 4) for _ in times]
    runs = [[float(2 * k), round(2 * k + 1.2, 3)] for k in range(0, 37, 3)]
    return {
        "schema": {"name": "smartcut.material-index", "version": 2},
        "source": "obs.mkv", "duration": 75.0, "duration_exact": 74.995,
        "fps": 30.0, "width": 320, "height": 180,
        "audio_streams": [{"index": i + 1, "ordinal": i, "codec": "aac",
                           "channels": 2, "sample_rate": 48000,
                           "label": "音轨 %d" % (i + 1)} for i in range(4)],
        "audio_stream_used": speech_track,
        "segments": segments, "segment_evidence": evidence,
        "analysis": {"times": times, "diffs": diffs, "runs": runs},
        "asr_requested": True, "has_speech": True,
    }


def _runtime(media, tracks, keep_ratio, seam=False):
    run = object.__new__(autopilot._WorkflowRun)
    run.src = os.path.abspath(media)
    run.tracks = tracks
    run.keep_ratio = keep_ratio
    run.director_conf = {"seam_pick_enabled": bool(seam)}
    run.should_cancel = lambda: False
    run._audio_cache = None
    run._audio_cache_tracks = ()
    run._long_term_store = None
    run._director_issue_ledger = None
    run._sink = lambda _message: None
    return run


def _conf_cases():
    out = [{"fn": "default_conf", "conf": autocut.DEFAULT_CONF}]
    for mode in ("gameplay", "general", "游戏", " GENERAL ", "unknown", None, "通用视频"):
        conf = edit_modes.apply_to_conf(copy.deepcopy(autocut.load_conf()), mode)
        conf.setdefault("render", {})["scale"] = (
            conf.get("render", {}).get("scale") or "1920:-2")
        out.append({"fn": "editor_conf", "mode": mode,
                    "normalized": edit_modes.normalize(mode),
                    "label": edit_modes.label(mode), "conf": conf,
                    "fingerprint": edit_plan.config_fingerprint(conf)})
    files = [
        {"render": {"crf": 18, "scale": "1280:-2"}, "extra": [1, 2]},
        {"blank": 5, "select": {"enabled": True}},
        [1, 2, 3],
        "not json",
    ]
    with tempfile.TemporaryDirectory() as folder:
        for number, content in enumerate(files):
            path = os.path.join(folder, "autocut_%d.json" % number)
            with open(path, "w", encoding="utf-8") as handle:
                if content == "not json":
                    handle.write("{broken")
                else:
                    json.dump(content, handle, ensure_ascii=False)
            with open(path, encoding="utf-8") as handle:
                text = handle.read()
            out.append({"fn": "load_conf", "text": text,
                        "result": autocut.load_conf(path)})
    return out


def cases():
    out = _conf_cases()
    media = os.path.join(os.environ.get("SMARTCUT_GOLDEN_OUT") or "", "media", "obs.mkv")
    if not os.path.isfile(media):
        return out
    number = 0
    runs = [(speech_track, keep_ratio, tracks, False)
            for speech_track in (3, 2) for keep_ratio in (0.75, 0.35, 1.0)
            for tracks in (None, [speech_track], [0, speech_track])]
    runs += [(3, 0.75, None, True), (3, 0.35, None, True), (2, 0.75, [0, 2], True)]
    for speech_track, keep_ratio, tracks, seam in runs:
                data = _index(speech_track)
                number += 1
                run = _runtime(media, tracks, keep_ratio, seam)
                try:
                    gap = cut_strength.no_dialogue_gap_seconds(keep_ratio)
                    editor, _gaps = silence_trim.trim_no_dialogue(
                        [(0.0, float(data["duration"]))], data["segments"], min_gap=gap)
                    seed = "seed-%02d" % number
                    refined, details, summary = run.refine_boundaries(data, editor, seed)
                    logs = []
                    import llm_config
                    import proofread
                    with mock.patch.object(proofread, "Server", _SeamServer), \
                            mock.patch.object(llm_config, "pick", lambda *a, **k: "stand-in.gguf"):
                        final, cut_final = run.finalize_cut_points(data, refined, logs, media)
                finally:
                    run.close()
                out.append({
                    "fn": "chain", "seam": seam, "speech_track": speech_track, "keep_ratio": keep_ratio,
                    "tracks": tracks, "seed": seed, "index": data,
                    "selected": run.selected_tracks(data),
                    "editor": [list(map(float, span)) for span in editor],
                    "refined": [list(map(float, span)) for span in refined],
                    "summary": summary,
                    "final": [list(map(float, span)) for span in final],
                    "cut_final": cut_final, "logs": logs,
                })
    return out
