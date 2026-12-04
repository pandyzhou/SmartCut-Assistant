# -*- coding: utf-8 -*-
"""Golden cases for the bridge routes still served by bridge_worker.py (phase 5 of the port).

sync_server.build_view and find_latest on temporary work folders (sequence file, indexes,
plans, the sequence-subtitle cache), the transcription helpers (_selected_transcription_tracks,
_sequence_duration, _assemble_sequence_audio with the decoder replaced by integer noise, the
cache rows), the energy words, and pr_engine.plan / step with a scripted stand-in model.
"""
from __future__ import annotations

import json
import os
import random
import shutil
import tempfile
import time
from unittest import mock

import numpy as np

import pr_engine
import sync_server

from g_transitions import make_pcm

NAME = "bridge_routes"
TEXTS = ["哈喽大家好今天做火箭", "这一步先放箱子", "放箱子放箱子", "我说错了是放熔炉", "然后点这个按钮", "好了做出来了",
         "嗯", "下期再见"]


def _sequence_text(rng, sources):
    lines = ["SEQ|序列 %d|30|1920x1080|%.3f" % (rng.randint(1, 9), rng.uniform(20, 200))]
    if rng.random() < 0.7:
        lines.append("PROJECT|D:/项目/工程%d.prproj" % rng.randint(1, 3))
    for kind, track in (("A", 1), ("A", 2), ("V", 1)):
        muted = rng.choice(["", "0", "1"])
        lines.append("TRACK|%s|%d|%s" % (kind, track, muted))
    t = 0.0
    for _ in range(rng.randint(1, 5)):
        length = round(rng.uniform(3, 40), 3)
        src_in = round(rng.uniform(0, 60), 3)
        path = rng.choice(sources)
        lines.append("V|1|%.3f|%.3f|%.3f|%.3f|片段|%s" % (t, t + length, src_in, src_in + length, path))
        for a in (1, 2):
            if rng.random() < 0.7:
                lines.append("A|%d|%.3f|%.3f|%.3f|%.3f|片段|%s" % (a, t, t + length, src_in, src_in + length, path))
        t += length + rng.choice([0.0, 0.0, 1.5])
    lines.append("X|bad|row")
    return "\n".join(lines) + "\n"


def _index(rng, source, duration):
    segs, t = [], rng.uniform(0, 3)
    while t < duration:
        length = rng.uniform(0.5, 6)
        segs.append([round(t, 2), round(t + length, 2), rng.choice(TEXTS) + rng.choice(["", "  多 空格 "])])
        t += length + rng.uniform(0.1, 4)
    data = {"source": source, "duration": duration, "segments": segs, "audio_stream_used": rng.choice([0, 1])}
    if rng.random() < 0.8:
        data["analysis"] = {"audio_1s": [round(rng.uniform(-60, -5), 1) for _ in range(int(duration) + 1)]}
    return data


