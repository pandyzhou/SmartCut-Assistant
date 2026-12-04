# -*- coding: utf-8 -*-
"""Golden cases for transitions and the segmented renderer.

autocut's seam judge (picture histogram distance, shot-cut distance, speech nearby), the
transition stage of autopilot (director directives and the word guard), the shot boundaries
of frames.py, the render seam prechecks (sound glue, chapter cards, seam tone alignment)
read from a synthetic PCM track, the render pieces render() lays out, and the per-piece
FFmpeg commands of the compatibility renderer that crossfades need.

Frames are tiny random BGR images (base64), the PCM is an integer noise generator the C#
test repeats exactly, so no media file is needed.
"""
from __future__ import annotations

import base64
import copy
import json
import os
import random
import shutil
import types
from unittest import mock

import numpy as np

import autocut
import frames as frames_mod
from autopilot import _WorkflowRun as Run

NAME = "transitions"

FF = "C:\\SmartCut\\bin\\ffmpeg.exe"
SRC = "D:\\录像\\素材 01.mkv"
OUT = "D:\\导出\\p00001.mp4"


# ---------------------------------------------------------------- images

def _image(rng, kind, h=12, w=16):
    if kind == "noise":
        return rng.integers(0, 256, size=(h, w, 3), dtype=np.uint8)
    if kind == "flat":
        colour = rng.integers(0, 256, size=3)
        img = np.empty((h, w, 3), dtype=np.uint8)
        img[:, :] = colour
        return img
    if kind == "gradient":
        base = rng.integers(0, 256, size=3).astype(np.int64)
        step = rng.integers(-12, 13, size=3).astype(np.int64)
        yy, xx = np.mgrid[0:h, 0:w]
        img = base[None, None, :] + (xx + yy)[:, :, None] * step[None, None, :]
        return np.clip(img, 0, 255).astype(np.uint8)
    if kind == "grey":
        level = rng.integers(0, 256, size=(h, w, 1), dtype=np.uint8)
        return np.repeat(level, 3, axis=2)
    raise ValueError(kind)


def _jitter(rng, img, amount):
    noise = rng.integers(-amount, amount + 1, size=img.shape)
    return np.clip(img.astype(np.int64) + noise, 0, 255).astype(np.uint8)


def _b64(img):
    return base64.b64encode(np.ascontiguousarray(img).tobytes()).decode("ascii")


def _pool(rng, count):
    pool = []
    kinds = ["noise", "flat", "gradient", "grey"]
    while len(pool) < count:
        img = _image(rng, rng.choice(kinds))
        pool.append(img)
        if len(pool) < count:
            pool.append(_jitter(rng, img, int(rng.integers(0, 40))))
    return pool


def _hist_cases():
    rng = np.random.default_rng(7)
    out = []
    pool = _pool(rng, 40)
    pairs = [(i, i + 1) for i in range(0, 40, 2)]
    pairs += [(int(rng.integers(0, 40)), int(rng.integers(0, 40))) for _ in range(20)]
    pairs += [(3, 3), (0, 0)]
    for a, b in pairs:
        out.append({"fn": "hist_distance", "h": 12, "w": 16, "a": _b64(pool[a]), "b": _b64(pool[b]),
                    "result": float(autocut._hist_distance(pool[a], pool[b]))})
    out.append({"fn": "hist_distance", "h": 12, "w": 16, "a": None, "b": _b64(pool[1]),
                "result": float(autocut._hist_distance(None, pool[1]))})
    return out


# ---------------------------------------------------------------- shots

