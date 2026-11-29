# -*- coding: utf-8 -*-
"""Reference outputs of coords.py: thresholds, grades and the seam matrix."""
from __future__ import annotations

import random

import coords

NAME = "coords"

GRADE_VALUES = [0, 0.0, 4.9, 5.0, 5.0000001, 7.5, 10.0, 10.0001, -6.0, 499.9, 500, 1000.0,
                1000.1, 21.4, 21.40001, None, "x", "3.5", True, False, [], 1e300]


def _axis_types(rows):
    types = {}
    for row in rows:
        for axis in row.get("requires") or []:
            types.setdefault(axis, "number")
        for cond in row.get("when") or []:
            value = cond.get("value")
            if isinstance(value, bool):
                types[cond["axis"]] = "bool"
            elif isinstance(value, str):
                types[cond["axis"]] = "str"
    return types


def _state(rng, types, rows):
    state = {}
    if rng.random() < 0.6 and rows:
        for axis in rng.choice(rows).get("requires") or []:
            state[axis] = None
    for axis in rng.sample(sorted(types), rng.randint(0, len(types))):
        state[axis] = None
    for axis in list(state):
        kind = types.get(axis, "number")
        roll = rng.random()
        if roll < 0.04:
            state[axis] = rng.choice([None, "x", [1]])
        elif kind == "bool":
            state[axis] = rng.random() < 0.5
        elif kind == "str":
            state[axis] = rng.choice(["ok", "edge", "over"])
        else:
            state[axis] = rng.choice([0, 1.0, 2.5, 4.99, 5.0, 5.01, 9.9, 10.0, 15.0, 20.0, 40.0,
                                      80.0, 250.0, 499.0, 500.0, 501.0, 1000.0, -45.0, -42.0,
                                      -50.0, round(rng.uniform(-60.0, 1200.0), 2)])
    return state


def cases():
    rng = random.Random(20261130)
    rows = coords.matrix().get("rows") or []
    out = [{"fn": "matrix_rows", "result": rows},
           {"fn": "thresholds", "result": coords.thresholds()}]
    for value in GRADE_VALUES:
        for center in (5.0, 500.0, 10.7):
            for factor in (None, 1.5, 3.0):
                out.append({"fn": "grade", "value": value, "center": center,
                            "edge_factor": factor,
                            "result": coords.grade(value, center, factor)})
        for p90 in (None, 0, 8.0):
            out.append({"fn": "jump_grade", "value": value, "p90": p90,
                        "result": coords.jump_grade(value, p90)})
    choices = ["ok", "edge", "over", "", None]
    for _ in range(100):
        grades = [rng.choice(choices) for _ in range(rng.randint(0, 4))]
        out.append({"fn": "combine", "grades": grades, "result": coords.combine(*grades)})
    for _ in range(200):
        args = [rng.choice(GRADE_VALUES) for _ in range(3)]
        left, right = rng.random() < 0.2, rng.random() < 0.2
        out.append({"fn": "grade_seam", "args": args, "left": left, "right": right,
                    "result": list(coords.grade_seam(*args, left_silent=left, right_silent=right))})
    for grade in ("ok", "edge", "over", "x", None):
        out.append({"fn": "label", "grade": grade, "result": coords.label(grade)})
        out.append({"fn": "score_of", "grade": grade, "result": coords.score_of(grade)})
    types = _axis_types(rows)
    for _ in range(1500):
        state = _state(rng, types, rows)
        out.append({"fn": "judge", "state": state, "result": coords.judge(state, rows)})
    return out
