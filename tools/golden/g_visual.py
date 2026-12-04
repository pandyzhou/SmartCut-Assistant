# -*- coding: utf-8 -*-
"""Golden cases for the director's visual review (visual_critic).

Pictures are made from a small recipe (fill, gradient, rectangles, a horizontal shift and
integer hash noise) that the C# test rebuilds byte for byte. For every picture the grey
image, the 32×18 area resize, the Canny edges and frame_features are recorded; then
frame_distance between pairs, select_nodes on random indexes, and review_video with the
frame extraction replaced by recipe pictures (analyze_node, the cross-node duplicate check
and the report's verdict).
"""
from __future__ import annotations

import hashlib
import random
import tempfile
import shutil
from unittest import mock

import cv2
import numpy as np

import llm_gateway
import visual_critic

NAME = "visual"


def make_image(recipe):
    """The recipe picture as an H×W×3 BGR uint8 array."""
    w, h = int(recipe["w"]), int(recipe["h"])
    img = np.zeros((h, w, 3), dtype=np.int64)
    img[:, :, :] = np.asarray(recipe["fill"], dtype=np.int64)
    grad = recipe.get("grad")
    if grad:
        axis, strength = int(grad[0]), int(grad[1])
        if axis == 0:
            ramp = (np.arange(w, dtype=np.int64) * strength) // w
            img += ramp[None, :, None]
        else:
            ramp = (np.arange(h, dtype=np.int64) * strength) // h
            img += ramp[:, None, None]
    for x0, y0, x1, y1, b, g, r in recipe.get("rects") or []:
        img[y0:y1, x0:x1, :] = (b, g, r)
    shift = int(recipe.get("shift") or 0)
    if shift:
        img = np.roll(img, shift, axis=1)
    noise = recipe.get("noise")
    if noise:
        seed, amp = int(noise[0]), int(noise[1])
        idx = np.arange(h * w * 3, dtype=np.uint64)
        v = (idx * np.uint64(2654435761) + np.uint64(seed * 40503 + 12345)) & np.uint64(0xFFFFFFFF)
        n = ((v >> np.uint64(16)) % np.uint64(2 * amp + 1)).astype(np.int64) - amp
        img += n.reshape(h, w, 3)
    return np.clip(img, 0, 255).astype(np.uint8)