def _shot_cases():
    import cv2
    rng = np.random.default_rng(11)
    out = []
    for case in range(6):
        scenes = [_image(rng, rng.choice(["noise", "flat", "gradient", "grey"]), 6, 8)
                  for _ in range(int(rng.integers(2, 6)))]
        sequence, scene = [], 0
        for _ in range(int(rng.integers(12, 40))):
            if rng.random() < 0.15:
                scene = int(rng.integers(0, len(scenes)))
            sequence.append(_jitter(rng, scenes[scene], int(rng.integers(0, 30))))
        hists = []
        for img in sequence:
            h = cv2.calcHist([img], [0, 1, 2], None, [8, 8, 8], [0, 256] * 3)
            h = h / (h.sum() + 1e-9)
            hists.append(h.ravel())
        fps = 2.0
        times = np.arange(len(hists), dtype=float) / float(fps)
        thr = [0.45, 0.45, 0.3, 0.6, 0.45, 0.2][case]
        cuts = frames_mod.shot_boundaries(times, np.array(hists), fps=fps, thr=thr)
        out.append({"fn": "shot_boundaries", "h": 6, "w": 8, "fps": fps, "thr": thr,
                    "frames": [_b64(img) for img in sequence],
                    "cuts": [float(x) for x in cuts]})
    out.append({"fn": "shot_boundaries", "h": 6, "w": 8, "fps": 2.0, "thr": 0.45,
                "frames": [], "cuts": [float(x) for x in frames_mod.shot_boundaries(
                    np.zeros(0), np.zeros((0, 512)))]})
    return out


# ---------------------------------------------------------------- seams

def _spans(rng, count):
    t = rng.uniform(0.0, 3.0)
    rows = []
    for _ in range(count):
        start = t + rng.choice([0.0, 0.01, rng.uniform(0.05, 0.59), rng.uniform(0.6, 4.0),
                                rng.uniform(4.0, 30.0)])
        end = start + rng.choice([0.08, 0.3, rng.uniform(0.4, 2.0), rng.uniform(2.0, 15.0)])
        rows.append((round(start, rng.choice([2, 3, 6])), round(end, rng.choice([2, 3, 6]))))
        t = rows[-1][1]
    return rows


def _runs(rng, total):
    runs, t = [], rng.uniform(0, 2)
    while t < total:
        length = rng.uniform(0.3, 6.0)
        runs.append([round(t, 3), round(t + length, 3)])
        t += length + rng.uniform(0.5, 9.0)
    return runs


def _transition_confs():
    with open(os.path.join(autocut.CONF_DIR, "autocut.json"), encoding="utf-8") as handle:
        shipped = json.load(handle)["transition"]
    loose = dict(shipped, visual_only="crossfade", corr_threshold=0.7, voice_margin=0.4,
                 audio_gap_max=0.5, vfade_min_hist=0.3)
    bare = {"crossfade": 0.5, "audio_gap_max": 2.0}
    return [("shipped", shipped), ("loose", loose), ("bare", bare)]


class _Frames:
    """Stands in for autocut._grab_frames: each asked time gets a pool image (or none)."""

    def __init__(self, rng, pool):
        self.rng = rng
        self.pool = pool
        self.chosen = {}
        self.last_evidence = {}

    def __call__(self, src, times, width=160, workers=8):
        result = {}
        for t in sorted(set(times)):
            pick = None if self.rng.random() < 0.08 else int(self.rng.integers(0, len(self.pool)))
            self.chosen[t] = pick
            result[t] = None if pick is None else self.pool[pick]
        autocut._grab_frames.last_evidence = {}
        return result

    def rows(self):
        return [[t, pick] for t, pick in sorted(self.chosen.items())]


def _shots_near(rng, spans):
    cuts = sorted(rng.uniform(0, spans[-1][1] + 5) for _ in range(rng.randint(0, 12)))
    for k in range(len(spans) - 1):
        if rng.random() < 0.3:
            middle = (spans[k][1] - 0.10 + spans[k + 1][0] + 0.10) / 2.0
            cuts.append(round(middle + rng.uniform(-0.5, 0.5), 3))
    return sorted(cuts)


