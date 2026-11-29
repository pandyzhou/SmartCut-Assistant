# -*- coding: utf-8 -*-
"""Reference outputs of edit_plan.py: canonical JSON, hashes, plans and artifact files."""
from __future__ import annotations

import copy
import os
import tempfile
from unittest import mock

import autocut
import edit_plan

NAME = "edit_plan"

VALUES = [
    None, True, False, 0, 1, -1, 2 ** 53 + 1, 0.0, -0.0, 0.1 + 0.2, 1e-10,
    1.23456789049, 1.2345678905, -2.5e-10, 1e16, 123456.0000000004, "", "中文",
    "a\"b\\c\n\u2028", [], {}, [1, 2.0, "3", None, [0.30000000000000004]],
    {"b": 1, "a": 2, "B": 3, "中": 4, "_": 5, "a1": 6, "a10": 7, "a2": 8},
    {"nested": {"z": [{"y": 0.1 + 0.7}, {"x": True}], "list": [3, 2, 1]}},
    {"1": "a", "10": "b", "2": "c"},
]

SOURCE = {
    "path": "D:\\录像\\素材 01.mkv", "size": 123456789,
    "mtime_ns": 1764400000123456789,
    "sha256": "ab" * 32, "algorithm": "sha256",
}

VERSIONS = {
    "analyze": "INDEX-V2", "writer": "SCRIPT-V2", "editor": "CUT-V3",
    "boundary": "BOUNDARY-V2", "director": "REVIEW-V4",
    "transition": "TRANSITION-V3", "renderer": "RENDER-V3",
    "finalize": "FINAL-V2",
}


def _config():
    conf = copy.deepcopy(autocut.DEFAULT_CONF)
    conf.setdefault("render", {})["scale"] = "1920:-2"
    conf["keep_ratio"] = 0.75
    return conf


def _spans(seed):
    rows = []
    t = 0.37 * seed
    for i in range(7):
        start = t + i * 3.1 + 0.1 * (i % 3)
        end = start + 1.0 / 3.0 + i * 0.7
        rows.append([start, end])
    rows.append([5.0])           # too short, skipped
    rows.append((1e-10, 2e-10))  # rounds to [0.0, 0.0]
    return rows


def cases():
    out = []
    for value in VALUES:
        out.append({"fn": "canonical", "value": value,
                    "text": edit_plan.canonical_bytes(value).decode("utf-8"),
                    "sha": edit_plan.sha256_value(value)})
    out.append({"fn": "config_fingerprint", "config": _config(),
                "result": edit_plan.config_fingerprint(_config())})
    out.append({"fn": "config_fingerprint", "config": None,
                "result": edit_plan.config_fingerprint(None)})

    plans = []
    variants = [
        dict(mode="gameplay", level="medium", config=_config(),
             semantic_spans=_spans(1), versions=VERSIONS,
             evidence={"index_schema": {"name": "smartcut.material-index", "version": 2},
                       "editor": {"candidate_count": 12}}),
        dict(mode="general", level="heavy"),
        dict(mode="gameplay", level="light", config={"a": 1.0000000001},
             semantic_spans=_spans(2), refined_spans=_spans(3),
             director_modifications=[{"source": "x", "gained_seconds": 0.1 + 0.2}],
             final_render_spans=_spans(4), evidence={"轮次": [1, 2.5]},
             versions={"editor": "CUT-DOTNET-RULES-V1"}),
    ]
    for kwargs in variants:
        plan = edit_plan.build_plan(source=SOURCE, **kwargs)
        args = dict(kwargs)
        out.append({"fn": "build_plan", "source": SOURCE, "args": args, "plan": plan})
        plans.append(plan)

    base = plans[0]
    step1 = edit_plan.extend_plan(base, refined_spans=_spans(5),
                                  evidence={**base["evidence"], "boundary": {"words": 3}})
    out.append({"fn": "extend_plan", "plan": base,
                "changes": {"refined_spans": _spans(5),
                            "evidence": {**base["evidence"], "boundary": {"words": 3}}},
                "result": step1})
    step2 = edit_plan.extend_plan(step1, final_render_spans=_spans(6),
                                  director_modifications=[])
    out.append({"fn": "extend_plan", "plan": step1,
                "changes": {"final_render_spans": _spans(6), "director_modifications": []},
                "result": step2})
    sparse = {"mode": None, "plan_sha256": "x"}
    out.append({"fn": "extend_plan", "plan": sparse, "changes": {"versions": {"b": 2}},
                "result": edit_plan.extend_plan(sparse, versions={"b": 2})})
    try:
        edit_plan.extend_plan(base, mode="x", source={})
        error = ""
    except ValueError as exc:
        error = str(exc)
    out.append({"fn": "extend_plan_error", "plan": base, "changes": {"mode": "x", "source": {}},
                "error": error})

    index_dir = "C:\\SmartCut\\工作目录\\索引\\素材 01"
    for stage in ("editor", "transition", "a/b c", "中文阶段", "", "x.y", "Ⅻ²", "re-do_1"):
        out.append({"fn": "artifact_path", "index_dir": index_dir, "stage": stage,
                    "plan": step2,
                    "result": edit_plan.artifact_path(index_dir, stage, step2)})

    with tempfile.TemporaryDirectory() as folder:
        for stage, plan, task in (("editor", base, "PR-abc-1"), ("transition", step2, None)):
            with mock.patch.object(edit_plan.time, "time", return_value=1764400000.1234567):
                path = edit_plan.write_artifact(folder, stage, plan, task)
            with open(path, encoding="utf-8", newline="") as handle:
                text = handle.read()
            out.append({"fn": "write_artifact", "stage": stage, "plan": plan, "task_id": task,
                        "created_at_unix": 1764400000.1234567,
                        "name": os.path.relpath(path, folder), "text": text})

    media = os.path.join(os.environ.get("SMARTCUT_GOLDEN_OUT") or "", "media")
    if os.path.isdir(media):
        names = [name for name in sorted(os.listdir(media))
                 if os.path.isfile(os.path.join(media, name))]
        for name in names[:3]:
            info = edit_plan.source_fingerprint(os.path.join(media, name))
            out.append({"fn": "source_fingerprint", "name": name,
                        "size": info["size"], "sha256": info["sha256"],
                        "algorithm": info["algorithm"]})
    return out