def _view_cases(rng):
    out = []
    for case in range(10):
        home = tempfile.mkdtemp(prefix="golden_bridge_")
        try:
            work = os.path.join(home, "工作目录", "索引")
            os.makedirs(work)
            sources = []
            indexes = {}
            for k in range(2):
                source = os.path.join(home, "素材%d.mkv" % k)
                with open(source, "wb") as handle:
                    handle.write(b"x")
                sources.append(source)
                if rng.random() < 0.8:
                    folder = os.path.join(work, "素材%d" % k)
                    os.makedirs(os.path.join(folder, "plans"))
                    data = _index(rng, source, rng.choice([60.0, 120.0]))
                    with open(os.path.join(folder, "index.json"), "w", encoding="utf-8") as handle:
                        json.dump(data, handle, ensure_ascii=False)
                    indexes["素材%d" % k] = data
                    for p in range(rng.randint(0, 3)):
                        plan = {"plan": {rng.choice(["final_render_spans", "refined_spans", "semantic_spans", "other"]):
                                         [[round(rng.uniform(0, 10), 3), round(rng.uniform(11, 50), 3)]]}}
                        path = os.path.join(folder, "plans", "p%d.json" % p)
                        with open(path, "w", encoding="utf-8") as handle:
                            json.dump(plan, handle)
                        stamp = 1_700_000_000 + case * 1000 + k * 100 + p
                        os.utime(path, (stamp, stamp))
            seq_file = os.path.join(home, "工作目录", "pr_sequence.txt")
            text = _sequence_text(rng, sources)
            with open(seq_file, "w", encoding="utf-8") as handle:
                handle.write(text)
            sub_dir = os.path.join(home, "工作目录", "序列字幕")
            settings = {"track_numbers": rng.choice([[], [1], [1, 2], [3]])}
            cache = None
            with mock.patch.object(sync_server, "WORK", work), mock.patch.object(sync_server, "SEQ_FILE", seq_file), \
                    mock.patch.object(sync_server, "SUB_DIR", sub_dir), \
                    mock.patch.object(sync_server, "load_pr_audio_settings", return_value=settings):
                sequence = sync_server.load_sequence()
                if rng.random() < 0.5:
                    import pr_workflow
                    import index as indexer
                    try:
                        tracks = sync_server._selected_transcription_tracks(sequence, settings)
                    except ValueError:
                        tracks = [1]
                    cache = {"schema": "smartcut.sequence-subtitle-cache.v1",
                             "sequence_fingerprint": pr_workflow.sequence_fingerprint(sequence) if rng.random() < 0.8 else "old",
                             "asr_profile_signature": str(indexer.asr_profile().get("signature") or ""),
                             "track_numbers": tracks,
                             "segments": [{"a": round(rng.uniform(0, 80), 2), "b": round(rng.uniform(80, 90), 2),
                                           "text": rng.choice(TEXTS), "db": -20.0, "gap": 0.3} for _ in range(rng.randint(0, 6))]}
                    os.makedirs(sub_dir, exist_ok=True)
                    with open(os.path.join(sub_dir, "序列字幕.json"), "w", encoding="utf-8") as handle:
                        json.dump(cache, handle, ensure_ascii=False)
                view = sync_server.build_view()
                latest = sync_server.find_latest()
                try:
                    selected = sync_server._selected_transcription_tracks(sequence, settings)
                except ValueError as exc:
                    selected = "ValueError: %s" % exc
                try:
                    duration = sync_server._sequence_duration(sequence)
                except ValueError as exc:
                    duration = "ValueError: %s" % exc
            if latest:
                latest = dict(latest)
                latest["index_dir"] = os.path.relpath(latest["index_dir"], home)
                latest["source"] = os.path.relpath(latest["source"], home)
            out.append({"fn": "view", "sequence_text": text.replace(home, "{HOME}"), "indexes": json.loads(json.dumps(indexes).replace(json.dumps(home)[1:-1], "{HOME}")),
                        "plans": _plans_of(work, home), "settings": settings,
                        "cache": json.loads(json.dumps(cache, ensure_ascii=False)) if cache else None,
                        "asr_signature": cache["asr_profile_signature"] if cache else None,
                        "view": json.loads(json.dumps(view, ensure_ascii=False).replace(json.dumps(home)[1:-1], "{HOME}")),
                        "latest": latest, "selected": selected, "duration": duration})
        finally:
            shutil.rmtree(home, ignore_errors=True)
    return out


def _plans_of(work, home):
    rows = []
    for name in sorted(os.listdir(work)):
        folder = os.path.join(work, name, "plans")
        if not os.path.isdir(folder):
            continue
        for file in sorted(os.listdir(folder)):
            path = os.path.join(folder, file)
            with open(path, encoding="utf-8") as handle:
                rows.append({"index": name, "file": file, "mtime": os.path.getmtime(path), "doc": json.load(handle)})
    return rows


def _assemble_cases(rng):
    out = []
    folder = tempfile.mkdtemp(prefix="golden_assemble_")
    media = os.path.join(folder, "src.mkv")
    with open(media, "wb") as handle:
        handle.write(b"x")
    for _ in range(6):
        clips, t = [], 0.0
        for _ in range(rng.randint(1, 4)):
            length = round(rng.uniform(0.5, 4.0), 3)
            src_in = round(rng.uniform(0, 30), 3)
            stretch = rng.choice([1.0, 1.0, 1.25, 0.8])
            clips.append({"kind": "A", "track": rng.choice([1, 2]), "start": round(t, 3), "end": round(t + length, 3),
                          "in": src_in, "out": round(src_in + length * stretch, 3), "name": "a", "path": media})
            t += length + rng.choice([0.0, 0.7])
        sequence = {"head": ["SEQ", "s", "30", "1920x1080", "%.3f" % (t + 1.0)], "clips": clips, "audio": clips, "video": []}
        seeds = {}

        def load(path, stream, start, end):
            key = "%d|%.3f|%.3f" % (stream, start, end)
            seed = abs(hash(key)) % (2 ** 31) or 1
            count = max(1, int(round((end - start) * 16000)))
            seeds[key] = [seed, count]
            return np.asarray(make_pcm(seed, [[count, 30, 2]]), dtype=np.float32) / 32768.0

        tracks = sorted({c["track"] for c in clips})
        import index as indexer
        with mock.patch.object(indexer, "load_audio_window_mono16k", load):
            audio, duration, decoded = sync_server._assemble_sequence_audio(sequence, tracks, log=lambda m: None)
        rows = []
        segments = [(round(rng.uniform(0, duration - 0.5), 3), 0, "字幕") for _ in range(4)]
        simplified = sorted((a, round(min(duration, a + rng.uniform(0.2, 2.0)), 3), text) for a, _, text in segments)
        for position, (start, end, text) in enumerate(simplified):
            i0, i1 = max(0, int(start * 16000)), min(len(audio), int(end * 16000))
            piece = audio[i0:i1]
            rms = float(np.sqrt(np.mean(piece ** 2))) if len(piece) else 0.0
            next_start = simplified[position + 1][0] if position + 1 < len(simplified) else duration
            rows.append({"a": round(float(start), 3), "b": round(float(end), 3), "text": text,
                         "db": round(float(20.0 * np.log10(max(rms, 1e-6))), 1),
                         "gap": round(max(0.0, float(next_start) - float(end)), 3)})
        sequence = json.loads(json.dumps(sequence).replace(json.dumps(media)[1:-1], "{MEDIA}"))
        out.append({"fn": "assemble", "sequence": sequence, "tracks": tracks, "seeds": seeds, "duration": duration,
                    "decoded": decoded, "samples": int(audio.size), "checksum": float(np.abs(audio).astype(np.float64).sum()),
                    "simplified": [list(s) for s in simplified], "cache_rows": rows,
                    "energy": [[db, sync_server._energy_word(db)] for db in (None, -10.0, -20.0, -20.1, -35.0, -35.1, -80.0)]})
    shutil.rmtree(folder, ignore_errors=True)
    return out