def _judge_cases():
    rng = random.Random(21)
    nrng = np.random.default_rng(21)
    pool = _pool(nrng, 24)
    out = [{"fn": "pool", "h": 12, "w": 16, "images": [_b64(img) for img in pool]}]
    for seed in range(12):
        spans = _spans(rng, rng.randint(1, 14))
        runs = _runs(rng, spans[-1][1] + 5)
        shots = _shots_near(rng, spans)
        for conf_name, transition in _transition_confs():
            grab = _Frames(nrng, pool)
            data = {"analysis": {"runs": runs}}
            with mock.patch.object(autocut, "_grab_frames", grab), \
                    mock.patch.object(autocut, "shot_cuts_of", return_value=shots):
                seams = autocut.judge_transitions(spans, SRC, data, {"transition": transition},
                                                  verbose=False)
            for seam in seams:
                seam.pop("frame_cache_evidence", None)
            out.append({"fn": "judge", "conf": transition, "conf_name": conf_name,
                        "spans": [list(s) for s in spans], "runs": runs, "shots": shots,
                        "frames": grab.rows(), "seams": seams})
    return out, pool


def _words(rng, spans):
    evidence = []
    for k, (a, b) in enumerate(spans):
        t = a + rng.uniform(-0.3, 0.2)
        words = []
        while t < b + 0.4:
            length = rng.uniform(0.05, 0.4)
            words.append({"start": round(t, 3), "end": round(t + length, 3), "text": "字"})
            t += length + rng.choice([0.0, 0.02, 0.1, 0.5])
        evidence.append({"segment_id": "seg%03d" % k, "start": a, "end": b, "text": "话",
                         "words": words, "source_audio_tracks": [0]})
    return evidence


def _stage_cases(pool):
    rng = random.Random(33)
    nrng = np.random.default_rng(33)
    out = []
    for seed in range(10):
        spans = _spans(rng, rng.randint(2, 12))
        runs = _runs(rng, spans[-1][1] + 5)
        shots = _shots_near(rng, spans)
        evidence = _words(rng, spans) if seed % 3 else []
        data = {"source": SRC, "analysis": {"runs": runs}, "segment_evidence": evidence,
                "segments": [[e["start"], e["end"], e["text"]] for e in evidence]}
        directives = []
        for _ in range(rng.randint(0, 4)):
            centre = rng.uniform(0, spans[-1][1])
            directives.append({"interval": [round(centre + 1.0, 3), round(centre, 3)],
                               "operation": rng.choice(["vfade", "soften", None])})
        if seed == 4:
            directives.append({"interval": []})
            directives.append({"interval": ["x", 3]})
        transition = dict(_transition_confs()[seed % 2][1])
        if seed % 4 == 3:
            transition["vfade"] = 0
        previous = {"index_dir": "IDX", "spans": [list(s) for s in spans],
                    "conf": {"transition": transition}, "cut_final": {"finalized": True},
                    "director_multimodal_audit": {"transition_directives": directives}}
        logs = []
        fake = types.SimpleNamespace(
            payload=lambda ctx, name, previous=previous: previous,
            require_director_approval=lambda value: None,
            idx="IDX", spans=Run.spans, words=Run.words, log=logs.append,
            done=lambda *args: None, artifact=lambda name: name)
        grab = _Frames(nrng, pool)
        with mock.patch.object(autocut, "load_index", return_value=data), \
                mock.patch.object(autocut, "_grab_frames", grab), \
                mock.patch.object(autocut, "shot_cuts_of", return_value=shots):
            Run.transition(fake, None)
        seams = previous["seams"]
        for seam in seams:
            seam.pop("frame_cache_evidence", None)
        out.append({"fn": "stage", "conf": transition, "spans": [list(s) for s in spans],
                    "data": data, "shots": shots, "directives": directives,
                    "frames": grab.rows(), "seams": seams, "kinds": previous["kinds"],
                    "logs": logs})
    return out


# ---------------------------------------------------------------- PCM prechecks

