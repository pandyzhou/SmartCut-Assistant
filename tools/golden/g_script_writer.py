# -*- coding: utf-8 -*-
"""Golden cases for the writer role: source_timeline and script_writer.

source_timeline.build_events / revision on odd transcripts; script_writer's event lines,
token estimate and batches; and whole script_writer.build runs on a temporary index with a
scripted stand-in model. Each build case records every question the model was asked, what
it answered (or the error it raised), the log, the script written into the index and the
Markdown file, so the C# port can replay the answers and must reach the same script.
"""
from __future__ import annotations

import copy
import json
import os
import random
import re
import tempfile
from unittest import mock

import llm_gateway
import proofread
import script_writer as sw
import source_timeline as st

NAME = "script_writer"

TEXTS = ["大家好我是子枫", "今天我们来做压缩机", "先把电源接上", "嗯", "然后  放这个", "这个不对",
         "重来一遍", "好 机器转起来了", "看这个产量", "下期见", "我们去挖矿", "这里有个洞",
         "", "  ", "等一下\t马上", "终于做完了！", "七十七个", "Overclock 一下", "啊这", "对对对",
         "ＡＢＣ　全角", "line\nbreak"]
SUMMARIES = ["找到资源并搭好第一台机器", "反复调试电路", "闲聊和等待", "终于把产线跑通", "收尾和预告",
             "一个特别特别长的摘要用来检查日志里只截取前面二十四个字的行为是否一致"]
TITLES = ["开场和目标", "搭建产线", "排查故障", "跑通并验收", "收尾", "支线：挖矿", "回顾"]
ADVICE = ["全部保留", "只留关键", "可以大幅删减"]


def make_segments(rng, count, shape="list"):
    t = rng.uniform(0.0, 4.0)
    rows = []
    for _ in range(count):
        roll = rng.random()
        if roll < 0.18:
            t += rng.uniform(1.5, 40.0)
        elif roll < 0.30:
            t -= rng.uniform(0.05, 1.2)
        else:
            t += rng.uniform(0.0, 0.7)
        t = max(0.0, t)
        length = rng.uniform(0.3, 4.5)
        a = round(t, rng.choice([2, 2, 3, 6]))
        rows.append([a, round(a + length, 2), rng.choice(TEXTS)])
        t = a + length
    if shape == "sorted":
        rows.sort(key=lambda r: r[0])
    return rows


def odd_rows(rng, rows):
    """The same rows in the other shapes build_events accepts, with rows it must skip."""
    out = []
    for a, b, text in rows:
        roll = rng.random()
        if roll < 0.25:
            out.append({"start": a, "end": b, "text": text})
        elif roll < 0.35:
            out.append({"a": a, "b": b, "word": text})
        elif roll < 0.42:
            out.append([b, a, text])
        elif roll < 0.48:
            out.append([a, b])
        elif roll < 0.54:
            out.append([str(a), "%.2f" % b, 7])
        elif roll < 0.58:
            out.append({"start": a})
        else:
            out.append([a, b, text])
        if rng.random() < 0.08:
            out.append(rng.choice([None, [1.0], 5, {"text": "没有时间"}, ["x", "y", "坏时间"], [None, 2.0, "空开始"]]))
    return out


def event_cases():
    rows = []
    for seed in range(1, 15):
        rng = random.Random(1000 + seed)
        segments = make_segments(rng, rng.choice([0, 1, 3, 12, 40]))
        if seed % 2 == 0:
            segments = odd_rows(rng, segments)
        end = max([0.0] + [max(float(r[0]), float(r[1])) for r in segments
                           if isinstance(r, list) and len(r) >= 2 and all(isinstance(v, (int, float)) for v in r[:2])])
        duration = rng.choice([None, round(end + rng.uniform(0.0, 30.0), 3), round(end * 0.5, 2), "abc", 0, -3])
        chapters = rng.choice([None, [], [[0, end / 2], [end / 2, end + 50]], [[end, 0], None, [1], [3.0, 3.0], ["2", 9]]])
        tags = rng.choice([None, [], ["主轨人声" if i % 2 else None for i in range(len(segments))], ["只有一条"]])
        min_gap = rng.choice([0.35, 0.35, 0, 2.0, "x", -1])
        events = st.build_events(segments, duration=duration, chapters=chapters, audio_tags=tags, min_gap=min_gap)
        rows.append({"segments": segments, "duration": duration, "chapters": chapters, "audio_tags": tags,
                     "min_gap": min_gap, "events": events, "revision": st.revision(events),
                     "ids": sorted(st.event_map(events))})
    return rows


