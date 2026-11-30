# -*- coding: utf-8 -*-
"""Golden cases for the remote model layer: output contracts, routing, endpoints, redaction.

ai_api_contracts.detect / validate, llm_gateway role prompts, endpoint URLs and redaction,
backend_signature, proofread's correction rules and llm_config.api_settings read from a
SmartCut folder.
"""
from __future__ import annotations

import json
import os
import tempfile
from unittest import mock

import ai_api_contracts as contracts
import llm_gateway
import proofread

NAME = "llm"

WRITER_USER = ("通读这一批素材。\n摘要：\n重要度：\n关键：\n时间轴事件：\n"
               "U0001 | U | t=1-2 | 文本=搭建机器\nU0002 | U | t=2-3 | 文本=接上电源\n"
               "U0003 | U | t=3-5 | 文本=机器转起来了")
PLAN_USER = ("把段落组织成章节，开始段B。\n时间轴段摘要：\n"
             "B001 / t=0~10秒 / d=10秒 / 开始 / 重要度 4\n"
             "B002 / t=10~20秒 / d=10秒 / 过程 / 重要度 3\n"
             "B003 / t=20~30秒 / d=10秒 / 完成 / 重要度 5")
EVENTS_USER = ("【前一批只读上下文｜不可删除：U0001】\nU0001 t=0-1\n"
               "【当前批可写事件｜只允许这些 ID：U0002,G0001,U0010】\nU0002 t=1-2\nG0001 t=2-4\n"
               "【后一批只读上下文｜不可删除：U0011】\nU0011 t=9-10")
RANGES_USER = "0001 10.00~12.00 目标\n0002 14.00~16.00 结果\n0003 16.50~20.25 评价"
SEMANTIC_USER = "逐条标注，编号|类型|段落。\n台词：\n1. 压缩机\n2. 七十七\n3. 嗯"
PIPE_USER = ("只输出「编号|修正后的文字」，一行一条。\n只读上文：前文\n"
             "待校对（只输出这些编号）：\n41|压索机\n42|完成了，好的。")
GROUP_USER = "1: 0~1 你好\n2: 1~2 世界\n3: 2~3 再见"
FIXED_USER = "压缩机 ← 压索机\n1 | 0~1 | 压索机开了\n2 | 1~2 | 世界\n3. 2.5~4 我们到了"
KEEP_USER = "只输出编号。\n1. 目标\n2. 过程\n3. 完成"
REVIEW_USER = "复查 ADD 或 DROP。\n1. 目标\n2. 完成"
INTRO_USER = "1. 大家好我是子枫\n2. 今天做机器\n3. 开始"
JUDGE_USER = "逐句判定。\n台词：\n1. (2.0秒) 接通电源\n2. (1.0秒) 嗯嗯\n3. (3.0秒) 机器完成"
STAGE_USER = '每项 {"i": 序号, "s": "标签"}\n台词：\n0. 大家好\n1. 今天做机器\n2. 下期见'
FLOW_USER = '拆成成片结构段，{"start": 秒, "end": 秒, "type": "hook", "summary": "..."}'


def _proofread_user():
    return proofread.build_batch([("x", "压索机开了"), ("y", "完成了，好的。"), ("z", "我们第3次试")],
                                 "压缩机 ← 压索机\n水槽无战事 ← 水超乌战士",
                                 before=[("p", "只读前文")], after=[("q", "只读后文")])


