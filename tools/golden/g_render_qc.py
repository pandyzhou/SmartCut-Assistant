# -*- coding: utf-8 -*-
"""Golden cases for the reviews after rendering (phase 4 of the C# port).

rendered_output_qc's pure parts (review nodes, timeline rows, cut words, half sentences,
the audio window check, visual findings, the report), track_audit on synthetic tracks,
paragraph_qc, seam_continuity's audio and picture scores (pictures from g_visual's recipes,
already 320×180 so OpenCV's resize keeps them), and coords_report's seam rows, summary and
gate on a stand-in calculator over synthetic audio.
"""
from __future__ import annotations

import copy
import random

import numpy as np

import brain
import brains.base
import coords_report
import paragraph_qc
import rendered_output_qc as rqc
import seam_continuity
import track_audit

from g_transitions import make_pcm
from g_visual import make_image, _scene, _ui, _dark, _flat, _variant

NAME = "render_qc"
RATE = 16000


def _plain(value):
    if isinstance(value, np.ndarray):
        return [_plain(v) for v in value.tolist()]
    if isinstance(value, dict):
        return {str(k): _plain(v) for k, v in value.items()}
    if isinstance(value, (list, tuple)):
        return [_plain(v) for v in value]
    if isinstance(value, np.bool_):
        return bool(value)
    if isinstance(value, np.floating):
        return float(value)
    if isinstance(value, np.integer):
        return int(value)
    return value


def _speechy(rng, seconds):
    blocks, total = [], 0
    while total < int(seconds * RATE):
        count = min(rng.randint(800, 9000), int(seconds * RATE) - total)
        loud = rng.random() < 0.6
        blocks.append([count, rng.choice([40, 64, 90]) if loud else rng.choice([0, 1, 2]), rng.choice([0, 3, 8])])
        total += count
    return blocks


def _timeline(rng, pieces=None):
    rows, out_t, src_t = [], 0.0, rng.uniform(0, 5)
    for _ in range(pieces or rng.randint(2, 9)):
        length = round(rng.uniform(0.6, 12.0), 3)
        if rows and rng.random() < 0.2:
            src_t = rows[-1][1] + rows[-1][2]          # source-contiguous bridge
        rows.append([round(out_t, 3), round(src_t, 3), length])
        out_t += length
        src_t += length + rng.choice([0.0, 0.4, 3.0, 20.0])
    return rows


def _v2(rows):
    pieces = []
    for out_start, src_start, duration in rows:
        mapping = {"output_start": out_start, "output_end": out_start + duration,
                   "source_start": src_start, "source_end": src_start + duration}
        pieces.append({"audio": [dict(mapping), dict(mapping)], "video": [dict(mapping)]})
    return {"schema": "smartcut.sequence-timeline", "duration": sum(r[2] for r in rows), "pieces": pieces,
            "sequence_revision": "rev-%d" % len(rows)}


def _words_for(rng, rows):
    words, segments = [], []
    for out_start, src_start, duration in rows:
        t = src_start - rng.uniform(0.0, 1.5)
        while t < src_start + duration + 1.0:
            seg_start = t
            for _ in range(rng.randint(2, 6)):
                length = rng.uniform(0.1, 0.4)
                words.append({"start": round(t, 3), "end": round(t + length, 3), "text": "字",
                              "probability": round(rng.uniform(0.3, 1.0), 2)})
                t += length + rng.choice([0.0, 0.05])
            segments.append([round(seg_start, 3), round(t, 3), "句子"])
            t += rng.uniform(0.3, 2.0)
    return words, segments