def make_index(rng, count, feats=True):
    segments = make_segments(rng, count, "sorted")
    end = max([0.0] + [row[1] for row in segments])
    duration = round(end + rng.uniform(0.0, 25.0), 3)
    data = {"segments": segments, "duration": round(duration, 1), "duration_exact": duration,
            "analysis": {"audio_1s": [round(rng.uniform(-90.0, -5.0), 2) for _ in range(int(duration) + 1)],
                         "times": [round(i * 2.0, 1) for i in range(int(duration // 2) + 1)],
                         "diffs": [round(rng.uniform(0.0, 9.0), 4) for _ in range(int(duration // 2) + 1)]}}
    if feats:
        data["seg_feat"] = [[round(rng.uniform(0.0, 9.0), 4), round(rng.uniform(-60.0, -6.0), 3)] for _ in segments]
    return data


def format_cases():
    rows = []
    for seed in range(1, 9):
        rng = random.Random(2000 + seed)
        data = make_index(rng, 30 if seed == 4 else rng.choice([1, 6, 30, 120]), feats=seed != 3)
        if seed == 4:
            data["seg_feat"][0] = None
            data["seg_feat"][1] = ["x", -20.0]
            data["seg_feat"][2] = [3.5]
            data["analysis"]["audio_1s"][1] = None
            data["analysis"]["diffs"][0] = "bad"
            data["analysis"]["times"] = data["analysis"]["times"][:-2]
        if seed == 5:
            del data["duration_exact"]
            data["analysis"] = {}
        events = sw._source_events(data)
        row = {"data": data, "audio": [event["audio"] for event in events],
               "revision": st.revision(events), "lines": sw._fmt_signals(data),
               "tokens": [sw._estimate_tokens(line) for line in sw._fmt_signals(data)[:20]], "batches": []}
        for max_speech, max_chars, max_tokens, with_data in ((50, 2600, 2400, True), (5, 2600, 2400, True),
                                                             (50, 300, 2400, True), (50, 2600, 120, True),
                                                             (3, None, None, False), (0, 1, 1, True)):
            batches = sw._event_batches(events, max_speech=max_speech, data=data if with_data else None,
                                        max_chars=max_chars, max_tokens=max_tokens)
            splits = []
            for batch in batches[:6]:
                halves = sw._split_event_batch(batch)
                splits.append(None if halves is None else [len(halves[0]), len(halves[1])])
            row["batches"].append({"max_speech": max_speech, "max_chars": max_chars, "max_tokens": max_tokens,
                                   "with_data": with_data, "ids": [[e["event_id"] for e in b] for b in batches],
                                   "splits": splits})
        rows.append(row)
    texts = ["", "abc", "中文abc", "a" * 7, "😀x", "U0001 | U | t=1.00-2.00 | 文本=你好", None, 12]
    return {"indexes": rows, "tokens": [{"text": t, "result": sw._estimate_tokens(t)} for t in texts],
            "key_ids": [{"raw": r, "result": sw._key_ids(r)} for r in
                        ["U0012,U0013,U0040", "u7、U123456789 xU1 U1x U２", "", None, "关键：1,2,3", "U1U2 (U3)"]],
            "ts": [{"value": v, "result": sw._ts(v)} for v in [0, 59.9, 60, 3725.4, "61", None, "x", -5.5]]}


class HttpError(Exception):
    """urllib's HTTPError as script_writer sees it: a status code."""

    def __init__(self, message, code):
        super().__init__(message)
        self.code = code


class Scripted:
    """proofread.Server stand-in: one seeded model shared by the read and the plan server."""

    def __init__(self, rng, read_modes, plan_modes, errors):
        self.rng = rng
        self.read_modes = read_modes
        self.plan_modes = plan_modes
        self.errors = dict(errors)
        self.calls = []
        self.servers = []
        self.reads = 0
        self.plans = 0

    def server(self, **kwargs):
        self.servers.append({key: kwargs[key] for key in sorted(kwargs)})
        return self

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False

    def chat(self, system, user, max_tokens=600, timeout=300):
        call = {"system": system, "user": user, "max_tokens": max_tokens}
        self.calls.append(call)
        error = self.errors.get(len(self.calls))
        if error:
            kind, message = error
            call["error"] = {"kind": kind, "message": message}
            if kind == "api":
                raise llm_gateway.APIRequestError(message)
            if kind == "http400":
                raise HttpError(message, 400)
            raise RuntimeError(message)
        if "时间轴段摘要：" in user:
            mode = self.plan_modes[self.plans % len(self.plan_modes)]
            self.plans += 1
            answer = self.plan(mode, user)
        else:
            mode = self.read_modes[self.reads % len(self.read_modes)]
            self.reads += 1
            answer = self.read(mode, user)
        call["answer"] = answer
        return answer

    def read(self, mode, user):
        rng = self.rng
        body = user.split("时间轴事件：\n", 1)[1]
        ids = re.findall(r"^(U\d+) \| U ", body, flags=re.M)
        summary = rng.choice(SUMMARIES)
        importance = rng.randint(1, 5)
        keys = rng.sample(ids, min(len(ids), rng.randint(0, 4)))
        if mode == "ids":
            if rng.random() < 0.3:
                keys.append("U9999")
            if keys and rng.random() < 0.4:
                keys[0] = keys[0].lower()
            return "摘要：%s\n重要度：%d\n关键：%s" % (summary, importance, ",".join(keys))
        if mode == "ascii":
            return "  摘要: %s  \n重要度:%d 分（满分5）\n关键: %s\n多余的一行" % (summary, importance, " ".join(keys))
        if mode == "numbers":
            numbers = [rng.randint(0, len(ids) + 2) for _ in range(rng.randint(1, 4))]
            return "摘要：%s\n重要度：%d\n关键：%s" % (summary, importance, "、".join(str(n) for n in numbers))
        if mode == "empty_summary":
            return "摘要：\n重要度：很高\n关键：无"
        if mode == "no_keys":
            return "重要度：%d\n摘要：%s：带冒号:的摘要" % (importance, summary)
        raise ValueError(mode)

    def plan(self, mode, user):
        rng = self.rng
        body = user.split("时间轴段摘要：\n", 1)[1].split("\n\n只输出上述格式。")[0]
        ids = re.findall(r"^(B\d+) / ", body, flags=re.M)
        times = [(float(a), float(b)) for a, b in re.findall(r"t=([\d.]+)~([\d.]+)秒", body)]
        count = max(1, min(len(ids), rng.randint(2, 6)))
        per = max(1, (len(ids) + count - 1) // count)
        lines = []
        for number, start in enumerate(range(0, len(ids), per), 1):
            group = ids[start:start + per]
            lines.append([str(number), group[0], group[-1], rng.choice(TITLES), rng.choice(ADVICE)])
        mainline = "主线：" + rng.choice(SUMMARIES)[:20]
        if mode == "good":
            return "\n".join("|".join(line) for line in lines) + "\n" + mainline
        if mode == "wide":
            if lines:
                lines[0][1], lines[0][2] = lines[0][2].lower(), lines[0][1]
            return ("好的，下面是剧本：\n" + "\n".join(" ｜ ".join(line) for line in lines)
                    + "\n序号|B001|B002|标题行不算|全部保留\n主线: " + rng.choice(SUMMARIES) + "\n")
        if mode == "seconds":
            out = []
            for number, (a, b) in enumerate(times[:4], 1):
                out.append("%d|%.1f|%.1f|%s|%s" % (number, a - 5.0, b + 5.0, rng.choice(TITLES), rng.choice(ADVICE)))
            out.append("9|B777|B778|引用了不存在的段|全部保留")
            out.append("8|%.1f|%.1f|起止颠倒|只留关键" % (times[-1][1], times[0][0]))
            return "\n".join(out) + "\n" + mainline
        if mode == "many":
            return "\n".join("%d|%s|%s|第%d章|只留关键" % (n, ids[0], ids[-1], n) for n in range(1, 13)) + "\n" + mainline
        if mode == "no_mainline":
            return "\n".join("|".join(line) for line in lines)
        if mode == "garbage":
            return "我觉得这期主要是在造机器。"
        raise ValueError(mode)


def run_build(spec):
    rng = random.Random(spec["seed"])
    data = make_index(rng, spec["count"])
    if spec.get("no_segments"):
        data["segments"] = []
    backend = spec.get("backend", "local")
    rounds = []
    with tempfile.TemporaryDirectory() as folder:
        path = os.path.join(folder, "index.json")
        with open(path, "w", encoding="utf-8") as handle:
            json.dump(data, handle, ensure_ascii=False)
        for step in spec["rounds"]:
            model = Scripted(rng, step.get("read", ["ids"]), step.get("plan", ["good"]), step.get("errors", {}))
            logs = []
            with open(path, encoding="utf-8") as handle:
                before = json.load(handle)
            row = {"level": step.get("level", "medium"), "mode": step.get("mode", "gameplay"),
                   "keep_ratio": step.get("keep_ratio"), "reuse_chunks": step.get("reuse_chunks", True),
                   "index": before}
            md = os.path.join(folder, "剧本.md")
            if os.path.exists(md):
                os.remove(md)
            with mock.patch.object(proofread, "Server", model.server), \
                    mock.patch.object(llm_gateway, "backend_signature", lambda settings=None: backend):
                try:
                    row["result"] = sw.build(path, on_log=logs.append, level=row["level"], mode=row["mode"],
                                             reuse_chunks=row["reuse_chunks"], keep_ratio=row["keep_ratio"])
                except llm_gateway.APIRequestError as exc:
                    row["error"] = str(exc)
            with open(path, encoding="utf-8") as handle:
                after = json.load(handle)
            row["script"] = after.get("script")
            row["variants"] = after.get("script_variants")
            row["markdown"] = None
            if os.path.exists(md):
                with open(md, encoding="utf-8", newline="") as handle:
                    row["markdown"] = handle.read().replace("\r\n", "\n")
            row["logs"] = [line for line in logs if not line.startswith("剧本文件：")]
            row["calls"] = model.calls
            row["servers"] = model.servers
            rounds.append(row)
    return {"seed": spec["seed"], "backend": backend, "rounds": rounds}


def build_cases():
    api = "api:" + "5" * 64
    specs = [
        {"seed": 1, "count": 12, "rounds": [{"keep_ratio": 0.75}]},
        {"seed": 2, "count": 70, "rounds": [
            {"keep_ratio": 0.75, "read": ["ids", "ascii", "numbers"], "plan": ["wide"]},
            {"keep_ratio": 0.3, "plan": ["good"]},
            {"keep_ratio": 0.75},
            {"keep_ratio": 0.3, "reuse_chunks": False, "read": ["no_keys", "empty_summary"], "plan": ["seconds"]},
            {"keep_ratio": None, "level": "light", "mode": "general", "plan": ["no_mainline"]}]},
        {"seed": 3, "count": 130, "rounds": [
            {"keep_ratio": 0.95, "read": ["ids"], "plan": ["many"], "errors": {2: ("http400", "HTTP Error 400: Bad Request")}}]},
        {"seed": 4, "count": 90, "rounds": [
            {"level": "heavy", "read": ["numbers", "ids"], "plan": ["garbage"],
             "errors": {1: ("other", "the prompt is too long for this model"), 3: ("other", "连接被重置")}}]},
        {"seed": 5, "count": 60, "backend": api, "rounds": [
            {"keep_ratio": 0.5, "read": ["ids"], "plan": ["good"],
             "errors": {1: ("api", "AI API 请求失败：HTTP 413 request too large")}},
            {"keep_ratio": 0.5},
            {"keep_ratio": 0.6, "plan": ["garbage"]}]},
        {"seed": 6, "count": 40, "backend": api, "rounds": [
            {"keep_ratio": 0.75, "errors": {1: ("api", "AI API 鉴权失败：invalid token")}}]},
        {"seed": 7, "count": 8, "rounds": [{"keep_ratio": 0.75, "errors": {1: ("other", "boom")}}]},
        {"seed": 8, "count": 5, "no_segments": True, "rounds": [{"keep_ratio": 0.75}]},
        {"seed": 9, "count": 150, "rounds": [
            {"keep_ratio": 0.15, "read": ["ids", "numbers", "ascii", "no_keys"], "plan": ["good"],
             "errors": {1: ("http400", "HTTP Error 400: Bad Request"), 2: ("http400", "HTTP Error 400: Bad Request")}}]},
        {"seed": 10, "count": 1, "rounds": [{"keep_ratio": 1.0, "errors": {1: ("http400", "HTTP Error 400: Bad Request")}}]},
    ]
    return [run_build(spec) for spec in specs]


def fallback_cases():
    rows = []
    rng = random.Random(77)
    for count in (0, 1, 4, 9, 23):
        chunks = [{"idx": i + 1, "start": i * 30.0, "end": i * 30.0 + 29.5, "summary": rng.choice(SUMMARIES + [""]),
                   "importance": rng.randint(0, 5)} for i in range(count)]
        for index, chunk in enumerate(chunks):
            if index % 3 == 0:
                chunk["chunk_id"] = "B%03d" % chunk["idx"]
            if index % 7 == 5:
                del chunk["importance"]
        for level, want in (("light", None), ("medium", None), ("heavy", None), ("odd", None), ("medium", 3), ("heavy", 50)):
            sections, mainline = sw.fallback_sections(copy.deepcopy(chunks), want=want, level=level)
            rows.append({"chunks": chunks, "level": level, "want": want, "sections": sections, "mainline": mainline})
    return rows


def cases():
    return [{"events": event_cases(), "format": format_cases(), "builds": build_cases(), "fallback": fallback_cases(),
             "prompts": {"sys_read": sw.SYS_READ, "prompt_read": sw.PROMPT_READ, "sys_plan": sw.SYS_PLAN,
                         "prompt_plan": sw.PROMPT_PLAN, "rules": sw.LEVEL_SCRIPT_RULES, "schema": st.SCHEMA}}]
