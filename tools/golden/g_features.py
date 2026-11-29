# -*- coding: utf-8 -*-
"""Reference outputs of completeness.compute / score_sentence and index.seg_feature_rows."""
from __future__ import annotations

import random

import completeness
import index

NAME = "features"

PIECES = ["我们", "然后", "就是", "那个", "这个", "因为", "所以", "但是", "的话", "或者说", "也就是", "对", "嗯", "那",
          "做好了", "合成", "吧", "呢", "啊", "的", "矿石", "机器", "接着", "还有", "另外", "x", "ok"]
ENDS = ["", "", "。", "！", "？", "…", "!", "?", "，", "、", "；", ",", "」", "』", "”", "。」", "  "]


def _text(rng):
    body = "".join(rng.choice(PIECES) for _ in range(rng.randint(0, 6)))
    return rng.choice(["", " "]) + body + rng.choice(ENDS)


def cases():
    rng = random.Random(20261204)
    out = []
    for _ in range(400):
        texts = [_text(rng) for _ in range(rng.randint(0, 8))]
        scores, flags = completeness.compute({"segments": [[0, 1, t] for t in texts]})
        out.append({"fn": "complete", "texts": texts, "scores": scores, "flags": flags,
                    "raw": [completeness.score_sentence(t, texts[i + 1] if i + 1 < len(texts) else "")
                            for i, t in enumerate(texts)]})
    for _ in range(300):
        duration = rng.choice([0.0, 1.0, 37.5, 600.0, rng.uniform(1, 3000)])
        diffs = [rng.random() * rng.choice([0.1, 1.0]) for _ in range(rng.choice([0, 1, 5, 40, 300]))]
        audio = [round(rng.uniform(-90, -5), 1) for _ in range(rng.choice([0, 1, 7, 60, 600]))]
        segs = []
        for _ in range(rng.randint(0, 10)):
            a = rng.uniform(-1, max(1.0, duration))
            segs.append((a, a + rng.choice([0.0, 0.3, 2.0, 15.0, rng.uniform(0, 60)]), "x"))
        out.append({"fn": "seg_feat", "segs": [list(s[:2]) for s in segs], "diffs": diffs, "audio": audio,
                    "duration": duration, "result": index.seg_feature_rows(segs, diffs, audio, duration)})
    return out
