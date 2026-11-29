# -*- coding: utf-8 -*-
"""Reference outputs of pr_workflow.py and sync_server.load_sequence."""
from __future__ import annotations

import os
import random
import tempfile

import pr_workflow
import sync_server

NAME = "pr_workflow"

FIXED_ROWS = [
    [[0.0, 4.0], [5.0, 5.033], [6.0, 10.0]],
    [[0.0, 4.0], [4.035, 8.0]],
    [],
    [[1.0, 1.0]],
    [[2.0, 1.0]],
    [[0.0, 0.1]],
    [[0.0, 0.0999]],
    [[0.0, 1.0], [1.04, 2.0]],
    [[0.0, 1.0], [1.0400001, 2.0]],
    [[5.0, 6.0], [1.0, 2.0]],
    [[0.0, 1.0, 99.0]],
    [[3.0]],
    [[0.0, 10.0], [2.0, 3.0]],
    [[0.1, 0.2], [0.2, 0.30000000000000004]],
]

FIXED_CLIPS = [
    ([{"start": 0.0, "end": 10.0, "in": 0.0, "out": 10.0}],
     [[0.0, 4.0], [5.0, 5.033], [6.0, 10.0]]),
    ([{"start": 0.0, "end": 10.0, "in": 0.0, "out": 10.0},
      {"start": 10.0, "end": 20.0, "in": 15.0, "out": 25.0}],
     [[0.0, 4.0], [6.0, 18.0], [20.0, 25.0]]),
]

SEQUENCE_TEXTS = [
    "",
    "\n\n   \n",
    "SEQ|序列 01|3|4|123.456\n"
    "PROJECT|C:\\工程\\a.prproj\n"
    "TRACK|V|1|0\nTRACK|A|1|1\nTRACK|A|2|\nTRACK|A|3\n"
    "V|1|0.000|10.000|5.000|15.000|clip.mp4|C:\\media\\clip.mp4\n"
    "A|1|0.000|10.000|5.000|15.000|clip.mp4|C:\\media\\clip.mp4\n"
    "A|2|0.000|10.000|5.000|15.000|clip.mp4|C:\\media\\clip.mp4\n",
    "SEQ|seq|1|1|10\r\nV|1|0|5|0|5|a|C:/a.mp4\r\n\r\nV|1|5|10|7|12|a|C:/a.mp4\r\n",
    "SEQ|weird\nTRACK|A|x|1\nTRACK|A| 2 |1\nV|one|0|1|0|1|n|p\n"
    "V|1|0|1|0|1|n\nX|1|0|1|0|1|n|p\nV|1|0|1|0|1|name|path|extra\n"
    "A|+3|1_0|2e1|.5|5.|n|p\nPROJECT\nPROJECT|D:\\p.prproj|ignored\n",
    "SEQ|tabs\t|1\x0bV|1|0|1|0|1|n|p\u2028A|1|0|1|0|1|n|p\x85TRACK|V|1|1",
    "  SEQ|leading space|1\nV|1| 1.5 |2|0|1|n|p\n",
    "\ufeffSEQ|bom|1\nV|1|0|1|0|1|n|C:\\x.mp4\n",
    "SEQ\n",
    "only one line",
    "SEQ|lone cr|1\rV|1|0|2|0|2|n|C:\\cr.mp4\rTRACK|A|1|0",
]

FINGERPRINT_SEQUENCES = [
    None,
    {},
    {"name": "seq", "tracks": [],
     "clips": [{"kind": "V", "track": 1, "start": 0, "end": 10, "in": 0,
                "out": 10, "path": "C:/source.mp4"}]},
    {"name": "seq", "tracks": [],
     "clips": [{"kind": "V", "track": 1, "start": 0, "end": 8, "in": 0,
                "out": 8, "path": "C:/source.mp4"}]},
    {"name": '名字 "quoted" \\ back\ttab 😀\x7f', "project_path": "D:\\工程\\Proj.PRPROJ",
     "tracks": [{"kind": "V", "track": 1, "muted": None},
                {"kind": "A", "track": 2, "muted": True},
                {"kind": "A", "track": 3, "muted": False}],
     "clips": [{"kind": "V", "track": 1, "start": 1 / 3, "end": 1e-7,
                "in": 123456.123456789, "out": 1e17,
                "path": "c:/Users/张三/../李四/./Clip.MP4"},
               {"kind": "A", "track": 2, "start": 0.1 + 0.2, "end": 2.5e-6,
                "in": -0.0, "out": 5e-7, "path": "relative\\clip.mp4"}]},
    {"name": "", "project_path": "",
     "tracks": [{"kind": "A", "track": 1}], "clips": [{"kind": "A", "track": 1}]},
]


