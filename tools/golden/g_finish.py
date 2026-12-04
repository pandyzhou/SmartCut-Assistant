# -*- coding: utf-8 -*-
"""Golden cases for the finishing steps after rendering: the ASS subtitle file and the BGM.

subtitles.write_ass with its timestamp and colour helpers; bgm.pick_track (Python's seeded
random choice), analyze's per-second level curve, best_window, even_out,
snap_segment_to_valleys, apply_dip, build_loop (with FFmpeg's decode and loudness meter
replaced by recorded values) and the mix_into commands. The audio is the same integer noise
generator as g_transitions, so the C# test makes the same samples.
"""
from __future__ import annotations

import base64
import os
import random
import tempfile
import wave
from unittest import mock

import numpy as np

import bgm
import subtitles

from g_transitions import make_pcm

NAME = "finish"


def _b64_i16(values):
    return base64.b64encode(np.asarray(values, dtype="<i2").tobytes()).decode("ascii")


def _b64_f32(values):
    return base64.b64encode(np.asarray(values, dtype="<f4").tobytes()).decode("ascii")


# ---------------------------------------------------------------- ASS

def _ass_cases():
    out = []
    for t in [0, -1.0, 0.004, 0.005, 0.015, 0.994, 0.995, 0.999, 1.0, 59.995, 61.25, 3599.999,
              3600.0, 3661.005, 12.345, 7322.125, 0.125, 2.675]:
        out.append({"fn": "tc_ass", "t": t, "result": subtitles._tc_ass(t)})
    for colour, alpha in [("#FFFFFF", 0.0), ("#101010", 0.0), ("#000000", 1.0), ("#abc", 0.0),
                          ("#12ab9f", 0.5), (None, 0.0), ("", 0.25), ("FF8800", 0.004), ("#00ff00", -1),
                          ("#00ff00", 2), ("#123456", "0.3")]:
        out.append({"fn": "hex_to_ass", "color": colour, "alpha": alpha,
                    "result": subtitles._hex_to_ass(colour, alpha)})
    texts = ["大家好我是子枫今天我们来做一台压缩机", "嗯", "然后……放这个。", "这个不对，重来一遍！",
             "好 机器转起来了", "看这个产量……真的假的", "   ", "line\nbreak 两行", "下期见"]
    styles = [
        {},
        {"font": "微软雅黑", "size": 48, "color": "#FFEE00", "outline": 2.5, "shadow": 0,
         "outline_color": "#202020", "align": 8, "margin_v": 30, "max_chars": 10, "max_lines": 2},
        {"size": 60.7, "max_chars": 18, "max_lines": 1, "margin_v": "40", "align": "2"},
    ]
    rng = random.Random(5)
    for seed in range(6):
        t = rng.uniform(0, 3)
        segments = []
        for _ in range(rng.randint(0, 9)):
            length = rng.uniform(0.2, 6.0)
            segments.append([round(t, 3), round(t + length, 3), rng.choice(texts)])
            t += length + rng.choice([0.0, 0.3, 2.0])
        style = dict(subtitles.DEFAULT_STYLE)
        style.update(styles[seed % len(styles)])
        width, height = [(1920, 1080), (1280, 720), (1080, 1920)][seed % 3]
        with tempfile.TemporaryDirectory() as folder:
            path = os.path.join(folder, "s.ass")
            _path, count = subtitles.write_ass({}, path, style=style, width=width, height=height,
                                               segments=segments)
            with open(path, "rb") as handle:
                raw = handle.read()
        out.append({"fn": "write_ass", "segments": segments, "style": style, "width": width,
                    "height": height, "count": count,
                    "bytes": base64.b64encode(raw).decode("ascii")})
    return out


# ---------------------------------------------------------------- BGM

def _pick_cases():
    out = []
    seeds = ["", "bgm", "a3f1c09e" * 8, "任务-01", "DOTNET-1234", "0", "x" * 200]
    for seed in seeds:
        for count in (1, 2, 3, 5, 7, 16, 33, 100):
            tracks = ["t%03d.mp3" % i for i in range(count)]
            pick = bgm.pick_track(tracks, seed)
            out.append({"fn": "pick_track", "seed": seed, "count": count,
                        "index": tracks.index(pick)})
    out.append({"fn": "pick_track", "seed": "x", "count": 0, "index": None})
    return out


def _pcm_float(seed, blocks):
    return np.asarray(make_pcm(seed, blocks), dtype=np.float32) / 32768.0


def _analyze_cases():
    rng = random.Random(61)
    out = []
    for case in range(8):
        blocks = []
        total = 0
        want = rng.choice([2.5, 6, 40, 200, 400])
        while total < want * 1000:
            count = rng.randint(500, 9000)
            blocks.append([count, rng.choice([0, 1, 4, 20, 64, 300, 640]), rng.choice([0, 3, 15])])
            total += count
        seed = rng.randint(1, 2 ** 31)
        samples = _pcm_float(seed, blocks)
        # analyze() decodes at 16 kHz; these blocks are given at 1 kHz and repeated 16 times.
        samples16 = np.repeat(samples, 16)
        with mock.patch.object(bgm, "_decode", return_value=samples16):
            info = bgm.analyze("x.mp3")
        row = {"fn": "analyze", "seed": seed, "blocks": blocks, "repeat": 16}
        if info is None:
            row["info"] = None
        else:
            row["info"] = {"duration": info["duration"], "db": [float(v) for v in info["db"]]}
            row["windows"] = []
            for seg_len in (150.0, 20.0, 5.0, 60.0, 1000.0):
                start, length, steady = bgm.best_window(info, seg_len)
                row["windows"].append([seg_len, start, length, steady])
        out.append(row)
    return out


