# -*- coding: utf-8 -*-
"""Golden cases for model_editor: chapters, the event timeline, batches, prompts and decisions.

A scripted stand-in model answers every batch (event IDs, ranges, free seconds, broken JSON,
read-only or unknown IDs); the case records every question it was asked, its answers, the
log, the audit and the kept timeline, so the C# port can replay the answers and must ask
exactly the same questions.
"""
from __future__ import annotations

import json
import random
import re

import autocut
import model_editor as me

NAME = "model_editor"

TEXTS = ["大家好我是子枫", "今天我们来做压缩机", "先把电源接上", "嗯", "然后  放这个", "这个不对",
         "重来一遍", "好 机器转起来了", "看这个产量", "下期见", "我们去挖矿", "这里有个洞",
         "", "  ", "等一下\t马上", "终于做完了！", "七十七个", "Overclock 一下", "啊这", "对对对"]


class Scripted:
    """Answers from a seeded generator; remembers every question and answer."""

    def __init__(self, rng, modes):
        self.rng = rng
        self.modes = modes
        self.calls = []
        self.answers = []
        self.turn = 0

    def chat(self, system, user, max_tokens=400, temperature=0.3, timeout=180):
        mode = self.modes[self.turn % len(self.modes)]
        self.turn += 1
        answer = self.answer(mode, user)
        self.calls.append({"system": system, "user": user, "max_tokens": max_tokens, "temperature": temperature})
        self.answers.append(answer)
        return answer

    def answer(self, mode, user):
        rng = self.rng
        writable = re.search(r"只允许这些 ID：([^】]*)】", user).group(1)
        ids = [x for x in writable.split(",") if x and x != "无"]
        readonly = re.findall(r"不可删除：([^】]*)】", user)
        readonly_ids = [x for part in readonly for x in part.split(",") if x and x != "无"]
        core = re.search(r"当前批核心范围 ([\d.]+)~([\d.]+)s", user)
        lo, hi = float(core.group(1)), float(core.group(2))
        pick = lambda k: rng.sample(ids, min(k, len(ids))) if ids else []
        if mode == "events":
            chosen = pick(rng.randint(0, 3))
            if readonly_ids and rng.random() < 0.4:
                chosen.append(rng.choice(readonly_ids))
            if rng.random() < 0.3:
                chosen.append("U9999")
            if chosen and rng.random() < 0.3:
                chosen[0] = chosen[0].lower().replace("0", "", 1)
            return json.dumps({"delete_events": chosen, "delete_ranges": [], "reason": "删掉重复和等待"},
                              ensure_ascii=False)
        if mode == "ranges":
            ranges = []
            for _ in range(rng.randint(1, 2)):
                pair = pick(2)
                if len(pair) == 2:
                    form = rng.random()
                    if form < 0.4:
                        ranges.append(pair)
                    elif form < 0.6:
                        ranges.append({"start_event": pair[0], "end_event": pair[1]})
                    elif form < 0.8:
                        ranges.append("%s-%s" % (pair[0], pair[1]))
                    else:
                        ranges.append([pair[0]])
            if readonly_ids and rng.random() < 0.3:
                ranges.append([ids[0] if ids else "U0001", readonly_ids[0]])
            return ("前面是解释```json\n" + json.dumps({"delete_events": pick(1), "delete_ranges": ranges,
                                                         "reason": "一段跑题"}, ensure_ascii=False) + "\n```")
        if mode == "legacy":
            a = round(rng.uniform(lo, hi), 2)
            b = round(min(hi, a + rng.uniform(0.1, 8.0)), 2)
            rows = [[a, b]]
            if rng.random() < 0.3:
                rows.append([b, a])
            if rng.random() < 0.2:
                rows.append(["%.1f" % lo, "%.1f" % (lo + 1)])
            return json.dumps({"delete": rows, "reason": "旧格式"})
        if mode == "legacy_bad":
            return json.dumps({"delete": [[hi + 50, hi + 60]], "reason": "越界"})
        if mode == "comment":
            chosen = pick(2)
            return ('{\n  // 模型的注释\n  "delete_events": %s,\n  "delete_ranges": [],\n  "reason": "等待",\n}'
                    % json.dumps(chosen))
        if mode == "garbage":
            return "我觉得可以删掉中间那段"
        if mode == "empty":
            return '{"delete_events": [], "delete_ranges": [], "reason": ""}'
        raise ValueError(mode)


def make_units(rng, count):
    t = rng.uniform(0.0, 4.0)
    units = []
    for _ in range(count):
        roll = rng.random()
        if roll < 0.18:
            t += rng.uniform(1.5, 9.0)
        elif roll < 0.30:
            t -= rng.uniform(0.05, 1.2)
        else:
            t += rng.uniform(0.0, 0.7)
        t = max(0.0, t)
        length = rng.uniform(0.3, 4.5)
        a = round(t, rng.choice([2, 2, 3, 6]))
        units.append({"a": a, "b": round(a + length, 2), "text": rng.choice(TEXTS)})
        t = a + length
    units.sort(key=lambda u: u["a"])
    return units


SCRIPT = {"mainline": "  搭建一整套\n压缩机产线  ", "cut_level": "medium", "strategy": "保留目标和结果",
          "sections": [{"start": 0, "end": 30, "title": "开场", "advice": "全部保留"},
                       {"start": "30", "end": 80.5, "title": "", "advice": None},
                       {"start": None, "end": 10}, "bad", {"start": 80.5, "end": 900, "title": "收尾  阶段"}]}