def _random_rows(rng):
    rows = []
    for _ in range(rng.randint(0, 12)):
        start = round(rng.uniform(0.0, 120.0), rng.choice([0, 1, 2, 3, 6]))
        length = rng.choice([-0.5, 0.0, 0.03, 0.04, 0.05, 0.099, 0.1, 0.101,
                             round(rng.uniform(0.1, 15.0), 3)])
        rows.append([start, start + length])
    return rows


def _random_clips(rng):
    clips = []
    t = rng.choice([0.0, 12.5, 3600.0])
    src = round(rng.uniform(0.0, 30.0), 3)
    for _ in range(rng.randint(1, 4)):
        length = round(rng.uniform(0.5, 40.0), 3)
        clips.append({"start": t, "end": round(t + length, 3),
                      "in": src, "out": round(src + length, 3)})
        t = round(t + length + rng.choice([0.0, 0.0, 1.0]), 3)
        src = round(src + length + rng.choice([0.0, 0.5, 5.0]), 3)
    lo = min(clip["in"] for clip in clips)
    hi = max(clip["out"] for clip in clips)
    keep = []
    for _ in range(rng.randint(0, 10)):
        a = round(rng.uniform(lo - 1.0, hi), 3)
        keep.append([a, round(a + rng.uniform(0.0, 12.0), 3)])
    return clips, keep


def _load_sequence(text):
    handle, path = tempfile.mkstemp(suffix=".txt")
    os.close(handle)
    try:
        with open(path, "w", encoding="utf-8", newline="") as out:
            out.write(text)
        saved = sync_server.SEQ_FILE
        sync_server.SEQ_FILE = path
        try:
            return sync_server.load_sequence()
        finally:
            sync_server.SEQ_FILE = saved
    finally:
        os.remove(path)


def cases():
    rng = random.Random(20261129)
    out = []
    for rows in FIXED_ROWS + [_random_rows(rng) for _ in range(300)]:
        out.append({"fn": "canonical_keep_spans", "rows": rows,
                    "normalized": pr_workflow._normalized_spans(rows),
                    "result": pr_workflow.canonical_keep_spans(rows)})
    for clips, keep in FIXED_CLIPS + [_random_clips(rng) for _ in range(200)]:
        ranges = pr_workflow.delete_ranges_from_keep(clips, keep)
        out.append({"fn": "delete_ranges_from_keep", "clips": clips,
                    "keep": keep, "result": ranges})
        out.append({"fn": "operations_for_ranges", "ranges": ranges,
                    "clips": clips,
                    "result": pr_workflow.operations_for_ranges(ranges, clips)})
    clips = [{"start": 10.0, "end": 20.0, "in": 15.0, "out": 25.0}]
    ranges = [{"start": 10.0, "end": 12.0, "expected": 2.0, "clip": 0}]
    out.append({"fn": "operations_for_ranges", "ranges": ranges, "clips": clips,
                "result": pr_workflow.operations_for_ranges(ranges, clips)})
    cwd = os.getcwd()
    for sequence in FINGERPRINT_SEQUENCES:
        out.append({"fn": "sequence_fingerprint", "sequence": sequence,
                    "cwd": cwd,
                    "result": pr_workflow.sequence_fingerprint(sequence)})
    for text in SEQUENCE_TEXTS:
        parsed = _load_sequence(text)
        out.append({"fn": "load_sequence", "text": text, "cwd": cwd,
                    "result": parsed,
                    "fingerprint": (pr_workflow.sequence_fingerprint(parsed)
                                    if parsed is not None else None)})
    return out