def make_pcm(seed, blocks):
    """Integer noise: an LCG through a one-pole smoother, scaled per block (C# repeats it)."""
    x = seed & 0xFFFFFFFF
    y = 0
    out = []
    for count, amp, smooth in blocks:
        for _ in range(count):
            x = (1103515245 * x + 12345) & 0xFFFFFFFF
            noise = ((x >> 16) & 0x7FFF) - 16384
            y = (noise + smooth * y) // (smooth + 1)
            out.append(max(-32768, min(32767, (y * amp) // 64)))
    return out


class _Windows:
    PCM = {}

    def __init__(self, source, track, ffmpeg, cancel=None, on_log=print):
        self.pcm = self.PCM[source]

    def __enter__(self):
        return self

    def __exit__(self, *args):
        return False

    def read(self, start, duration):
        start = max(0.0, float(start))
        duration = max(0.0, float(duration))
        if duration <= 0.0:
            return np.zeros(0, dtype=np.float32)
        first = int(round(start * 16000))
        count = int(round(duration * 16000))
        return np.asarray(self.pcm[first:first + count], dtype=np.float32) / 32768.0


def _blocks(rng):
    blocks, total = [], 0
    while total < 16000 * 24:
        count = rng.randint(4000, 24000)
        blocks.append([count, rng.choice([2, 8, 20, 64, 200, 640]), rng.choice([0, 0, 1, 3, 7, 15])])
        total += count
    return blocks


def _precheck_cases():
    rng = random.Random(44)
    out = []
    base = {"render": {"seam_tone_align": True}, "transition": {}}
    confs = [
        ("shipped", {"transition": {"audio_glue": 0.15, "chapter_card": 0.0, "chapter_card_gap": 20.0},
                     "render": {"seam_tone_align": True}}),
        ("cards", {"transition": {"audio_glue": 0.15, "chapter_card": 1.2, "chapter_card_gap": 12.0},
                   "render": {"seam_tone_align": True, "seam_tone_window": 0.4}}),
        ("glue_only", {"transition": {"audio_glue": 0.3}, "render": {"seam_tone_align": False}}),
        ("off", {"transition": {"audio_glue": 0, "chapter_card": 0}, "render": {"seam_tone_align": 0}}),
        ("defaults", base),
    ]
    for seed in range(8):
        blocks = _blocks(rng)
        key = "pcm%d" % seed
        pcm_seed = rng.randint(1, 2 ** 31)
        _Windows.PCM[key] = make_pcm(pcm_seed, blocks)
        total = len(_Windows.PCM[key]) / 16000.0
        spans = []
        t = rng.uniform(0.0, 1.0)
        while True:
            start = t + rng.uniform(0.0, 2.5)
            end = start + rng.choice([0.3, 0.45, 0.6, rng.uniform(0.6, 4.0)])
            if end > total - 0.5:
                break
            spans.append([round(start, 3), round(end, 3)])
            t = end
        seam_map = {k: {"i": k, "kind": rng.choice(["cut", "cut", "cut", "vfade", "crossfade"])}
                    for k in range(len(spans) - 1)}
        data = {"segment_evidence": _words(rng, spans) if seed % 2 == 0 else []}
        for conf_name, conf in confs:
            logs = []
            with mock.patch.object(autocut, "_SeamAudioWindows", _Windows):
                glue, card, tone = autocut._render_seam_prechecks(
                    key, [list(s) for s in spans], seam_map, conf, [rng.choice([0, 1])], FF,
                    data=data, on_log=logs.append)
            out.append({"fn": "precheck", "conf_name": conf_name, "conf": conf,
                        "pcm_seed": pcm_seed, "blocks": blocks, "work": spans,
                        "seams": [seam_map[k] for k in sorted(seam_map)], "data": data,
                        "glue": [[k, v] for k, v in sorted(glue.items())],
                        "card": [[k, v] for k, v in sorted(card.items())],
                        "tone": [[k, list(v)] for k, v in sorted(tone.items())],
                        "logs": logs})
    pcm = make_pcm(12345, [[200, 20, 0], [300, 64, 7], [100, 640, 15]])
    out.append({"fn": "pcm", "seed": 12345, "blocks": [[200, 20, 0], [300, 64, 7], [100, 640, 15]],
                "samples": pcm})
    return out


# ---------------------------------------------------------------- render pieces

class _Stop(Exception):
    pass


def _jsonable(value):
    if isinstance(value, (list, tuple)):
        return [_jsonable(v) for v in value]
    if isinstance(value, dict):
        return {str(k): _jsonable(v) for k, v in value.items()}
    if isinstance(value, (np.floating,)):
        return float(value)
    if isinstance(value, (np.integer,)):
        return int(value)
    return value


def _render_conf():
    conf = copy.deepcopy(autocut.DEFAULT_CONF)
    with open(os.path.join(autocut.CONF_DIR, "autocut.json"), encoding="utf-8") as handle:
        shipped = json.load(handle)
    for key, value in shipped.items():
        if isinstance(value, dict) and isinstance(conf.get(key), dict):
            conf[key].update(value)
        else:
            conf[key] = value
    conf["render"]["scale"] = "1920:-2"
    return conf


def _piece_layouts():
    rng = random.Random(55)
    out = []
    for seed in range(14):
        spans = _spans(rng, rng.randint(1, 12))
        seams = []
        for k in range(len(spans) - 1):
            if rng.random() < 0.85:
                seams.append({"i": k, "kind": rng.choice(["cut", "cut", "vfade", "crossfade", "odd"])})
        glue = {k: rng.choice([0.06, 0.15, 0.3]) for k in range(len(spans) - 1) if rng.random() < 0.25}
        card = {k: rng.choice([0.8, 1.5]) for k in range(len(spans) - 1) if rng.random() < 0.15}
        tone = {k: [rng.choice([0.0, -3.5, 2.0]), rng.choice([0.0, -6.0, -1.2])]
                for k in range(len(spans)) if rng.random() < 0.3}
        conf = _render_conf()
        variant = seed % 4
        if variant == 1:
            conf["transition"].update({"micro_bridge": 0.08, "vfade_audio": 0.04})
        elif variant == 2:
            conf["transition"].update({"crossfade": 1.5, "vfade": 0.4, "chapter_fade_video": 0.5,
                                       "chapter_fade_audio": 0})
        elif variant == 3:
            conf["render"]["single_decode"] = False
        out.append((spans, seams, glue, card, tone, conf))
    return out


def _piece_cases():
    out = []
    for spans, seams, glue, card, tone, conf in _piece_layouts():
        logs = []
        captured = {}
        with mock.patch.object(autocut.indexer, "find_ffmpeg", return_value=FF), \
                mock.patch.object(autocut.indexer, "probe_streams",
                                  return_value={"fps": 60.0, "audio_streams": [{}, {}]}), \
                mock.patch.object(autocut, "_render_seam_prechecks",
                                  return_value=(glue, card, {k: list(v) for k, v in tone.items()})), \
                mock.patch.object(autocut, "build_sequence_timeline", side_effect=_Stop()):
            try:
                autocut.render(SRC, [list(s) for s in spans], seams, OUT, conf,
                               on_log=logs.append, tracks=[0], data={})
            except _Stop as stop:
                tb = stop.__traceback__
                while tb is not None:
                    if tb.tb_frame.f_code.co_name == "render":
                        captured = dict(tb.tb_frame.f_locals)
                    tb = tb.tb_next
        shutil.rmtree(captured.get("tmpdir") or "", ignore_errors=True)
        out.append({"fn": "pieces", "spans": [list(s) for s in spans], "seams": seams,
                    "glue": [[k, v] for k, v in sorted(glue.items())],
                    "card": [[k, v] for k, v in sorted(card.items())],
                    "tone": [[k, v] for k, v in sorted(tone.items())],
                    "transition": conf["transition"], "render": conf["render"],
                    "pieces": _jsonable(captured["pieces"]),
                    "timeline": _jsonable(captured["timeline"]),
                    "seam_kinds": _jsonable(captured["_seam_kinds"]),
                    "chapter_ranges": _jsonable(captured["_chapter_ranges"]),
                    "offsets": _jsonable(captured["_piece_offsets"]),
                    "n_cross": captured["n_cross"],
                    "single": bool(captured["_single_mode"]),
                    "reason": captured["_single_reason"],
                    "logs": [line for line in logs if "[调试]" not in line]})
    return out


# ---------------------------------------------------------------- piece commands

def _command_cases():
    conf = _render_conf()
    shipped = dict(conf["render"])
    separate = dict(shipped, mix_tracks=False, seam_tone_tail_db=-4.0, audio_bitrate="160k", crf=23)
    gain = dict(shipped, game_track_gain_db=-6.5, seam_tone_tail_db=0, scale="1920:1080",
                seam_tone_hz=5000)
    pieces = [
        ("trim", 1.0, 4.5),
        ("trim", 6.25, 6.5),
        ("trim", 2.0, 2.02),
        ("trim", 10.0, 18.0, "out", 0.30, 0.16),
        ("trim", 10.0, 18.0, "in", 0.5, 0.2, -2.0, -1.5),
        ("trim", 20.0, 20.45, "", 0.30, 0.16, 3.0, 0.05),
        ("trim", 21.0, 30.0, "", 0.30, 0.16, 0.0, 0.0),
        ("trim", 21.0, 21.3, "inout", 0.30, 0.16, 0.0, 0.0),
        ("bridge", (4.0, 4.5), (8.0, 8.5)),
        ("bridge", (4.0, 4.22), (8.0, 8.22), 0.04),
        ("bridge", (4.0, 4.6), (8.0, 8.3), 0),
        ("audio_bridge", (4.0, 4.15), (8.0, 8.15), 0.15),
        ("audio_bridge", (4.0, 4.3), (8.0, 8.2), None),
        ("chapter", 1.5),
        ("chapter", 0.02),
    ]
    kinds = {"0": {"kind": "voice"}, "1": {"kind": "other"}, "3": {"kind": "dense"}}
    renders = {"shipped": shipped, "separate": separate, "gain": gain}
    out = [{"fn": "renders", "renders": renders, "kinds": kinds}]
    for render_name, render in renders.items():
        for piece in pieces:
            for tracks in ([0], [0, 1], [1, 3], None):
                for hw in ([], ["-hwaccel", "cuda"]):
                    for ass in (None, "s00003.ass"):
                        if ass and piece[0] != "trim":
                            continue
                        if hw and (tracks != [0, 1] or ass or render_name != "shipped"):
                            continue
                        for fps, scale in ((60, render.get("scale")), (30, "")):
                            with mock.patch.object(autocut, "_hw", return_value=list(hw)), \
                                    mock.patch.object(autocut, "_nvenc_ok", return_value=False):
                                command, duration = autocut._piece_cmd(
                                    FF, SRC, piece, OUT, render, fps, scale, tracks,
                                    ass_name=ass, track_kinds=kinds)
                            out.append({"fn": "piece_cmd", "render_name": render_name,
                                        "piece": _jsonable(piece),
                                        "tracks": tracks, "hw": hw, "ass": ass, "fps": fps,
                                        "scale": scale, "command": command, "duration": duration})
    out.append({"fn": "concat_cmd", "list": "C:\\tmp\\concat.txt", "out": OUT,
                "command": autocut._concat_piece_cmd(FF, "C:\\tmp\\concat.txt", OUT)})
    return out


def cases():
    out = []
    out += _hist_cases()
    out += _shot_cases()
    judge, pool = _judge_cases()
    out += judge
    out += _stage_cases(pool)
    out += _precheck_cases()
    out += _piece_cases()
    out += _command_cases()
    return out
