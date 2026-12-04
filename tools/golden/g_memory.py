# -*- coding: utf-8 -*-
"""Golden cases for the director's long-term memory.

director_memory_store.DirectorMemoryStore runs random operation sequences (observations,
rewards and penalties, lifecycle moves, relations, queries) on a fresh SQLite file with a
counting clock; every result and the full table contents after each step are recorded.
Then autopilot's learning helpers run on a stand-in run object: compile_learning_guidance,
build_director_debrief, record_director_learning, _learning_audio_guard,
_memory_matches_render_failure and reinforce_director_learning.
"""
from __future__ import annotations

import random
import shutil
import tempfile
from unittest import mock

import director_memory_store as dms
from autopilot import _WorkflowRun as Run

NAME = "memory"

MODES = ["gameplay", "general", "Gameplay", "bad mode"]
TYPES = ["game_recording", "general_video"]
ROLES = ["director", "boundary", "editor", "renderer", "writer", "analyst", "nobody"]
CATEGORIES = ["fact", "hard_rule", "boundary_rule", "continuity_rule", "style", "editing_habit"]
SUMMARIES = ["真实音频扩边后通过导演复审", "成组修复文字接缝后通过视听复审", "多模态导演通过的证据组合",
             "  多个   空格  的摘要 ", ""]
POLICIES = ["manual", "validated_only", "automatic", None]