def run_case(seed, count, modes, level, target, max_chars, extras):
    rng = random.Random(seed)
    units = make_units(rng, count)
    duration = round(units[-1]["b"] + rng.uniform(0.0, 25.0), 3) if units else 30.0
    shots = sorted(round(rng.uniform(0, duration), 3) for _ in range(rng.randint(0, 6)))
    if extras.get("many_chapters"):
        shots = [round(i * 7.0 + 0.5, 2) for i in range(int(duration // 7))]
    frames = {1: "开头@0.5s：标题；中间@3.0s：未取到画面"} if extras.get("frames") else {}
    scene_notes = {1: "关键帧 1/3 可用", 2: "关键帧 0/3 可用"} if extras.get("frames") else {}
    annotated = ([{"text": "中立 文本%d" % i} if i % 3 == 0 else {"text": ""} for i in range(count)]
                 if extras.get("annotated") else [])
    tags = (["主轨人声" if i % 2 else "" for i in range(count)] if extras.get("tags") else None)
    script = SCRIPT if extras.get("script") else {}
    audio1s = [-80.0, -70.0, -50.5, -30.0] if extras.get("audio") else []
    llm = Scripted(rng, modes)
    logs = []
    result = {"seed": seed, "units": units, "duration": duration, "shots": shots, "level": level,
              "target": target, "max_chars": max_chars, "frames": {str(k): v for k, v in frames.items()},
              "scene_notes": {str(k): v for k, v in scene_notes.items()}, "annotated": annotated, "tags": tags,
              "script": script, "audio_1s": audio1s}
    chapters = me._chapters(units, shots, duration) or [(0.0, duration)]
    result["chapters"] = [list(c) for c in chapters]
    try:
        rows = me._chapter_lines(units, chapters, tags=tags)
        result["whole_body"] = me._body(rows, frames, scene_notes, annotated, tags)
        batches = me._batch_rows(rows, frames, scene_notes, annotated, tags, max_chars=max_chars)
        result["batches"] = [{
            "body": b["body"], "start": b["start"], "end": b["end"], "chapters": b["chapters"],
            "event_ids": b["event_ids"], "readonly_before_ids": b["readonly_before_ids"],
            "readonly_after_ids": b["readonly_after_ids"], "context_before": b["context_before"],
            "context_after": b["context_after"]} for b in batches]
        plan = me._ask_batches(llm, batches, level, duration, logs.append, script=script, units=units,
                               target_keep_ratio=target)
        result["plan"] = {"delete": [list(x) for x in plan["delete"]], "reason": plan["reason"],
                          "reasons": plan["reasons"], "batches": plan["batches"]}
        delete = me._clean_delete(plan["delete"], duration)
        keep = autocut.subtract([(0.0, duration)], delete)
        keep = [(round(float(a), 2), round(float(b), 2)) for a, b in keep if float(b) - float(a) >= 0.3]
        data = {"analysis": {"audio_1s": audio1s}, "segments": [[u["a"], u["b"], u["text"]] for u in units]}
        keep = me._enforce_opening(keep, units, logs.append, data=data, src=None)
        me._coverage_report(keep, units, duration, logs.append)
        result["clean_delete"] = [list(x) for x in delete]
        result["keep"] = [list(x) for x in keep]
        result["units_in"] = me._units_in(keep, units)
    except RuntimeError as exc:
        result["error"] = str(exc)
    result["calls"] = llm.calls
    result["answers"] = llm.answers
    result["logs"] = logs
    return result


def decision_cases():
    """_canonical_event_id / _decision_ids / _decision_range_ids on odd inputs."""
    values = ["u7", " G12 ", "U123456789", "x", 7, None, True, ["U1"], "U1,u2 G3", "U0001-U0003", ""]
    rows = []
    for value in values:
        rows.append({"value": value, "canonical": me._canonical_event_id(value),
                     "ids": me._decision_ids(value), "ids_list": me._decision_ids([value])})
    ranges = [["U1", "U3"], ["U5"], "U2-U4", {"start_event": "U1", "end_event": "G2"},
              {"from": "u3", "to": None}, {"start": "", "end_event": "U9"}, [1, 2], 5, {"x": 1}]
    rows.append({"ranges": ranges, "range_ids": [list(p) for p in me._decision_range_ids(ranges)]})
    return rows


def cases():
    plans = [
        (1, 12, ["events"], "medium", 0.75, 2360, {}),
        (2, 40, ["events", "ranges", "comment"], "heavy", 0.45, 2360, {"script": True}),
        (3, 60, ["ranges", "events"], "light", None, 900, {"frames": True, "annotated": True, "tags": True}),
        (4, 25, ["legacy", "events"], "medium", 0.6, 1200, {"audio": True}),
        (5, 25, ["legacy", "legacy"], "medium", 0.9, 1500, {}),
        (6, 20, ["garbage", "events"], "light", 1.0, 2360, {}),
        (7, 20, ["garbage", "garbage"], "medium", 0.75, 2360, {}),
        (8, 30, ["legacy", "legacy_bad"], "heavy", 0.3, 800, {}),
        (9, 90, ["events", "ranges", "events", "empty"], "heavy", 0.15, 600, {"many_chapters": True, "script": True}),
        (10, 8, ["empty"], "medium", 0.75, 400, {"audio": True}),
        (11, 140, ["events", "ranges", "legacy", "events", "comment"], "medium", 0.7, 2360, {"tags": True}),
        (12, 3, ["events"], "light", 0.95, 50, {}),
        (13, 50, ["events", "events", "events"], "unknown-level", None, 2360, {"annotated": True}),
    ]
    rows = [run_case(*plan) for plan in plans]
    return [{"editor": rows, "decisions": decision_cases(), "sys_plan": me.SYS_PLAN}]
