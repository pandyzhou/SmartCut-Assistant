# -*- coding: utf-8 -*-
"""Golden cases for the text director: stage labels, the chapter story chain, fallback sentence
scores, director_critic's review / rebuild / review_and_rebuild, and autopilot's sentence-level
text rework (apply_text_findings and direct_text_rework).

Transcripts are random but built from the keyword lists the rules look for, so every stage
label, issue type and rework action shows up. llm_gateway.api_enabled is patched both ways.
"""
from __future__ import annotations

import copy
import random
from unittest import mock

import autocut
import director_critic as dc
import genre
import llm_gateway
import stage
from autopilot import _WorkflowRun as Run

NAME = "director_text"

PHRASES = {
    "hook": ["哈喽大家好", "大家好我是子枫", "兄弟们这里是新的一期", "欢迎来到本期"],
    "goal": ["今天我们要做压缩机", "本期目标是造火箭", "准备去做一个电路", "这一集打算先做电源", "我们要上第三章"],
    "progress": ["接下来放进去", "然后连接这根线", "开始搭建框架", "先把材料拿出来", "安装这个模块", "测试一下电压"],
    "explain": ["因为这里需要更多的电", "所以要先把配方解锁", "原理就是这样可以省电", "也就是说必须先升级"],
    "result": ["终于做出来了", "成功了搞定", "拿到了钻石", "启动了机器", "完成了这一步"],
    "closing": ["下期再见", "感谢观看一键三连", "这期就到这里", "后面我们再说拜拜"],
    "lost": ["这个东西在哪", "找不到了等一下", "忘了放哪了", "找一下找一下"],
    "retake": ["重来重来", "刚才不算", "说错了重新说", "录错了从头来"],
    "filler": ["嗯嗯那个就是", "啊这个然后", "呃其实就是那个"],
    "connector": ["然后我们继续", "所以这样", "但是不行", "而且还要"],
    "unfinished": ["我觉得然后", "这个就是", "比如说那个", "接下来"],
    "short": ["哇", "好", "嗯", "我靠", ""],
    "mixed": ["Overclock 一下 GT", "第3步 OK", "ABC 全角", "重复这句话很重要"],
}


def _segments(rng, count, duration):
    rows = []
    t = rng.uniform(0.0, 20.0)
    for i in range(count):
        if t >= duration - 1:
            break
        position = t / duration
        if position < 0.05:
            kinds = ["hook", "hook", "goal", "progress", "short"]
        elif position < 0.15:
            kinds = ["goal", "progress", "explain", "filler"]
        elif position > 0.9:
            kinds = ["closing", "result", "progress", "unfinished"]
        else:
            kinds = ["progress", "progress", "explain", "result", "lost", "retake", "filler",
                     "connector", "unfinished", "short", "mixed"]
        text = rng.choice(PHRASES[rng.choice(kinds)])
        if rng.random() < 0.12 and rows:
            text = rows[-1][2]          # near duplicate
        length = rng.uniform(0.4, 7.0)
        rows.append([round(t, 3), round(min(duration, t + length), 3), text])
        t += length + rng.choice([0.05, 0.3, 0.8, 1.2, 2.0, 3.5, 6.0, 20.0])
    return rows


def _data(rng, seed):
    duration = rng.choice([180.0, 420.0, 900.0, 1600.0])
    segs = _segments(rng, rng.randint(25, 140), duration)
    data = {"duration": duration, "segments": segs}
    if seed % 3 == 0:
        data["duration_exact"] = duration + 0.25
    if seed % 2 == 0:
        sections = []
        bounds = sorted(rng.uniform(0, duration) for _ in range(rng.randint(2, 7)))
        edges = [0.0] + bounds + [duration]
        for k in range(len(edges) - 1):
            if edges[k + 1] - edges[k] < 1.0:
                continue
            sections.append({"start": round(edges[k], 2), "end": round(edges[k + 1], 2),
                             "title": "第%d章" % (k + 1),
                             "advice": rng.choice(["全部保留", "只留关键", "可以大幅删减", "可删", ""])})
        data["script"] = {"sections": sections}
    if seed % 4 == 1:
        data["scores"] = [round(rng.random(), 3) for _ in segs]
    if seed % 4 == 2:
        data["scores"] = [0] * len(segs)
    if seed % 5 == 3:
        data["seg_feat"] = [[round(rng.random() * 0.4, 3), round(rng.uniform(-50, -10), 2)] for _ in segs]
    if seed == 7:
        segs[3], segs[4] = segs[4], segs[3]          # out of chronological order
    return data


