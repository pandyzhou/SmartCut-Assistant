# -*- coding: utf-8 -*-
"""Reference outputs of autocut's single-input timeline renderer (the FFmpeg command it builds)."""
from __future__ import annotations

import copy
import json
import os
import random
import tempfile
from unittest import mock

import autocut

NAME = "render"

FF = "C:\\SmartCut\\bin\\ffmpeg.exe"
SRC = "D:\\录像\\素材 01.mkv"
OUT = "D:\\导出\\素材 01_自动剪辑.mp4"

NUMBERS = [0, 0.0, -0.0, 1e-7, -1e-7, 5e-7, 0.0000005, 0.0078125, -0.0078125, 1.5,
           2.675, 123.4567895, 1e6, -3.25, 1 / 3, 59.999999951, 0.1 + 0.2, 1e-12,
           7200.0000004, 12.3456785, -0.4999999, 3600.25]


def _render_confs():
    default = copy.deepcopy(autocut.DEFAULT_CONF["render"])
    default["scale"] = "1920:-2"
    path = os.path.join(autocut.CONF_DIR, "autocut.json")
    with open(path, encoding="utf-8") as handle:
        shipped = (json.load(handle) or {}).get("render") or {}
    merged = dict(default)
    merged.update(shipped)
    merged["scale"] = "1920:-2"
    tuned = dict(merged)
    tuned.update({"seam_tone_tail_db": -4.0, "game_track_gain_db": 0, "mix_tracks": False,
                  "audio_bitrate": "160k", "crf": 23, "x264_preset": "fast"})
    gain = dict(merged)
    gain.update({"game_track_gain_db": -6.5, "seam_tone_tail_db": "-2"})
    return [("default", default), ("shipped", merged), ("tuned", tuned), ("gain", gain)]


def _pieces_plain():
    return [("trim", 1.0, 4.5), ("trim", 6.25, 9.0), ("trim", 12.0, 20.123456789)]


def _pieces_chapter():
    return [("trim", 0.5, 8.0, "out", 0.30, 0.16),
            ("chapter", 1.5),
            ("trim", 10.0, 18.0, "in", 0.30, 0.16, -2.0, -1.5),
            ("trim", 19.0, 19.3, "", 0.30, 0.16, 0.0, 0.0),
            ("trim", 20.0, 20.45),
            ("trim", 21.0, 30.0, "", 0.30, 0.16, 3.0, 0.05)]


def _pieces_many(seed):
    rng = random.Random(seed)
    t = rng.uniform(0, 2)
    rows = []
    for _ in range(25):
        start = t + rng.uniform(0.2, 3.0)
        end = start + rng.choice([0.2, 0.39, 0.41, rng.uniform(0.5, 9.0)])
        rows.append(("trim", start, end))
        t = end
    return rows


def _rows_json(pieces):
    return [list(piece) for piece in pieces]