def _rqc_cases(rng):
    out = []
    for _ in range(24):
        rows = _timeline(rng)
        timeline = _v2(rows) if rng.random() < 0.5 else rows
        duration = round(sum(r[2] for r in rows) + rng.choice([0.0, 0.2, 2.0]), 3)
        max_nodes = rng.choice([12, 4, 2, 30])
        words, segments = _words_for(rng, rows)
        out.append({"fn": "rqc_pure", "timeline": timeline, "duration": duration, "max_nodes": max_nodes,
                    "rows": rqc._timeline_rows(timeline),
                    "nodes": rqc.select_review_nodes(duration, timeline=timeline, max_nodes=max_nodes),
                    "words": words, "segments": segments,
                    "cut_words": rqc.find_word_boundary_cuts(timeline, words),
                    "half": rqc.find_half_sentences(timeline, segments)})
    # audio windows
    for _ in range(20):
        seed = rng.randint(1, 2 ** 31)
        blocks = _speechy(rng, rng.choice([0.9, 1.1, 0.3]))
        samples = np.asarray(make_pcm(seed, blocks), dtype=np.float32) / 32768.0
        kind = rng.choice(["edit_boundary", "output_start", "output_end", "timeline_probe"])
        offset = round(rng.uniform(0, 30), 3)
        node = {"id": "render_node_%03d" % rng.randint(1, 9), "kind": kind,
                "time": round(offset + rng.uniform(0.1, samples.size / RATE), 6)}
        out.append({"fn": "rqc_audio", "seed": seed, "blocks": blocks, "node": node, "offset": offset,
                    "report": _plain(rqc.analyze_rendered_audio_window(samples, RATE, node, offset, track_id="rendered_audio_0"))})
    # visual findings and the report
    kinds = ["black_or_blank", "static_ui_like", "hard_visual_jump", "frame_missing", "invisible_time_skip",
             "claimed_progress_without_visual_change", "repeated_visual"]
    for _ in range(16):
        visual_rows = []
        for k in range(rng.randint(0, 5)):
            visual_rows.append({
                "id": "render_node_%03d" % (k + 1), "kind": rng.choice(["output_start", "output_end", "edit_boundary", "timeline_probe"]),
                "frame_precision": rng.choice(["source_seek_nearest_frame", "review_proxy_nearest_0.5s"]),
                "sample_times": rng.choice([[1.0, 1.35, 1.7], [2.0], []]),
                "issues": [{"type": rng.choice(kinds), "severity": rng.choice(["minor", "major", None]),
                            "message": rng.choice(["画面问题", None]), "action": rng.choice(["inspect", None])}
                           for _ in range(rng.randint(0, 3))],
            })
        findings = rqc._visual_findings(visual_rows)
        extra = [rqc._finding(rng.choice(["render_word_boundary_cut", "render_half_sentence", "render_audio_level_jump"]),
                              "audio", rng.choice(["critical", "major", "minor"]),
                              rng.choice(["接缝落在句子中间（保留 88%）", "切字", "保留 45%"]),
                              ["a", "b"] if rng.random() < 0.5 else None,
                              [1.0, 2.0] if rng.random() < 0.7 else None, rng.random() < 0.5, 0.9, "inspect")
                 for _ in range(rng.randint(0, 6))]
        probe = rng.choice([{}, {"duration": 30.0, "size": 100, "streams": [], "video_streams": [], "audio_streams": []}])
        audio_reports = [{"actual_audio_inspected": rng.random() < 0.8, "rms_db": -30.0} for _ in range(rng.randint(0, 3))]
        expect_audio = rng.random() < 0.8
        # _finish_report relaxes some rows in place: hand it copies so the recorded inputs stay as they were.
        report = rqc._finish_report("D:/out/成片.mp4", probe, audio_reports, visual_rows, copy.deepcopy(findings + extra), 30.0, [0, 2],
                                    nodes=[], expect_audio=expect_audio, audio_cache=None)
        out.append({"fn": "rqc_report", "visual_rows": visual_rows, "visual_findings": findings, "extra": extra,
                    "probe": probe, "audio_reports": audio_reports, "expect_audio": expect_audio, "report": report})
    return out


class _FakeCache:
    sample_rate = RATE

    def __init__(self, tracks):
        self.tracks = tracks

    def entry(self, track):
        return {"duration": round(self.tracks[track].size / float(RATE), 9)}

    def review_samples(self, track, start, end):
        if track == 9:
            raise RuntimeError("读不到这条轨")
        pcm = self.tracks[track]
        first, last = int(np.floor(start * RATE)), int(np.ceil(end * RATE))
        return pcm[max(0, first):min(pcm.size, last)]


def _track_cases(rng):
    out = []
    for _ in range(8):
        tracks, blocks_of, seeds = {}, {}, {}
        for track in range(3):
            seed = rng.randint(1, 2 ** 31)
            blocks = _speechy(rng, rng.choice([6.0, 12.0]))
            tracks[track] = np.asarray(make_pcm(seed, blocks), dtype=np.float32) / 32768.0
            blocks_of[track], seeds[track] = blocks, seed
        kinds = {"0": {"kind": "speech"}, "1": {"kind": rng.choice(["other", "dense"])}, "2": {"kind": rng.choice(["speech", "music", "other"])},
                 "x": {"kind": "speech"}}
        if rng.random() < 0.3:
            kinds["9"] = {"kind": "other"}
            tracks[9] = tracks[0]
        spans = [[round(a, 3), round(a + rng.uniform(0.5, 3.0), 3)] for a in sorted(rng.uniform(0, 10) for _ in range(rng.randint(0, 4)))]
        findings = track_audit.audit("src.mkv", "ffmpeg", kinds, spans=spans or None, audio_cache=_FakeCache(tracks))
        out.append({"fn": "track_audit", "seeds": {str(k): v for k, v in seeds.items()},
                    "blocks": {str(k): v for k, v in blocks_of.items()}, "kinds": kinds, "spans": spans,
                    "findings": _plain(findings), "summary": track_audit.summarize(findings)})
    return out


