# -*- coding: utf-8 -*-
"""Reference outputs of export_xml.build_xml (the FCP7 XML timeline Premiere can import)."""
from __future__ import annotations

import os
import random
import tempfile
from unittest import mock

import export_xml

NAME = "fcpxml"


def _keeps(seed):
    rng = random.Random(seed)
    t = rng.uniform(0, 3)
    rows = []
    for _ in range(12):
        start = t + rng.uniform(0.1, 4.0)
        end = start + rng.choice([0.005, 1 / 120, 0.5 / 60, rng.uniform(0.2, 9.0)])
        rows.append((start, end))
        t = end
    return rows


JOBS = [
    ("D:\\录像\\素材 01.mkv", [(0.0, 8.0), (250.69, 258.69), (505.5, 513.5)], 561.87, "SmartCut 小样", 1),
    ("D:\\录像\\a&b <c>.mp4", _keeps(1), 120.0, "SmartCut 剪辑", 2),
    ("C:/Users/某人/Videos/实况 #3 (完整版).mkv", _keeps(2), 75.3, "名字 & <测试>", 4),
    ("E:\\x.mov", [(1.0, 1.0), (2.0, 1.5), (3.0, 3.004)], 10.0, "空", 3),
    ("relative\\clip.mp4", [], 0.0, "没有片段", 1),
]


def cases():
    out = []
    with tempfile.TemporaryDirectory() as folder:
        for number, (src, keeps, duration, name, audio_count) in enumerate(JOBS):
            path = os.path.join(folder, "t%d.xml" % number)
            with mock.patch.object(export_xml, "_audio_stream_count", return_value=audio_count):
                export_xml.build_xml(src, keeps, path, duration, name=name)
            with open(path, encoding="utf-8", newline="") as handle:
                text = handle.read()
            out.append({"fn": "build_xml", "src": src, "keeps": [list(k) for k in keeps],
                        "media_duration": duration, "name": name,
                        "audio_count": audio_count, "text": text})
    for value in ("D:\\录像\\a b.mkv", "C:/x/~y_z-1.2:3", "100%&?#=+,;@!$'()*[]"):
        out.append({"fn": "path_url", "value": value, "result": export_xml._path_url(value)})
    return out