def _scene(rng, w, h):
    rects = []
    for _ in range(rng.randint(3, 14)):
        x0, y0 = rng.randrange(0, w - 4), rng.randrange(0, h - 4)
        x1, y1 = min(w, x0 + rng.randint(3, w // 2)), min(h, y0 + rng.randint(3, h // 2))
        rects.append([x0, y0, x1, y1, rng.randrange(256), rng.randrange(256), rng.randrange(256)])
    return {"w": w, "h": h, "fill": [rng.randrange(256) for _ in range(3)],
            "grad": [rng.randint(0, 1), rng.randint(-80, 120)] if rng.random() < 0.6 else None,
            "rects": rects, "shift": 0,
            "noise": [rng.randint(1, 10 ** 6), rng.choice([0, 2, 6, 14, 30])]}


def _ui(rng, w, h):
    rects = []
    base = rng.randint(10, 60)
    for _ in range(rng.randint(10, 30)):
        x0, y0 = rng.randrange(0, w - 10), rng.randrange(0, h - 4)
        if rng.random() < 0.5:
            rects.append([x0, y0, min(w, x0 + rng.randint(8, 120)), min(h, y0 + rng.randint(1, 3)), 220, 220, 220])
        else:
            rects.append([x0, y0, min(w, x0 + rng.randint(1, 3)), min(h, y0 + rng.randint(8, 60)), 200, 200, 210])
    return {"w": w, "h": h, "fill": [base, base, base + 5], "grad": None, "rects": rects, "shift": 0,
            "noise": [rng.randint(1, 10 ** 6), 2]}


def _dark(rng, w, h):
    v = rng.randint(0, 9)
    return {"w": w, "h": h, "fill": [v, v, v], "grad": None, "rects": [], "shift": 0,
            "noise": [rng.randint(1, 10 ** 6), rng.choice([0, 1, 3])]}


def _flat(rng, w, h):
    return {"w": w, "h": h, "fill": [rng.randrange(256) for _ in range(3)], "grad": None,
            "rects": [], "shift": 0, "noise": [rng.randint(1, 10 ** 6), rng.choice([0, 1])]}


def _variant(rng, recipe):
    out = dict(recipe)
    out["shift"] = rng.choice([0, 1, 2, 3, -2])
    if out.get("noise"):
        out["noise"] = [rng.randint(1, 10 ** 6), out["noise"][1]]
    return out


def _sha(array):
    return hashlib.sha1(np.ascontiguousarray(array).tobytes()).hexdigest()


def _picture_cases(rng):
    sizes = [(384, 216)] * 6 + [(384, 164), (384, 240), (384, 288), (100, 57), (64, 36)]
    recipes = {}
    for k in range(34):
        w, h = rng.choice(sizes)
        kind = rng.choice(["scene", "scene", "scene", "ui", "dark", "flat"])
        recipe = {"scene": _scene, "ui": _ui, "dark": _dark, "flat": _flat}[kind](rng, w, h)
        recipes["img%02d" % k] = recipe
        if kind in ("scene", "ui") and rng.random() < 0.6:
            recipes["img%02dv" % k] = _variant(rng, recipe)
    out = []
    for key, recipe in recipes.items():
        image = make_image(recipe)
        gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
        small = cv2.resize(gray, (32, 18), interpolation=cv2.INTER_AREA)
        edges = cv2.Canny(gray, 80, 160)
        with mock.patch.object(np, "fromfile", lambda path, dtype=None: path), \
                mock.patch.object(cv2, "imdecode", lambda buf, flag: image):
            f = visual_critic.frame_features("x")
        out.append({"fn": "picture", "key": key, "recipe": recipe,
                    "gray_sha": _sha(gray), "gray_sum": int(gray.astype(np.int64).sum()),
                    "small": small.ravel().tolist(), "edge_count": int((edges > 0).sum()),
                    "edge_sha": _sha(edges),
                    "features": {k: float(f[k]) for k in ("brightness", "dark_ratio", "bright_ratio",
                                                          "edge_density", "entropy", "contrast")},
                    "hist_sum": float(f["hist"].astype(np.float64).sum()),
                    "hist_sha": _sha(f["hist"].astype("<f4")), "small_sha": _sha(f["small"].astype("<f4"))})
    keys = sorted(recipes)
    feats = _features_of(recipes)
    for _ in range(60):
        a, b = rng.choice(keys), rng.choice(keys)
        if rng.random() < 0.3 and a + "v" in recipes:
            b = a + "v"
        out.append({"fn": "distance", "a": a, "b": b,
                    "distance": visual_critic.frame_distance(feats(a), feats(b))})
    return recipes, out


def _features_of(recipes):
    cache = {}

    def features(path):
        if path not in recipes:
            raise ValueError("无法读取帧：%s" % path)
        if path not in cache:
            image = make_image(recipes[path])
            with mock.patch.object(np, "fromfile", lambda p, dtype=None: p), \
                    mock.patch.object(cv2, "imdecode", lambda buf, flag: image):
                cache[path] = visual_critic.frame_features.__original__(path)
        return cache[path]
    return features


def _index(rng):
    duration = rng.choice([90.0, 240.0, 600.0])
    texts = ["哈喽大家好", "今天我们要做火箭", "这里先挖一下矿", "终于做出来了", "下期再见", "我靠这个好难",
             "继续往前走", "好了搞定", "看看这个箱子", "准备上第三章", ""]
    segs = []
    t = rng.uniform(0.0, 4.0)
    while t < duration - 3.0:
        length = rng.uniform(0.8, 5.0)
        segs.append([round(t, 3), round(min(duration, t + length), 3), rng.choice(texts[:-1])])
        t += length + rng.uniform(0.2, 12.0)
    data = {"duration": duration, "segments": segs}
    if rng.random() < 0.6:
        data["script"] = {"sections": [{"start": round(rng.uniform(0, duration), 3),
                                        "title": rng.choice(["开局", "挖矿", None, "收尾"])}
                                       for _ in range(rng.randint(0, 5))]}
    if rng.random() < 0.5:
        data["scores"] = [round(rng.random(), 4) for _ in segs]
    spans = []
    t = rng.uniform(0, 5)
    while t < duration - 2:
        length = rng.uniform(1.0, 20.0)
        spans.append([round(t, 3), round(min(duration, t + length), 3)])
        t += length + rng.choice([0.0, 0.3, 2.0, 9.0, 15.0])
    return data, spans


def _select_cases(rng):
    out = []
    for _ in range(40):
        data, spans = _index(rng)
        api = rng.random() < 0.3
        scores = None
        if rng.random() < 0.3:
            scores = [round(rng.random(), 4) for _ in data["segments"]]
            if rng.random() < 0.3:
                scores = scores[:-1]
        max_nodes = rng.choice([18, 6, 1, 40])
        use_spans = spans if rng.random() < 0.85 else None
        with mock.patch.object(llm_gateway, "api_enabled", return_value=api):
            nodes = visual_critic.select_nodes(data, spans=use_spans, sentence_scores=scores, max_nodes=max_nodes)
        out.append({"fn": "select", "data": data, "spans": use_spans, "scores": scores, "api": api,
                    "max_nodes": max_nodes, "nodes": nodes})
    return out


def _review_cases(rng, recipes):
    keys = sorted(recipes)
    out = []
    for _ in range(14):
        data, spans = _index(rng)
        max_nodes = rng.choice([18, 8])
        assigned = {}

        def extract(video, node, cache_dir, width=384):
            pick = rng.random()
            if pick < 0.15:
                base = rng.choice(keys)
                triple = [base, base, base]                       # static
            elif pick < 0.3:
                base = rng.choice([k for k in keys if k + "v" in recipes] or keys)
                triple = [base, base + "v" if base + "v" in recipes else base, base]
            elif pick < 0.36:
                triple = [rng.choice(keys), "missing", rng.choice(keys)]
            else:
                triple = [rng.choice(keys) for _ in range(3)]
            assigned[node["id"]] = triple
            return triple

        folder = tempfile.mkdtemp(prefix="golden_visual_")
        try:
            with mock.patch.object(llm_gateway, "api_enabled", return_value=False), \
                    mock.patch.object(visual_critic, "extract_node_frames", extract), \
                    mock.patch.object(visual_critic, "frame_features", _features_of(recipes)), \
                    mock.patch.object(visual_critic, "vlm_available", return_value=False):
                report = visual_critic.review_video("src.mkv", data, spans=spans, output_dir=folder,
                                                    max_nodes=max_nodes)
        finally:
            shutil.rmtree(folder, ignore_errors=True)
        report.pop("elapsed_seconds", None)
        out.append({"fn": "review", "data": data, "spans": spans, "max_nodes": max_nodes,
                    "frames": assigned, "report": report})
    return out


def _prepare_cases(rng, reviews):
    out = []
    for case in reviews:
        report, directives = visual_critic_prepare(case["report"])
        out.append({"fn": "prepare", "report": case["report"], "prepared": report, "directives": directives})
    return out


def visual_critic_prepare(report):
    from autopilot import _WorkflowRun
    return _WorkflowRun.prepare_visual_report(report)


def cases():
    visual_critic.frame_features.__original__ = visual_critic.frame_features
    rng = random.Random(4242)
    recipes, pictures = _picture_cases(rng)
    reviews = _review_cases(rng, recipes)
    out = pictures + _select_cases(rng) + reviews + _prepare_cases(rng, reviews)
    out.append({"fn": "recipes", "recipes": recipes})
    return out