def contract_cases():
    proof = _proofread_user()
    rows = {
        "writer_read": (WRITER_USER, [
            "摘要：搭建机器\n重要度：4\n关键：U0001",
            "摘要：搭建机器\n重要度：4\n关键：U9999",
            "摘要：搭建机器\n重要度：4\n关键：无",
            "摘要：搭建机器\n重要度：4\n关键：",
            "摘要：搭建\n重要度: 5\n关键: U0001, U0002，U0003",
            "摘要：搭建\n重要度：5\n关键：U0001,U0001",
            "摘要：搭建\n重要度：6\n关键：U0001",
            "摘要：搭建\n关键：U0001",
            "  摘要：搭建  \n\n 重要度：3 \n关键：U0002  ",
            "摘要：搭建\n重要度：3\n关键：U0001,U0002,U0003,U0001",
        ]),
        "writer_plan": (PLAN_USER, [
            "1|B001|B002|建造|全部保留\n2|B003|B003|完成|只留关键\n主线：建造机器",
            "1|0|20|建造完成|全部保留\n主线：建造机器",
            "1|B001|B003|全片|可以大幅删减\n主线：一条",
            "1|B002|B001|倒序|全部保留\n主线：x",
            "1|B001|B002|建造|全部保留\n2|B002|B003|重叠|全部保留\n主线：x",
            "1 ｜ B001 ｜ B003 ｜ 建造 ｜ 全部保留\n主线：x",
            "1|B001|B003||全部保留\n主线：x",
            "2|B001|B003|编号错|全部保留\n主线：x",
            "1|B001|B003|建造|保留\n主线：x",
            "1|B001|B003|建造|全部保留",
            "主线：只有主线",
        ]),
        "editor_events": (EVENTS_USER, [
            '{"delete_events":["G0001"],"delete_ranges":[],"reason":"等待"}',
            '{"delete":[[0,1]],"reason":"旧格式"}',
            '{"delete_events":["U0001"],"delete_ranges":[],"reason":"越权"}',
            '{"delete_events":[],"delete_ranges":[[1,2]],"reason":"自由秒数"}',
            '{"delete_events":[],"delete_ranges":[["U0002","U0010"]],"reason":"区间"}',
            '{"delete_events":[],"delete_ranges":[["U0002"]],"reason":"半个区间"}',
            '{"delete_events":["u0002"],"delete_ranges":[],"reason":"小写"}',
            '```json\n{"delete_events":["U0010"],"delete_ranges":[],"reason":"围栏", "extra": 1.50}\n```',
            '{"delete_events":["G0001"],"delete_ranges":[]}',
            '{"delete_events":"G0001","delete_ranges":[],"reason":"字符串"}',
            '[{"delete_events":[]}]',
            'not json',
            '{"delete_events":[],"delete_ranges":[],"reason":"无","n":1e2,"big":12345678901234,"t":true,"z":null,"s":"a\\"b\\\\c\\n"}',
            '{"reason":"x","delete_events":[],"delete_ranges":[],"reason":"重复键"}',
        ]),
        "editor_ranges": (RANGES_USER, [
            '{"delete_ranges":[[12,14]],"reason":"等待"}',
            '{"delete_ranges":[[0,20]],"reason":"越界"}',
            '{"delete_ranges":[[10.0,20.25]],"reason":"边界"}',
            '{"delete_ranges":[[10,20.26]],"reason":"边界外一点"}',
            '{"delete_ranges":[[9.995,20.255]],"reason":"容差内"}',
            '{"delete_ranges":[[14,12]],"reason":"倒序"}',
            '{"delete_ranges":[[true,14]],"reason":"布尔"}',
            '{"delete_ranges":[["12",14]],"reason":"字符串"}',
            '{"delete_ranges":[[12,14,16]],"reason":"三个"}',
            '{"delete_ranges":[],"reason":"无删除"}',
            '{"delete_ranges":[[12,14]]}',
            '{"delete_ranges":"12-14","reason":"x"}',
        ]),
        "editor_step": ("当前PR序列，序列总长 30.5 秒\n0001 0~5 开场", [
            '{"done":true,"reason":"当前序列完整"}',
            '{"done":true,"delete_ranges":[[1,2]],"reason":"矛盾"}',
            '{"done":true,"delete_ranges":[],"reason":"空数组"}',
            '{"delete_ranges":[[1,2]],"reason":"删"}',
            '{"delete_ranges":[[1,31]],"reason":"越界"}',
            '{"done":false,"reason":"没写区间"}',
        ]),
        "semantic": (SEMANTIC_USER, [
            "1|speech|-\n2|speech|P\n3|filler|-",
            "1|speech|-\n2|speech|P",
            "1|speech|-\n2|noise|P\n3|laugh|x",
            "1 ｜ speech ｜ -\n2|speech|P\n3|filler|P",
            "1|speech|-\n3|speech|P\n2|filler|-",
        ]),
        "proofread": (proof, [
            "1. 压缩机开了\n2. 完成了，好的。\n3. 我们第3次试",
            "1. 压缩机开了\n2. 完成了，好的。",
            "1. 压缩机开了\n2. 完成了。\n3. 我们第3次试",
            "1. 压缩机开了\n2. 完成了，好的。\n3. 我们第4次试",
            "1. 压缩机开了\n2. 完成了，好的。\n3. 你们第3次试",
            "1. 以下是压缩机开了\n2. 完成了，好的。\n3. 我们第3次试",
            "1. 压缩机开了…\n2. 完成了，好的。\n3. 我们第3次试",
            "1. 压索机开了\n2. 完毕了，好的。\n3. 我们第3次试",
            "1. 压索机开了\n2. 全部完毕了啊，好的。\n3. 我们第3次试",
            "1. 压索机开了\n2. 完成了，好的。\n3. 总结：我们第3次试",
            "1. 压索机开了\n2. 完成了，好的。\n3. ",
        ]),
        "proofread_pipe": (PIPE_USER, [
            "41|压缩机\n42|完成了，好的。",
            "1|压缩机\n2|完成了，好的。",
            "41|压缩机\n42|完成了好的。",
            "41|压缩机\n42|完成啦，好的。",
            "41|压索机\n42|完成了，好的。\n43|多一行",
        ]),
        "subtitle_groups": (GROUP_USER, [
            '{"groups":[[1,2],[3]],"reason":"合并"}',
            '{"groups":[[1],[1]],"reason":"重复"}',
            '{"groups":[[1,2,3]],"reason":"三条"}',
            '{"groups":[[1,2,3,3]],"reason":"太多"}',
            '{"groups":[[1.0,2],[3]],"reason":"浮点"}',
            '{"groups":[[1],[2],[3]]}',
            '{"groups":[[2,1],[3]],"reason":"乱序"}',
            '{"groups":[],"reason":"空"}',
        ]),
        "subtitle_fixed": (FIXED_USER, [
            '{"fixed":["压缩机开了","世界","我们到了"]}',
            '{"fixed":["压缩机开了","世界"]}',
            '{"fixed":["压缩机开了","世界","他们到了"]}',
            '{"fixed":["压缩机开了！","世界","我们到了"]}',
            '{"fixed":["压索机开了","世界","我们到了"]}',
            '{"fixed":["压缩机开了","世界",3]}',
        ]),
        "director_keep": (KEEP_USER, ["1\n3", "NONE", "4", "1.", "", "1\n2\n3", " 2 "]),
        "director_review": (REVIEW_USER, ["OK", "ADD 2", "DROP 1\nADD 2", "NOT OK", "ADD 3", "add 1"]),
        "continuity": ("判断", ["结果：通\n理由：因果完整\n缺口：无", "结果：断\n理由：跳\n缺口：前提",
                                "结果：好\n理由：x\n缺口：无", "结果：通\n理由：x"]),
        "intro": (INTRO_USER, ["0", "1", "1\n2", "4", "一", "1 2", "01"]),
        "boundary": ("x", ["OK", "EXTEND 2", "BACK 4", "BACK 5", "ok", "EXTEND  3", "EXTEND 1\n"]),
        "retake": ("x", ['{"same":true,"a_abandoned":false,"why":"重录"}', '{"same":"yes","a_abandoned":false,"why":""}',
                         '{"same":true,"a_abandoned":true}']),
        "sentence_judge": (JUDGE_USER, [
            '[{"i":1,"keep":true,"rule":"4","why":"主要操作"},{"i":2,"keep":false,"rule":"5","why":"口水"},{"i":3,"keep":true,"rule":"none","why":"结果"}]',
            '[{"i":1,"keep":true,"rule":"4","why":"x"},{"i":3,"keep":true,"rule":"none","why":"x"}]',
            '[{"i":1.0,"keep":true,"rule":"4","why":"x"},{"i":true,"keep":false,"rule":"5","why":"x"},{"i":3,"keep":true,"rule":"none","why":"x"}]',
            '[{"i":1,"keep":1,"rule":"4","why":"x"},{"i":2,"keep":false,"rule":"5","why":"x"},{"i":3,"keep":true,"rule":"none","why":"x"}]',
            '[{"i":1,"keep":true,"rule":4,"why":"x"},{"i":2,"keep":false,"rule":"5","why":"x"},{"i":3,"keep":true,"rule":"none","why":"x"}]',
            '{"i":1}',
            '```json\n[{"i":1,"keep":true,"rule":"1","why":"x"},{"i":2,"keep":true,"rule":"2","why":"x"},{"i":3,"keep":true,"rule":"3","why":"x"}]\n```',
            '[1,2,3]',
        ]),
        "stage_labels": (STAGE_USER, [
            '[{"i":0,"s":"hook"},{"i":1,"s":"goal"},{"i":2,"s":"tease"}]',
            '[{"i":0,"s":"hook"},{"i":1,"s":"intro"},{"i":2,"s":"tease"}]',
            '[{"i":1,"s":"hook"},{"i":2,"s":"goal"},{"i":3,"s":"tease"}]',
            '[{"i":0,"s":"hook"},{"i":1,"s":"goal"}]',
        ]),
        "story_flow": (FLOW_USER, [
            '[{"start":0,"end":10.5,"type":"hook","summary":"开场"},{"start":10.5,"end":30,"type":"progress","summary":"做机器"}]',
            '[{"start":0,"end":10,"type":"hook","summary":"开场"},{"start":10.1,"end":30,"type":"result","summary":"x"}]',
            '[{"start":0,"end":10,"type":"hook","summary":"开场"},{"start":10.04,"end":30,"type":"result","summary":"x"}]',
            '[{"start":5,"end":5,"type":"hook","summary":"x"}]',
            '[{"start":0,"end":5,"type":"other","summary":"x"}]',
            '[{"start":0,"end":5,"type":"goal","summary":7}]',
            '[{"start":true,"end":5,"type":"goal","summary":"x"}]',
            '[]',
        ]),
        "legacy_delete": (RANGES_USER, [
            '{"delete":[[12,14]],"reason":"等待"}',
            '{"delete":[[0,30]],"reason":"越界"}',
            '{"delete":[],"reason":"无"}',
            '{"delete_ranges":[[12,14]],"reason":"字段名不对"}',
        ]),
        "chapter_summary": ("x", ["搭建了一台压缩机", "这一段讲的是主播先搭建了压缩机然后接上电源最后看着它转起来并且很开心", "第一句\n第二句"]),
        "json": ("x", ['{"a":1,"b":[1.0,2.50,"三"]}', '[1]', 'x', '```\n{"k":"v"}\n```']),
        "": ("x", ["  原样返回  "]),
    }
    cases = []
    for key, (user, raws) in rows.items():
        for raw in raws:
            row = {"key": key, "raw": raw, "user": user}
            try:
                row["ok"] = contracts.validate(key, raw, user)
            except ValueError as exc:
                row["error"] = str(exc)
            cases.append(row)
    return cases