class _LLM:
    answers = []
    calls = []

    def __init__(self, base_dir=None, task="editor", **kwargs):
        _LLM.calls.append({"task": task})

    def start(self):
        pass

    def stop(self):
        pass

    def chat(self, system, user, max_tokens=600):
        _LLM.calls.append({"system": system, "user": user, "max_tokens": max_tokens})
        return _LLM.answers.pop(0) if _LLM.answers else ""


def _engine_cases(rng):
    out = []
    for case in range(12):
        clips, t = [], 0.0
        for k in range(rng.randint(1, 4)):
            length = rng.uniform(10, 80)
            src_in = rng.uniform(0, 30)
            segs = []
            s = 0.0
            for _ in range(rng.randint(0, 9)):
                a = round(t + s, 2)
                b = round(a + rng.uniform(0.4, 5.0), 2)
                segs.append({"a": a, "b": b, "text": rng.choice(TEXTS + [""]), "db": rng.choice([None, -18.5]),
                             "gap": rng.choice([None, 0.42]), "level": rng.choice(["", "响", "中"])})
                s += rng.uniform(1, 8)
            clips.append({"index": k + 1, "track": 1, "start": round(t, 3), "end": round(t + length, 3), "in": round(src_in, 3),
                          "out": round(src_in + length, 3), "name": "n", "path": "D:/素材.mkv", "segments": segs})
            t += length
        view = {"ok": True, "clips": clips, "tracks": rng.choice([[], [{"kind": "A", "track": 2, "muted": True}]])}
        all_segs = [s for c in clips for s in c["segments"]]
        ranges = []
        for _ in range(rng.randint(0, 4)):
            if all_segs and rng.random() < 0.7:
                seg = rng.choice(all_segs)
                ranges.append([round(seg["a"] + rng.choice([0.0, 0.3, -0.4]), 2), round(seg["b"] + rng.choice([0.0, 0.5]), 2)])
            else:
                ranges.append([round(rng.uniform(-5, 200), 2), round(rng.uniform(0, 260), 2)])
        answer_kind = rng.random()
        if answer_kind < 0.6:
            answer = "好的：" + json.dumps({"delete_ranges": ranges, "reason": rng.choice(["重复了", "口误", ""])}, ensure_ascii=False)
        elif answer_kind < 0.75:
            answer = json.dumps({"done": True, "reason": "剪完了"}, ensure_ascii=False)
        elif answer_kind < 0.9:
            answer = "不是 JSON"
        else:
            answer = json.dumps({"delete_ranges": "坏的"})
        ratio = rng.choice([0.75, 0.35, 1.0, 0.6])
        settings_text = json.dumps({"keep_ratio": ratio}) if rng.random() < 0.8 else "{bad"
        home = tempfile.mkdtemp(prefix="golden_engine_")
        try:
            os.makedirs(os.path.join(home, "conf"))
            with open(os.path.join(home, "conf", "settings.json"), "w", encoding="utf-8") as handle:
                handle.write(settings_text)
            import ui.llm_bridge
            results = {}
            for fn in ("plan", "step"):
                batches = (len([s for c in clips for s in c["segments"] if str(s.get("text") or "").strip()]) + 119) // 120
                _LLM.answers = [answer] * max(1, batches)
                _LLM.calls = []
                logs = []
                with mock.patch.object(ui.llm_bridge, "LLM", _LLM):
                    result = getattr(pr_engine, fn)(view, home, log=logs.append)
                results[fn] = {"result": result, "calls": list(_LLM.calls), "logs": logs}
        finally:
            shutil.rmtree(home, ignore_errors=True)
        out.append({"fn": "engine", "view": view, "answer": answer, "settings": settings_text, **results})
    out.append({"fn": "engine_bad", "plan": pr_engine.plan({"ok": False}, "."), "step": pr_engine.step({"ok": True, "clips": []}, "."),
                "empty": pr_engine.plan({"ok": True, "clips": [{"segments": []}]}, ".")})
    return out


def cases():
    rng = random.Random(6060)
    return _view_cases(rng) + _assemble_cases(rng) + _engine_cases(rng)