class _Clock:
    def __init__(self):
        self.tick = 0

    def __call__(self):
        self.tick += 1
        return "2026-01-01T00:00:%02d.%03dZ" % (self.tick // 1000 % 60, self.tick % 1000)


def _strip(row):
    if not isinstance(row, dict):
        return row
    return {k: v for k, v in row.items()}


def _tables(store):
    out = {}
    for table, order in (("memories", "memory_id"), ("memory_sources", "source_id"),
                         ("memory_relations", "source_memory_id,target_memory_id,relation_type"),
                         ("memory_applications", "application_id")):
        rows = store._conn.execute("SELECT * FROM %s ORDER BY %s" % (table, order)).fetchall()
        out[table] = [dict(row) for row in rows]
    return out


def _sha(rng):
    return "".join(rng.choice("0123456789abcdef") for _ in range(64))


def _pick(rng, good, bad, p_bad=0.04):
    return rng.choice(bad) if rng.random() < p_bad else rng.choice(good)


def _observation_args(rng, known):
    args = {
        "mode": _pick(rng, MODES[:3], MODES[3:]),
        "content_type": rng.choice(TYPES),
        "role": _pick(rng, ROLES[:6], ROLES[6:]),
        "category": rng.choice(CATEGORIES),
        "summary": _pick(rng, SUMMARIES[:4], SUMMARIES[4:]),
        "content": rng.choice([{"policy": "expand_only_then_relisten"}, {"policy": "group_same_seam_then_recheck_audio"},
                               {"policy": "text_audio_equal_visual_secondary"}, {"n": 1.5, "list": [1, "二"]}]),
        "confidence": _pick(rng, [0.0, 0.42, 0.8, 0.95, 1.0], [1.2]),
        "evidence_refs": rng.sample(["finding:a", "finding:b", "review:r1", " ", "repaired:x"], rng.randint(0, 3)),
        "source_task_id": _pick(rng, ["TASK-1", "TASK-2", "TASK-3", None], ["bad id!"]),
        "source_plan_sha256": _pick(rng, [None, _sha(rng)], ["xyz"]),
        "scope_type": _pick(rng, ["project", "project", "global", "game"], ["planet"]),
        "scope_key": _pick(rng, ["projA", "projB", "gameX"], [""], 0.08),
        "passed": rng.choice([None, True, False]),
        "auto_learning_eligible": rng.random() < 0.4,
        "promotion_policy": rng.choice(POLICIES),
    }
    if known and rng.random() < 0.15:
        args["relation_ids"] = [rng.choice(known)]
    return args


def _store_cases(rng):
    out = []
    for case in range(10):
        folder = tempfile.mkdtemp(prefix="golden_memory_")
        config = {"candidate_promotion": rng.choice(["manual", "validated_only", "automatic"]),
                  "cross_mode_sharing": rng.choice(["none", "facts_only", "validated", "all"])}
        steps = []
        clock = _Clock()
        try:
            with mock.patch.object(dms, "_now", clock):
                store = dms.DirectorMemoryStore(root=folder, config=config)
                try:
                    known = []
                    for _ in range(rng.randint(10, 26)):
                        pick = rng.random()
                        if pick < 0.45 or not known:
                            op, args = "record_observation", _observation_args(rng, known)
                        elif pick < 0.65:
                            op = "reinforce"
                            args = {"memory_ids": rng.sample(known, min(len(known), rng.randint(1, 3))) + rng.choice([[], ["MEM-missing"]]),
                                    "source_task_id": rng.choice(["TASK-4", "TASK-5", "TASK-6", None]),
                                    "success": rng.random() < 0.6,
                                    "source_plan_sha256": rng.choice([None, _sha(rng)]),
                                    "evidence_refs": rng.sample(["render:a", "render:b"], rng.randint(0, 2)),
                                    "metadata": rng.choice([{}, {"audio_guard_sec": rng.choice([0.03, 0.06, 0.12])}]),
                                    "confidence": rng.choice([1.0, 0.5, 0.77])}
                        elif pick < 0.73:
                            op = "transition_lifecycle"
                            args = {"memory_id": rng.choice(known), "lifecycle": rng.choice(list(dms.LIFECYCLES)),
                                    "manual": rng.random() < 0.5, "passed": rng.random() < 0.5,
                                    "auto_learning_eligible": rng.random() < 0.5}
                        elif pick < 0.81:
                            op = "add_relation"
                            args = {"source_memory_id": rng.choice(known), "target_memory_id": rng.choice(known + ["MEM-missing"]),
                                    "relation_type": _pick(rng, ["confirms", "supports"], ["Bad Type"], 0.1),
                                    "weight": _pick(rng, [0.5, 1.0], [1.5], 0.1), "metadata": {"task_id": "T"},
                                    "bidirectional": rng.random() < 0.3}
                        else:
                            op = "query"
                            args = {"mode": rng.choice(MODES[:2]), "content_type": rng.choice(TYPES),
                                    "role": rng.choice([None, "boundary", "director"]),
                                    "categories": rng.choice([None, ["fact"], ["boundary_rule", "fact"]]),
                                    "lifecycles": rng.choice([("active",), ("active", "validated"), ("candidate", "validated", "active")]),
                                    "project_id": rng.choice([None, "projA", "projB"]),
                                    "game_id": rng.choice([None, "gameX"]),
                                    "cross_mode_sharing": rng.choice([None, "none", "facts_only", "validated", "all"]),
                                    "limit": rng.choice([100, 2])}
                        call = dict(args)
                        if op == "query":
                            call["lifecycles"] = tuple(call["lifecycles"])
                        try:
                            result = getattr(store, op)(**call)
                            error = None
                        except Exception as exc:  # noqa: BLE001
                            result, error = None, type(exc).__name__
                        if op == "record_observation" and isinstance(result, str) and result not in known:
                            known.append(result)
                        extra = {}
                        if known:
                            probe = rng.choice(known)
                            extra = {"probe": probe, "get": store.get(probe), "sources": store.sources(probe),
                                     "applications": store.applications(probe), "related": store.related(probe)}
                        steps.append({"op": op, "args": args, "result": result, "error": error,
                                      "tables": _tables(store), **extra})
                finally:
                    store.close()
        finally:
            shutil.rmtree(folder, ignore_errors=True)
        out.append({"fn": "store", "config": config, "steps": steps})
    return out


def _run(task_id="TASK-L", mode="gameplay", src="D:/录像/项目甲/素材/第1集.mkv", conf=None, store=None, state=None):
    run = object.__new__(Run)
    run.task_id = task_id
    run.mode = mode
    run.src = src
    run.level = "medium"
    run.director_conf = conf or {}
    run._long_term_store = store
    run._long_term_disabled = store is None
    run._director_progress_state = state
    run._learning_guidance = {}
    run._applied_memory_ids = set()
    run._sink = lambda m: None
    run._progress_sink = None
    return run


def _finding(rng):
    return {"id": rng.choice(["f1", "f2", "f3", None]), "modality": rng.choice(["audio", "text", "visual", "container"]),
            "type": rng.choice(["abrupt_start", "abrupt_end", "word_cut", "hot_audio_edge", "timeline_gap",
                                "transition_jump", "level_jump", "boundary_cut", "black_or_blank"]),
            "severity": rng.choice(["minor", "major", "critical"]), "veto": rng.random() < 0.2,
            "action": rng.choice(["apply_transition", "expand_end", "inspect", "audio_crossfade", "transition_guard"])}


def _modifications(rng):
    rows = []
    for _ in range(rng.randint(0, 5)):
        source = rng.choice(["audio_director", "text_director", "multimodal_director"])
        row = {"source": source, "action": rng.choice(["apply_transition", "expand_end", "audio_crossfade", None])}
        if source == "audio_director":
            row["changes"] = [{"action": rng.choice(["expand_start", "expand_end", None]),
                               "finding_id": rng.choice(["fa", "fb", None]),
                               "before": round(rng.uniform(0, 50), 3), "after": round(rng.uniform(0, 50), 3)}
                              for _ in range(rng.randint(0, 3))]
        if source == "text_director":
            row["added"] = list(range(rng.randint(0, 2)))
            row["dropped"] = list(range(rng.randint(0, 2)))
        rows.append(row)
    return rows


def _learning_cases(rng):
    out = []
    for case in range(16):
        folder = tempfile.mkdtemp(prefix="golden_learning_")
        clock = _Clock()
        try:
            with mock.patch.object(dms, "_now", clock):
                conf = {"auto_learn": rng.random() < 0.85, "candidate_promotion": rng.choice(["validated_only", "automatic"])}
                store = dms.DirectorMemoryStore(root=folder, config=conf)
                try:
                    findings = [_finding(rng) for _ in range(rng.randint(0, 5))]
                    modifications = _modifications(rng)
                    state = rng.choice([None, {"total": rng.randint(0, 6), "resolved": rng.randint(0, 8)}])
                    multimodal = {"passed": rng.random() < 0.75, "auto_learning_eligible": rng.random() < 0.8,
                                  "findings": findings,
                                  "scores": {"final": round(rng.uniform(60, 100), 3), "text": rng.choice([None, 0.0, 88.5, 100.0]),
                                             "audio": rng.choice([None, 72.25, 96.0])},
                                  "review_windows": [{"id": "w%d" % i} for i in range(rng.randint(0, 3))] + [{"id": None}]}
                    plan = {"plan_sha256": rng.choice([None, _sha(rng)]), "director_modifications": modifications}
                    run = _run(task_id=rng.choice(["TASK-A", "TASK-B"]), mode=rng.choice(["gameplay", "general"]),
                               src=rng.choice(["D:/录像/项目甲/素材/第1集.mkv", "第2集.mp4", "D:/a/b.mkv"]), conf=conf,
                               store=store, state=state)
                    debrief = run.build_director_debrief(multimodal, modifications)
                    ids = run.record_director_learning(multimodal, plan, modifications)
                    guard = Run._learning_audio_guard(plan)
                    content_type, project_id = run.memory_partition()
                    memories = store.query(mode=run.mode, content_type=content_type, lifecycles=("candidate", "validated", "active"),
                                           project_id=project_id, limit=20)
                    rendered = {"score": rng.choice([None, 55.0, 91.5]), "findings": [_finding(rng) for _ in range(rng.randint(0, 3))]}
                    success = rng.random() < 0.6
                    previous = {"director_multimodal_audit": {"learning_candidate_ids": ids,
                                                              "applied_memory_ids": rng.choice([[], ids[:1], ["MEM-missing"]])},
                                "plan_sha256": plan["plan_sha256"], "plan": plan}
                    reinforcement = run.reinforce_director_learning(previous, rendered, success)
                    extra = []
                    for k in range(rng.randint(0, 4)):
                        extra.append({"task": "TASK-X%d" % k, "success": rng.random() < 0.8,
                                      "guard": rng.choice([0.02, 0.05, 0.09, 0.3])})
                        store.reinforce(ids, source_task_id=extra[-1]["task"], success=extra[-1]["success"],
                                        metadata={"audio_guard_sec": extra[-1]["guard"]})
                    after = store.query(mode=run.mode, content_type=content_type, lifecycles=("candidate", "validated", "active"),
                                        project_id=project_id, limit=20)
                    guidance = run.compile_learning_guidance(after)
                    matches = [Run._memory_matches_render_failure(m, rendered["findings"]) for m in after]
                    out.append({"fn": "learning", "conf": conf, "task_id": run.task_id, "mode": run.mode, "src": run.src,
                                "state": state, "multimodal": multimodal, "plan": plan, "modifications": modifications,
                                "debrief": debrief, "ids": ids, "guard": guard, "partition": [content_type, project_id],
                                "memories": memories, "rendered": rendered, "success": success, "previous": previous,
                                "reinforcement": reinforcement, "extra": extra, "after": after, "guidance": guidance, "matches": matches,
                                "tables": _tables(store)})
                finally:
                    store.close()
        finally:
            shutil.rmtree(folder, ignore_errors=True)
    return out


def cases():
    rng = random.Random(9090)
    return _store_cases(rng) + _learning_cases(rng)