def detect_cases():
    pairs = [
        ("输出JSON，delete_events和delete_ranges使用事件ID。", EVENTS_USER),
        ("输出JSON delete_ranges", RANGES_USER),
        ('输出JSON delete_ranges，或者 {"done":true}', "x"),
        ('仅输出JSON：{"groups":[[1,2]]}', GROUP_USER),
        ('仅输出JSON：{"fixed":[]}', FIXED_USER),
        ('只输出 JSON 数组，每项 {"keep": true}', JUDGE_USER),
        ("x", 'A/B 输出 {"same":..., "a_abandoned": ...}'),
        ("x", STAGE_USER),
        ("x", FLOW_USER),
        ('只输出JSON：{"delete": [[a,b]]}', "x"),
        ("给出一句话摘要，不超过 25 字", "x"),
        ("x", WRITER_USER),
        ("x", PLAN_USER),
        ("x", SEMANTIC_USER),
        ("x", _proofread_user()),
        ("x", "编号|修正后的文字\n待校对（只输出这些编号）：\n1|a"),
        ("结果：通\n缺口：无", "x"),
        ("x", "EXTEND 或 BACK"),
        ("识别自我介绍，只输出编号", "x"),
        ("x", REVIEW_USER),
        ("x", KEEP_USER),
        ("x", "只输出行号"),
        ("普通对话", "你好"),
        ("", ""),
    ]
    return [{"system": s, "user": u, "key": contracts.detect(s, u),
             "expects_json": llm_gateway._expects_json(s, u)} for s, u in pairs] + [
        {"system": s, "user": u, "key": contracts.detect(s, u), "expects_json": llm_gateway._expects_json(s, u)}
        for s, u in (("请只输出JSON", "keep 哪些"), ("JSON", "剪辑单"), ("Json 输出格式", ""), ("json", "无关"))]