def _paragraph_cases(rng):
    out = []
    for _ in range(12):
        sections, t = [], 0.0
        for k in range(rng.randint(0, 6)):
            length = rng.choice([10.0, 30.0, 90.0, 200.0])
            sections.append({"title": rng.choice(["开局", "第二章：很长很长很长很长很长很长的标题名字", None, "收尾"]),
                             "start": round(t, 1), "end": round(t + length, 1)})
            t += length
        spans, s = [], 0.0
        while s < t:
            length = rng.uniform(2, 40)
            spans.append([round(s, 2), round(min(t, s + length), 2)])
            s += length + rng.choice([0.0, 5.0, 30.0, 120.0])
        out.append({"fn": "paragraph", "sections": sections, "spans": spans,
                    "report": paragraph_qc.summarize(sections, spans)})
    return out


def _seam_cases(rng):
    out = []
    for _ in range(30):
        seed = rng.randint(1, 2 ** 31)
        blocks = _speechy(rng, 0.8)
        audio = np.asarray(make_pcm(seed, blocks), dtype=np.float32) / 32768.0
        centre = rng.choice([audio.size // 2, rng.randint(0, audio.size), 300])
        score, detail = seam_continuity.audio_seam(audio, centre)
        out.append({"fn": "seam_audio", "seed": seed, "blocks": blocks, "centre": int(centre),
                    "score": score, "detail": _plain(detail),
                    "parts": {"band": seam_continuity.band_energy(audio[:4000]),
                              "centroid": seam_continuity.spectral_centroid(audio[:4000]),
                              "high": seam_continuity.high_ratio(audio[:4000]),
                              "mfcc": _plain(seam_continuity.mfcc_like(audio[:4800])),
                              "drop": seam_continuity.cross_seam_drop_db(audio, centre),
                              "tail": seam_continuity.tail_drop_db(audio, centre),
                              "valley": seam_continuity.valley_db(audio, centre)}})
    recipes = []
    for _ in range(12):
        maker = rng.choice([_scene, _scene, _ui, _dark, _flat])
        a = maker(rng, 320, 180)
        b = _variant(rng, a) if rng.random() < 0.4 else rng.choice([_scene, _ui, _dark, _flat])(rng, 320, 180)
        score, detail = seam_continuity.visual_seam(make_image(a), make_image(b))
        recipes.append({"a": a, "b": b, "score": score, "detail": _plain(detail)})
    out.append({"fn": "seam_visual", "rows": recipes})
    rows = [{"at": round(rng.uniform(0, 60), 2), "total": round(rng.random(), 3), "audio": 0.5, "visual": 0.5}
            for _ in range(rng.randint(0, 12))]
    stamps = [(0.0, 3.0, 2.0), (2.0, 5.0, 1.0), (3.0, 9.0, 4.0), (7.0, 13.0, 1.0)]
    out.append({"fn": "seam_summary", "rows": rows, "summary": seam_continuity.summarize(rows),
                "combine": [seam_continuity.combine(a, v, w) for a, v, w in ((0.2, 0.9, 0.7), (1.0, 0.0, 1.4), (0.5, 0.5, -1))],
                "bridge": [seam_continuity._is_bridge(stamps, i) for i in range(5)]})
    return out


class _Source(brains.base.AudioSource):
    def __init__(self, audio):
        super().__init__("synthetic.wav", track=0, ffmpeg="ffmpeg")
        self._audio = audio


def _coords_cases(rng):
    out = []
    for _ in range(6):
        seed = rng.randint(1, 2 ** 31)
        blocks = _speechy(rng, rng.choice([20.0, 40.0]))
        audio = np.asarray(make_pcm(seed, blocks), dtype=np.float32) / 32768.0
        calc = brain.Calculator("synthetic.wav", ffmpeg="ffmpeg", sources={"audio": _Source(audio)})
        seams = sorted(round(rng.uniform(-1, audio.size / RATE + 1), 3) for _ in range(rng.randint(0, 14)))
        report = coords_report._build_with_calculator("D:/out/成片.mp4", seams, calc, {"source": "src.mkv", "spans": 3}, None)
        for key in ("timeline_doc", "inbox_doc"):
            report.pop(key, None)
        out.append({"fn": "coords", "seed": seed, "blocks": blocks, "seams": seams, "report": _plain(report),
                    "verdict": coords_report.verdict(report),
                    "verdict_strict": coords_report.verdict(report, max_p0=0, max_relative_over=0.1)})
    out.append({"fn": "percentile", "rows": [[v, q, coords_report._percentile(v, q)] for v, q in
                                             (([], 50), ([3.0], 50), ([5.0, 1.0, 3.0, 2.0], 50), ([5.0, 1.0, 3.0, 2.0], 90))]})
    return out


def cases():
    rng = random.Random(3030)
    return _rqc_cases(rng) + _track_cases(rng) + _paragraph_cases(rng) + _seam_cases(rng) + _coords_cases(rng)