def _spans(rng, data, density):
    segs = data["segments"]
    spans = []
    for a, b, _text in segs:
        if rng.random() < density:
            if spans and a - spans[-1][1] <= rng.choice([0.5, 1.6, 3.0]):
                spans[-1][1] = max(spans[-1][1], b)
            else:
                spans.append([a, b])
    return [(round(a, 3), round(b, 3)) for a, b in spans]


def _clean(value):
    if isinstance(value, set):
        return sorted(value)
    if isinstance(value, tuple):
        return [_clean(v) for v in value]
    if isinstance(value, list):
        return [_clean(v) for v in value]
    if isinstance(value, dict):
        return {str(k): _clean(v) for k, v in value.items()}
    return value


def cases():
    out = []
    rng = random.Random(91)
    for seed in range(16):
        data = _data(rng, seed)
        api = seed % 6 == 5
        level = ["medium", "heavy", "light", "medium", "unknown"][seed % 5]
        with mock.patch.object(llm_gateway, "api_enabled", return_value=api):
            row = {"fn": "data", "seed": seed, "api": api, "level": level, "data": data,
                   "labels": stage.label_sentences(data),
                   "stages": dc.classify_stages(data),
                   "budget": {lvl: genre.suggest_budget(data, level=lvl) for lvl in ("light", "medium", "heavy")},
                   "spine": {lvl: sorted(genre.chapter_story_chain_indices(data, level=lvl))
                             for lvl in ("light", "medium", "heavy")},
                   "scores": autocut.scores_of(data)[0],
                   "critic_scores": dc._scores_of(data),
                   "targets": {lvl: dc.target_for_level(data, level=lvl) for lvl in ("light", "medium", "heavy")},
                   "reviews": [], "rebuilds": [], "reworks": []}
            for density in (0.25, 0.55, 0.85):
                spans = _spans(rng, data, density)
                target = rng.choice([None, 0, sum(b - a for a, b in spans) * 0.8, 240.0])
                report = dc.review(data, spans, target_seconds=target, level=level)
                row["reviews"].append({"spans": spans, "target": target,
                                       "mask": dc.mask_from_spans(data, spans),
                                       "back": dc.spans_from_mask(data, dc.mask_from_spans(data, spans)),
                                       "report": _clean(report)})
            for density in (0.3, 0.7):
                spans = _spans(rng, data, density)
                logs = []
                rebuilt, result = dc.review_and_rebuild(
                    data, spans, level=level, max_rounds=rng.choice([2, 10]), on_log=logs.append)
                row["rebuilds"].append({"spans": spans, "rebuilt": _clean(rebuilt),
                                        "result": _clean(result), "logs": logs})
            for density in (0.3, 0.6):
                spans = _spans(rng, data, density)
                target = rng.choice([None, sum(b - a for a, b in spans)])
                report = dc.review(data, spans, target_seconds=target, level=level)
                fps = float(data.get("fps") or 30.0)
                duration = float(data.get("duration_exact") or data.get("duration") or 0.0)
                findings = []
                for issue in report["issues"][:6]:
                    repaired, changes = Run.apply_text_findings(
                        data, spans, [issue], fps, duration, level=level)
                    findings.append({"issue": _clean(issue), "spans": _clean(repaired),
                                     "changes": _clean(changes)})
                reviews = []
                repaired, final, aggregate, history = Run.direct_text_rework(
                    data, spans, report, level=level, target_seconds=target, fps=fps,
                    duration=duration, max_rounds=rng.choice([3, 10]),
                    on_review=lambda rep, sp: reviews.append([rep.get("score"), len(sp)]))
                row["reworks"].append({"spans": spans, "target": target, "findings": findings,
                                       "repaired": _clean(repaired), "final": _clean(final),
                                       "aggregate": _clean(aggregate), "history": _clean(history),
                                       "on_review": reviews})
        out.append(row)
    return out