def role_cases():
    rows = []
    for role in ("analyst", "writer", "editor", "director", "generic", "EDITOR", "unknown", ""):
        for contract in ("", "json", "editor_events", "writer_read", "semantic", "boundary", "nope"):
            rows.append({"role": role, "contract": contract, "text": llm_gateway._role_system(role, contract)})
    return rows


def endpoint_cases():
    bases = [
        "https://host.test", "https://host.test/v1/", "https://open.bigmodel.cn/api/paas/v4/",
        "https://dashscope.aliyuncs.com/compatible-mode/v1",
        "https://host.test/custom/chat/completions?route=x", "HTTPS://Host.Test:8443/v1#frag",
        "http://127.0.0.1:11434/v1", "https://api.anthropic.com/v1", "https://api.anthropic.com",
        "https://proxy.test/anthropic/v1/messages", "https://generativelanguage.googleapis.com/v1beta/openai",
        "https://generativelanguage.googleapis.com/v1beta/openai/", "https://g.test/v1beta?key=abc&x=",
        "https://g.test/v1beta?alt=json&a+b=c%20d", "https://user:pw@host.test/v1",
        "https://[", "https://host.test:invalid", "https://user@", "ftp://host.test", "host.test/v1",
        "https://host.test:0", "https://host.test:65536", "https://host.test:00080/v1", "  https://host.test  ",
        "https://[::1]:8080/v1", "", "https://ho st.test/v1",
    ]
    rows = []
    for base in bases:
        for protocol, fn in (("openai", lambda b: llm_gateway._openai_endpoint(b)),
                             ("anthropic", lambda b: llm_gateway._anthropic_endpoint(b)),
                             ("gemini", lambda b: llm_gateway._gemini_endpoint(b, "gemini-2.5 flash/x", "k e+y/1"))):
            row = {"base": base, "protocol": protocol}
            try:
                row["url"] = fn(base)
            except llm_gateway.APIRequestError as exc:
                row["error"] = str(exc)
            rows.append(row)
    for base, key in (("https://g.test/v1beta", ""), ("https://g.test/v1beta?key=own", "k"),
                      ("https://g.test/v1beta/models/m:generateContent", "k")):
        row = {"base": base, "protocol": "gemini-plain", "key": key}
        row["url"] = llm_gateway._gemini_endpoint(base, "m", key)
        rows.append(row)
    for url in ("https://u:p@host.test/a?key=1#f", "http://host.test", "not a url", "https://[bad"):
        rows.append({"base": url, "protocol": "public", "url": llm_gateway._public_endpoint(url)})
    return rows