def cases():
    out = []
    for value in NUMBERS:
        out.append({"fn": "filter_number", "value": value,
                    "result": autocut._filter_number(value)})

    scales = ["1920:-2", "1280:-2", "", None, "abc", "0:-2", " 1920 :x", "1920", "-2:720", "854:-2"]
    sizes = [(1920, 1080), (2560, 1440), (1280, 720), (1080, 1920), (0, 0), (None, None),
             (853, 480), (320, 180), (3840, 2160), (1366, 768)]
    for scale in scales:
        for width, height in sizes:
            render = {} if scale is None else {"scale": scale}
            data = {"width": width, "height": height}
            out.append({"fn": "out_resolution", "render": render, "width": width,
                        "height": height,
                        "result": list(autocut.out_resolution({"render": render}, data))})

    encoders = [
        {"encoder": "auto", "scale": "1920:-2"},
        {"encoder": "auto", "scale": "1280:-2"},
        {"encoder": "auto", "scale": ""},
        {"encoder": "auto", "scale": "abc:-2"},
        {"scale": "960:-2", "nvenc_cq": 28, "nvenc_preset": "p4"},
        {"encoder": "NVENC", "scale": "1920:-2"},
        {"encoder": "nvenc", "nvenc_cq": "31"},
        {"encoder": "x264", "scale": "640:-2", "x264_preset": "medium"},
        {"encoder": "nvenc"},
    ]
    for render in encoders:
        for crf in (20, 18, "23"):
            for nvenc in (True, False):
                with mock.patch.object(autocut, "_nvenc_ok", return_value=nvenc):
                    result = autocut._video_enc_args(FF, render, crf)
                out.append({"fn": "video_enc_args", "render": render, "crf": crf,
                            "nvenc": nvenc, "result": result})

    eligibility = [
        ([], None), (_pieces_plain(), None), (_pieces_chapter(), None),
        ([("chapter", 2.0)], None), (_pieces_plain(), [1]),
        ([("trim", 1.0, 2.0), ("bridge", (2.0, 2.3), (5.0, 5.3), 0.3)], None),
        ([("audio_bridge", (2.0, 2.3), (5.0, 5.3), 0.3)], None),
        ([("trim", 5.0, 5.0)], None), ([("trim", 5.0, 4.0)], None),
    ]
    for pieces, free in eligibility:
        ok, reason = autocut._single_decode_eligibility(pieces, free)
        out.append({"fn": "eligibility", "pieces": _rows_json(pieces), "free": free,
                    "ok": ok, "reason": reason})

    kinds = {"0": {"kind": "voice"}, "1": {"kind": "other"}, "2": {},
             "3": {"kind": "dense"}, "4": None}
    jobs = [
        (_pieces_plain(), [0], None, None, None, (1920, 1080)),
        (_pieces_plain(), [0, 1], kinds, None, None, (1920, 1080)),
        (_pieces_plain(), [0, 1, 3], kinds, ["C:\\分轨\\第1条.wav", "C:\\分轨\\第2条.wav",
                                            "C:\\分轨\\第4条.wav"], None, (1281, 721)),
        (_pieces_chapter(), [1], kinds, None, "timeline.ass", (1920, 1080)),
        (_pieces_chapter(), [3, 2], kinds, ["a.wav", "b.wav"], None, (8, 6)),
        (_pieces_many(1), [0, 1], None, None, None, (1920, 1080)),
        (_pieces_many(2), None, kinds, None, None, (1280, 720)),
    ]
    for conf_name, render in _render_confs():
        for index, (pieces, tracks, track_kinds, stems, ass, size) in enumerate(jobs):
            for fps in (60, 30):
                progress = "C:\\tmp\\single_progress.txt" if index % 2 else None
                scale = render.get("scale") if fps == 60 else ""
                with mock.patch.object(autocut, "_nvenc_ok", return_value=False):
                    command, duration = autocut._single_select_timeline_cmd(
                        FF, SRC, pieces, OUT, render, fps, scale, tracks=tracks,
                        ass_name=ass, track_kinds=track_kinds, output_size=size,
                        stem_outputs=stems, progress_path=progress)
                out.append({"fn": "single_select", "conf": conf_name, "render": render,
                            "pieces": _rows_json(pieces), "fps": fps, "scale": scale,
                            "tracks": tracks, "kinds": track_kinds, "stems": stems,
                            "ass": ass, "size": list(size), "progress": progress,
                            "command": command, "duration": duration})

    render = dict(_render_confs()[1][1])
    with tempfile.TemporaryDirectory() as folder:
        script = os.path.join(folder, "timeline_filter.txt")
        with mock.patch.object(autocut, "_nvenc_ok", return_value=False):
            command, duration = autocut._single_timeline_cmd(
                FF, SRC, _pieces_plain(), OUT, render, 60, "1920:-2", [0, 1],
                track_kinds=kinds, output_size=(1920, 1080), filter_script_path=script)
        with open(script, encoding="utf-8", newline="") as handle:
            text = handle.read()
        out.append({"fn": "filter_script", "render": render, "pieces": _rows_json(_pieces_plain()),
                    "tracks": [0, 1], "kinds": kinds, "script_path": script,
                    "command": command, "script": text, "duration": duration})
    return out
