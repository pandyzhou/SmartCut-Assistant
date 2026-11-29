# -*- coding: utf-8 -*-
"""Reference outputs of cut_strength.py."""
from __future__ import annotations

import cut_strength

NAME = "cut_strength"

VALUES = [
    None, True, False, 0, 0.0, -1, -0.5, 0.1, 0.149, 0.15, 0.151, 0.2, 0.3,
    0.33, 0.4, 0.401, 0.405, 0.41, 0.45, 0.5, 0.55, 0.59, 0.595, 0.6, 0.65,
    0.7, 0.745, 0.75, 0.755, 0.8, 0.84, 0.845, 0.85, 0.9, 0.95, 0.999, 1,
    1.0, 1.0000001, 1.5, 2, 14, 15, 40, 40.5, 59, 59.5, 60, 74.5, 75, 84,
    84.5, 85, 99.5, 100, 100.5, 150, 1e9, "0.45", " 45 ", "75", "abc", "",
    "nan", "inf", "-inf", "1e2", "1_0", [], {}, [0.5],
]

FALLBACKS = [None, 0.5, 80, "0.3"]

SETTINGS = [
    {}, {"keep_ratio": 0.6}, {"keep_ratio": "60"}, {"keep_ratio": 45},
    {"keep_ratio": None, "cut_level": "heavy"}, {"cut_level": "LIGHT"},
    {"cut_level": "medium"}, {"cut_level": "unknown"}, {"cut_level": 1},
    {"cut_level": ""}, {"keep_ratio": "abc"}, {"keep_ratio": False},
    {"keep_ratio": 0.3, "cut_level": "light"}, "not a dict", None, [],
]


def cases():
    values = (list(VALUES) + [i / 1000 for i in range(0, 1101)]
              + list(range(0, 151)))
    out = []
    for value in values:
        for fallback in FALLBACKS:
            out.append({"fn": "normalize_ratio", "value": value,
                        "fallback": fallback,
                        "result": cut_strength.normalize_ratio(
                            value, fallback=fallback)})
        out.append({"fn": "percent", "value": value,
                    "result": cut_strength.percent(value)})
        out.append({"fn": "level_for_ratio", "value": value,
                    "result": cut_strength.level_for_ratio(value)})
        out.append({"fn": "no_dialogue_gap_seconds", "value": value,
                    "result": cut_strength.no_dialogue_gap_seconds(value)})
        out.append({"fn": "describe", "value": value,
                    "result": cut_strength.describe(value)})
    for settings in SETTINGS:
        for fallback in FALLBACKS:
            out.append({"fn": "ratio_from_settings", "settings": settings,
                        "fallback": fallback,
                        "result": cut_strength.ratio_from_settings(
                            settings, fallback=fallback)})
    return out