def redact_cases():
    settings = {"enabled": True, "provider": "openai", "protocol": "openai",
                "base_url": "https://url-user:url-password@host.test/v4?key=query-secret&empty=",
                "model": "m", "api_key": "private key/+", "headers": {"X-Private": "header-secret", "X-Empty": ""}}
    client = llm_gateway.OpenAICompatibleClient(settings, role="editor")
    texts = [
        'bad https://url-user:url-password@host.test/v4?key=query-secret Bearer private key/+ '
        'X-Private=header-secret {"api_key":"extra-secret"}',
        "HTTP 401：{\"error\": \"invalid api-key: sk-123\", \"authorization\": 'Bearer zzz'}",
        "private%20key%2F%2B and private+key%2F%2B leaked; access_token=abc&key=def x-api-key: ghi",
        "see http://host.test/path?token=1 and https://a.test",
        "",
    ]
    return [{"text": t, "safe": client._redact(t)} for t in texts]


def correction_cases():
    table = "压缩机 ← 压索机\n水槽无战事 ← 水超乌战士,水槽 战士\n# 注释\n【分类】\n辐照器|辅照器，浮照器\n我的世界\n吉他手"
    pairs = proofread.known_pairs_from_table(table)
    rows = [
        ("压索机开了", "压缩机开了"), ("压索机开了", "压缩机开了！"), ("完成了", "完成了"), ("完成了", " "),
        ("我们到了", "你们到了"), ("我到了", "他到了"), ("给我看看", "给他看看"), ("我的世界真好", "我的世界真号"),
        ("第3次", "第4次"), ("三个人", "四个人"), ("主播：好的", "观众：好的"), ("好的", "以下是：好的"),
        ("好的", "总结：好的"), ("好的…", "好的"), ("好...的", "好…的"), ("今天天气真不错啊", "今天天汽真不错啊"),
        ("今天天气真不错啊", "明天天汽真不措呀"), ("abc", "abd"), ("水超乌战士来了", "水槽无战事来了"),
        ("辅照器", "辐照器"), ("吉他手弹吉他", "吉他手弹吉它"), ("其他人说", "其它人说"), ("他们在", "她们在"),
        ("你好", "您好"), ("嗯嗯嗯", "嗯嗯"), ("一二三", "一二四"), ("百分之50%", "百分之50％"), ("1,000块", "1000块"),
        ("A：你好", "A:你好"), ("咱俩去", "咱们去"),
    ]
    out = [{"old": old, "new": new, "problem": proofread.correction_violation(old, new, pairs)} for old, new in rows]
    return {"table": table, "pairs": [list(p) for p in pairs], "cases": out,
            "table_cases": [{"table": t, "pairs": [list(p) for p in proofread.known_pairs_from_table(t)]} for t in (
                "", "a|b", "压缩机 ← 压索机、压锁机", "  # x\n（说明）\n单个词\nx", "abc def ← ghi",
                "很长很长很长很长很长很长很长很长很长很长很长很长很长很长很长很长很长很长很长很长很长",
                "a ← b ← c", "名字|", "|错")]}


