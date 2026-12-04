# -*- coding: utf-8 -*-
"""Golden cases for the audio side of the director (the pure parts).

director_multimodal: normalize_words, select_review_windows, analyze_audio_span on synthetic
PCM (the integer noise generator of g_transitions), and combine_review with its text, audio
and visual finding collectors; director_issue_ledger driven through scripted reviews; and
autopilot's static helpers apply_boundary_findings, settle_audio_reports,
prepare_visual_report and audio_issue_key.
"""
from __future__ import annotations

import copy
import random
from unittest import mock

import numpy as np

import director_critic as dc
import director_multimodal as dm
import llm_gateway
from autopilot import _WorkflowRun as Run
from director_issue_ledger import DirectorIssueLedger

from g_transitions import make_pcm
from g_director_text import _data, _spans

NAME = "director_audio"


def _words(rng, spans, count):
    rows = []
    for k in range(count):
        a, b = rng.choice(spans)
        edge = rng.choice([a, b, (a + b) / 2])
        start = round(edge + rng.uniform(-0.4, 0.3), 3)
        length = rng.uniform(0.05, 0.5)
        shape = rng.random()
        if shape < 0.6:
            row = {"start": start, "end": round(start + length, 3), "text": "字",
                   "probability": round(rng.uniform(0.3, 1.0), 3), "id": "s%03d.w%04d" % (k // 7, k)}
            if rng.random() < 0.4:
                row["source_track"] = rng.choice([0, 1, "1"])
        elif shape < 0.8:
            row = [start, round(start + length, 3), "词", round(rng.uniform(0.3, 1.0), 3)]
        elif shape < 0.9:
            row = {"start_time": start, "end_time": start + length, "word": "啊", "confidence": "0.5"}
        else:
            row = {"start": start, "end": start - 0.1, "text": "坏"}
        rows.append(row)
    return rows


def _window_cases(rng):
    out = []
    for seed in range(10):
        data = _data(rng, seed)
        spans = _spans(rng, data, rng.choice([0.2, 0.5, 0.8]))
        if not spans:
            continue
        if seed % 3 == 0:
            data["semantic_findings"] = [{"time": rng.uniform(0, data["duration"]), "message": "冲突"},
                                         {"start": spans[0][0] + 0.1}, "bad"]
        if seed % 4 == 0:
            data["duration"] = 0
        words = _words(rng, spans, rng.randint(0, 40))
        api = seed % 5 == 4
        max_windows = rng.choice([0, 5, 28])
        with mock.patch.object(llm_gateway, "api_enabled", return_value=api):
            windows = dm.select_review_windows(data, spans, words=words, max_windows=max_windows)
        out.append({"fn": "windows", "data": data, "spans": [list(s) for s in spans], "words": words,
                    "api": api, "max_windows": max_windows, "windows": windows,
                    "normalized": dm.normalize_words(words)})
    return out


def _pcm(seed, blocks):
    return np.asarray(make_pcm(seed, blocks), dtype=np.float32) / 32768.0


def _audio_cases(rng):
    out = []
    for case in range(30):
        blocks = []
        total = 0
        while total < 16000 * 3:
            count = rng.randint(800, 9000)
            blocks.append([count, rng.choice([0, 1, 4, 20, 64, 64, 150, 150, 640]), rng.choice([0, 3, 15])])
            total += count
        seed = rng.randint(1, 2 ** 31)
        samples = _pcm(seed, blocks)
        offset = rng.choice([0.0, 12.5, 100.0])
        length = len(samples) / 16000.0
        a = offset + rng.uniform(0.3, length / 2)
        b = min(offset + length - 0.2, a + rng.uniform(0.05, 1.5))
        kind = rng.choice(["cut_start", "cut_end", "content"])
        if kind == "cut_start":
            target = (a, min(offset + length, a + 0.24))
            flags = (True, False, False)
        elif kind == "cut_end":
            target = (max(offset, b - 0.24), b)
            flags = (False, True, False)
        else:
            target = (a, b)
            flags = (False, False, True)
        if case % 7 == 0:
            flags = (True, True, True)
        words = _words(rng, [target], rng.randint(0, 6))
        role = rng.choice(["speech", "speech", "game"])
        track = rng.choice(["0", "1"])
        report = dm.analyze_audio_span(samples, 16000, target, words=words, track_id=track, role=role,
                                       time_offset=offset, check_start=flags[0], check_end=flags[1],
                                       check_content=flags[2])
        out.append({"fn": "audio", "seed": seed, "blocks": blocks, "offset": offset,
                    "target": list(target), "words": words, "role": role, "track": track,
                    "flags": list(flags), "report": report})
    return out


def _visual_report(rng, spans):
    nodes = []
    for k in range(rng.randint(0, 4)):
        t = rng.choice(spans)[0]
        issues = []
        for _ in range(rng.randint(0, 2)):
            issues.append({"type": rng.choice(["black_or_blank", "hard_visual_jump", "scene_discontinuity", "low_detail"]),
                           "severity": rng.choice(["major", "minor", "critical", "weird"]),
                           "message": "画面问题", "action": rng.choice(["inspect_transition", "inspect_visual"])})
        node = {"id": "v%02d" % k, "time": t, "issues": issues}
        if rng.random() < 0.5:
            node["sample_times"] = [t - 0.18, t + 0.18]
        if rng.random() < 0.3:
            node["frame_precision"] = rng.choice(["review_proxy_nearest_0.5s", "exact"])
        if rng.random() < 0.3:
            node["vlm"] = {"status": "ok", "parsed": {"risk": rng.choice(["drop", "keep"]),
                                                     "continuity": rng.choice(["broken", "ok"]),
                                                     "scene_type": rng.choice(["loading_black", "gameplay"]),
                                                     "summary": "模型说"}}
        nodes.append(node)
    return {"nodes": nodes, "timeline_revision": rng.choice(["rev-a", "rev-b"])}


def _combine_cases(rng, audio_cases):
    out = []
    reports = [c["report"] for c in audio_cases]
    for case in range(16):
        data = _data(rng, case)
        spans = _spans(rng, data, 0.5) or [(0.0, 5.0)]
        text = dc.review(data, spans, level="medium") if case % 5 else None
        if text is not None and case % 2:
            text["timeline_revision"] = "rev-a"
        chosen = [copy.deepcopy(r) for r in rng.sample(reports, rng.randint(0, 6))]
        windows = []
        for k, report in enumerate(chosen):
            report["review_window_id"] = "review_%03d" % (k % 3)
            report["timeline_revision"] = rng.choice(["rev-a", "rev-a", "rev-b"])
            if rng.random() < 0.2:
                report["actual_audio_inspected"] = False
        for k in range(3):
            windows.append({"id": "review_%03d" % k, "kind": rng.choice(["cut_start", "cut_end", "content"]),
                            "expected_audio_tracks": rng.choice([["0"], ["0", "1"], []])})
        visual = _visual_report(rng, spans) if case % 3 else None
        prepared, directives = Run.prepare_visual_report(visual)
        args = {"require_audio": case % 4 != 3, "require_visual": case % 3 == 1,
                "text_applicable": case % 6 != 5, "expected_timeline_revision": rng.choice([None, "rev-a"])}
        combined = dm.combine_review(text_report=text, audio_reports=chosen, visual_report=prepared,
                                     expected_audio_windows=windows, **args)
        out.append({"fn": "combine", "text": text, "audio": chosen, "visual": visual,
                    "prepared": prepared, "directives": directives, "windows": windows,
                    "args": args, "result": combined})
    clean = [copy.deepcopy(r) for r in reports if not r["findings"]][:3]
    for k, report in enumerate(clean):
        report["review_window_id"] = "review_%03d" % k
        report["timeline_revision"] = "rev-a"
    windows = [{"id": "review_%03d" % k, "kind": "cut_start",
                "expected_audio_tracks": [str(r["track_id"])]} for k, r in enumerate(clean)]
    args = {"require_audio": True, "require_visual": False, "text_applicable": False,
            "expected_timeline_revision": "rev-a"}
    out.append({"fn": "combine", "text": None, "audio": clean, "visual": None, "prepared": None,
                "directives": [], "windows": windows, "args": args,
                "result": dm.combine_review(text_report=None, audio_reports=clean, visual_report=None,
                                            expected_audio_windows=windows, **args)})
    return out


def _ledger_cases(rng, audio_cases, combine_cases):
    pool = []
    for c in audio_cases:
        for f in c["report"]["findings"]:
            row = copy.deepcopy(f)
            row["modality"] = "audio"
            row["anchor_key"] = rng.choice(["edge:1:cut_start", "edge:2:cut_end", None])
            row["track_id"] = c["track"]
            pool.append(row)
    for c in combine_cases:
        for f in c["result"]["findings"]:
            pool.append(copy.deepcopy(f))
    text_pool = []
    for c in combine_cases:
        if c["text"]:
            for issue in c["text"]["issues"]:
                row = dict(issue)
                row.setdefault("modality", "text")
                row.setdefault("suggested_interval", row.get("interval"))
                text_pool.append(row)
    out = []
    for case in range(6):
        ledger = DirectorIssueLedger()
        steps = []
        for step in range(rng.randint(3, 9)):
            scope = rng.choice(["audio", "text", "visual", "review_gate"])
            source = text_pool if scope == "text" and text_pool else pool
            findings = [copy.deepcopy(rng.choice(source)) for _ in range(rng.randint(0, 5))] if source else []
            for f in findings:
                if rng.random() < 0.3:
                    f["severity"] = rng.choice(["minor", "info", "major"])
            revision = rng.choice(["r1", "r2", "r3"])
            coverage = rng.choice([None, None, {"issue_ids": []}, {"anchors": [{"anchor_key": "edge:1:cut_start", "track_id": "0"}]},
                                   ["edge:2:cut_end"], {"all": True}, False])
            complete = rng.random() < 0.8
            allow = rng.random() < 0.7
            observed = ledger.observe(scope, findings, revision, coverage=coverage, complete=complete,
                                      allow_revisit=allow)
            steps.append({"scope": scope, "findings": findings, "revision": revision, "coverage": coverage,
                          "complete": complete, "allow_revisit": allow, "observed": observed,
                          "counts": ledger.counts(), "pending": ledger.pending(),
                          "pending_audio": ledger.pending("audio")})
        snapshot = ledger.snapshot()
        restored = DirectorIssueLedger(copy.deepcopy(snapshot)).snapshot()
        out.append({"fn": "ledger", "steps": steps, "snapshot": snapshot, "restored": restored,
                    "ids": [DirectorIssueLedger.issue_id_for(f) for f in pool[:40]],
                    "id_inputs": pool[:40]})
    return out


def _helper_cases(rng, audio_cases):
    out = []
    for case in range(12):
        spans = []
        t = rng.uniform(0, 3)
        for _ in range(rng.randint(1, 8)):
            a = t + rng.uniform(0.2, 4)
            b = a + rng.uniform(0.3, 6)
            spans.append([round(a, 3), round(b, 3)])
            t = b
        reports = []
        for k in range(rng.randint(0, 6)):
            base = copy.deepcopy(rng.choice(audio_cases)["report"])
            index = rng.choice([None, "x", -1, rng.randrange(len(spans)), 99])
            if index is not None:
                base["span_index"] = index
            base["review_kind"] = rng.choice(["cut_start", "cut_end", "content"])
            if rng.random() < 0.5:
                base["boundary_time"] = rng.choice(spans)[rng.choice([0, 1])] + rng.uniform(-0.2, 0.2)
            if rng.random() < 0.3:
                base["anchor_key"] = "edge:%d:%s" % (k, base["review_kind"])
            target = spans[index] if isinstance(index, int) and 0 <= index < len(spans) else rng.choice(spans)
            for j in range(rng.randint(0, 3)):
                side = rng.choice(["start", "end"])
                kind = rng.choice(["speech_cut_" + side, "speech_cut_" + side, "important_audio_tail"])
                a, b = target
                interval = ([round(a - rng.uniform(0.0, 0.4), 4), b] if side == "start"
                            else [a, round(b + rng.uniform(0.0, 0.4), 4)])
                if rng.random() < 0.15:
                    interval = [a + 3.0, b + 3.0]
                finding = {"id": "f%d_%d" % (k, j), "type": kind,
                           "severity": rng.choice(["critical", "critical", "major", "minor"]),
                           "action": rng.choice(["expand_" + side, "expand_" + side, "inspect"]),
                           "suggested_interval": interval,
                           "confidence": rng.choice([0.72, 0.9]),
                           "evidence_refs": rng.choice([["audio:0"], ["audio:0", "s001.w0002"]])}
                if rng.random() < 0.6:
                    finding["boundary_word_refs"] = rng.choice([[], ["s001.w0002"]])
                base["findings"].append(finding)
            reports.append(base)
        fps = rng.choice([30.0, 60.0, 29.97])
        duration = rng.choice([0.0, spans[-1][1] + 1.0])
        safe, applied = Run.apply_boundary_findings(spans, reports, fps, duration)
        attempts = rng.choice([None, {}, None])
        if attempts is not None:
            for report in reports:
                for f in report["findings"]:
                    if rng.random() < 0.5:
                        attempts[Run.audio_issue_key(report, f)] = rng.randint(0, 3)
        rounds = rng.choice([0, 1, 3])
        settled = Run.settle_audio_reports(reports, rework_rounds=rounds, repair_attempts=attempts)
        keys = [[Run.audio_issue_key(report, f) for f in report["findings"]] for report in reports]
        out.append({"fn": "helpers", "spans": spans, "reports": reports, "fps": fps, "duration": duration,
                    "safe": [list(s) for s in safe], "applied": applied, "attempts": attempts,
                    "rounds": rounds, "settled": settled, "keys": keys})
    return out


def cases():
    rng = random.Random(101)
    out = []
    with mock.patch.object(llm_gateway, "api_enabled", return_value=False):
        out += _window_cases(rng)
        audio = _audio_cases(rng)
        out += audio
        combine = _combine_cases(rng, audio)
        out += combine
        out += _ledger_cases(rng, audio, combine)
        out += _helper_cases(rng, audio)
    return out