def _stereo(seed, blocks, sr_repeat=1):
    left = _pcm_float(seed, blocks)
    right = _pcm_float(seed + 7, blocks)
    seg = np.stack([left, right], axis=1)
    if sr_repeat > 1:
        seg = np.repeat(seg, sr_repeat, axis=0)
    return seg.astype(np.float32)


def _dsp_cases():
    rng = random.Random(71)
    out = []
    for case in range(6):
        sr = rng.choice([1000, 2000, 4000])
        blocks = []
        total = 0
        while total < sr * rng.choice([1.2, 4, 9]):
            count = rng.randint(sr // 8, sr * 2)
            blocks.append([count, rng.choice([2, 20, 64, 300, 640]), rng.choice([0, 3, 15])])
            total += count
        seed = rng.randint(1, 2 ** 31)
        seg = _stereo(seed, blocks)
        level = rng.choice([-22.0, -30.0, -12.0])
        even = bgm.even_out(seg, sr, level)
        snapped, t_in, t_out = bgm.snap_segment_to_valleys(seg, sr)
        times = sorted(rng.uniform(-0.5, len(seg) / sr + 0.5) for _ in range(rng.randint(0, 5)))
        dip_db = rng.choice([4.0, 0.0, 9.5])
        dip_sec = rng.choice([1.2, 0.3])
        dipped = bgm.apply_dip(seg, sr, times, dip_db=dip_db, dip_sec=dip_sec)
        out.append({"fn": "dsp", "seed": seed, "blocks": blocks, "sr": sr, "level": level,
                    "even": _b64_f32(even), "snap": [len(snapped), t_in, t_out],
                    "dip_times": times, "dip_db": dip_db, "dip_sec": dip_sec,
                    "dipped": _b64_f32(dipped)})
    return out


def _loop_cases():
    rng = random.Random(81)
    out = []
    for case in range(5):
        sr = 4000
        blocks = []
        total = 0
        seg_seconds = rng.choice([0.8, 1.5, 3.0])
        while total < sr * seg_seconds:
            count = rng.randint(400, 3000)
            blocks.append([count, rng.choice([20, 64, 300]), rng.choice([0, 3])])
            total += count
        seed = rng.randint(1, 2 ** 31)
        seg = _stereo(seed, blocks)[: int(sr * seg_seconds)]
        lufs = rng.choice([-24.7, None, -18.25])
        options = {"level_db": rng.choice([-22.0, -40.0]), "xfade": rng.choice([0.3, 2.0]),
                   "fade_in": rng.choice([0.4, 1.5]), "fade_out": rng.choice([0.6, 4.0]),
                   "loudnorm": case != 3, "seam_snap": case == 2,
                   "dip_times": [0.7, 2.1] if case % 2 else None, "dip_db": 4.0, "dip_sec": 0.5}
        total_sec = rng.choice([2.5, 4.0])
        with tempfile.TemporaryDirectory() as folder:
            path = os.path.join(folder, "loop.wav")
            with mock.patch.object(bgm, "_decode", return_value=seg.copy()), \
                    mock.patch.object(bgm, "measure_lufs", return_value=lufs), \
                    mock.patch.object(bgm.indexer, "temp_root", return_value=folder):
                bgm.build_loop("x.mp3", 0.0, seg_seconds, total_sec, path, sr=sr, **options)
            with wave.open(path, "rb") as handle:
                frames = handle.readframes(handle.getnframes())
                channels = handle.getnchannels()
        out.append({"fn": "build_loop", "seed": seed, "blocks": blocks, "seg_seconds": seg_seconds,
                    "sr": sr, "lufs": lufs, "options": options, "total_sec": total_sec,
                    "channels": channels, "samples": base64.b64encode(frames).decode("ascii")})
    return out


def _mix_cases():
    out = []
    for duck in (0.0, 0.005, 6.0, 1.0, 30.0):
        for attack, release in ((30, 600), (12.6, 250.4)):
            captured = {}

            def fake_run(cmd, **_kwargs):
                captured["cmd"] = cmd
                return mock.Mock(returncode=0, stderr="")

            logs = []
            with mock.patch.object(bgm.subprocess, "run", side_effect=fake_run), \
                    mock.patch.object(bgm.indexer, "find_ffmpeg", return_value="C:\\SmartCut\\bin\\ffmpeg.exe"):
                bgm.mix_into("D:\\导出\\成片.mp4", "D:\\导出\\mixed.mp4", "D:\\导出\\loop.wav",
                             duck_db=duck, attack_ms=attack, release_ms=release, log=logs.append)
            out.append({"fn": "mix_into", "duck": duck, "attack": attack, "release": release,
                        "command": captured["cmd"], "logs": logs})
    return out


def cases():
    out = []
    out += _ass_cases()
    out += _pick_cases()
    out += _analyze_cases()
    out += _dsp_cases()
    out += _loop_cases()
    out += _mix_cases()
    return out