def signature_cases():
    rows = []
    base = {"enabled": True, "provider": "deepseek", "protocol": "openai", "base_url": "https://api.deepseek.com/v1",
            "model": "deepseek-chat", "api_key": "sk-1", "headers": {}}
    variants = [base, dict(base, api_key="sk-2"), dict(base, model="other"), dict(base, headers={"X-A": "1", "B": "中文"}),
                dict(base, enabled=False), dict(base, provider="anthropic", protocol="anthropic", base_url="")]
    for item in variants:
        rows.append({"settings": item, "signature": llm_gateway.backend_signature(item)})
    return rows


def settings_cases():
    import llm_config
    rows = []
    homes = [
        ({"llm_provider": "deepseek", "llm_api_key": " sk-x ", "llm_api_model": " chat ", "llm_api_timeout": 30},
         {"api": {"headers": {"X-Llm": "1", " X-Pad ": 2}}}, {}),
        ({"llm_provider": "gemini", "llm_api_base_url": "", "llm_api_headers": "{\"X-App\": \"a\", \"X-Llm\": \"from app\"}"},
         {"api": {"headers": {"X-Llm": "1"}}}, {}),
        ({"llm_provider": "nope", "llm_api_timeout": "999"}, None, {}),
        ({"llm_provider": "anthropic", "llm_api_timeout": 0, "llm_api_headers": "not json"}, None, {}),
        ({"llm_provider": "openai"}, None, {"SMARTCUT_AI_PROVIDER": "Moonshot", "SMARTCUT_AI_MODEL": "kimi",
                                             "SMARTCUT_AI_API_KEY": "env-key", "SMARTCUT_AI_TIMEOUT": "45.9",
                                             "SMARTCUT_AI_HEADERS": "{\"X-Env\": \"e\"}",
                                             "SMARTCUT_AI_BASE_URL": " https://env.test/v1 "}),
        (None, None, {}),
    ]
    clean = {key: value for key, value in os.environ.items() if not key.startswith("SMARTCUT_AI_")}
    for app, llm, env in homes:
        with tempfile.TemporaryDirectory() as home:
            os.makedirs(os.path.join(home, "conf"))
            if app is not None:
                with open(os.path.join(home, "conf", "settings.json"), "w", encoding="utf-8") as handle:
                    json.dump(app, handle, ensure_ascii=False)
            if llm is not None:
                with open(os.path.join(home, "conf", "llm.json"), "w", encoding="utf-8") as handle:
                    json.dump(llm, handle, ensure_ascii=False)
            with mock.patch.dict(os.environ, dict(clean, **env), clear=True):
                result = llm_config.api_settings(base_dir=home)
                signature = llm_gateway.backend_signature(result)
        rows.append({"settings": app, "llm": llm, "env": env, "result": result, "signature": signature})
    return rows


def cases():
    return [{"contracts": contract_cases(), "detect": detect_cases(), "roles": role_cases(),
             "endpoints": endpoint_cases(), "redact": redact_cases(), "corrections": correction_cases(),
             "signatures": signature_cases(), "settings": settings_cases()}]
