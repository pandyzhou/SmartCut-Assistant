# -*- coding: utf-8 -*-
"""Reference outputs of index.asr_profile (and asr_hints behind it).

Random glossaries, settings and environment variables in throwaway home folders,
plus the repository's own configuration. The C# port must produce the same
profile and, above all, the same signature, or index_freshness would treat every
index the C# analyzer writes as stale.
"""
from __future__ import annotations

import base64
import json
import os
import random
import shutil
import tempfile

import index

NAME = "asr_profile"

TERMS = ["子枫", "水槽无战事", "六氟化铀", "AE2", "ae2", "Ae2", "机械动力", "  机械   动力  ", "机械\t动力",
         "a", "超过十六个字的一个非常非常长的术语名字啊", "x{y}", "井#号", "Ä", "ÄÖ", "straße", "STRASSE", "ﬁre",
         "fire", "通用机械", "下界", "下界合金", "富硅岩燃料", "氟化氢", "我的世界", "MC", "mc", "格雷科技", "GT",
         "十六个字十六个字十六个字十六个字", "十七个字十七个字十七个字十七个字十"]
FILES = ("conf/asr_terms.txt", "conf/terms.txt", "models/asr/term.txt", "kb/04_游戏机制.txt")
SETTINGS = [None, {}, {"model": "large-v3-turbo"}, {"model": ""}, {"model": "  medium  "}, {"model": 3},
            {"model": None}, {"asr_batch": "4"}, {"asr_batch": 2.7}, {"asr_batch": -1}, {"asr_batch": "abc"},
            {"asr_batch": None}, {"asr_batch": True}, {"asr_batch": " 8 "}, {"asr_batch": [1]},
            {"model": "small", "asr_batch": 16, "api_key": "x"}, "BOM", "BROKEN", "LIST"]
ENV_MODEL = [None, "", "medium", " large-v3 "]
ENV_BEAM = [None, "3", " 7 ", "0", "-2", "x", "5.0", "12"]


def _line(rng):
    term = rng.choice(TERMS)
    shape = rng.random()
    if shape < 0.35:
        return term
    if shape < 0.6:
        return "%s|%s" % (term, ",".join(rng.sample(TERMS, rng.randint(1, 3))))
    if shape < 0.7:
        return "错写=%s" % term
    if shape < 0.8:
        return "# %s" % term
    if shape < 0.88:
        return ""
    return "  %s  |  %s" % (term, rng.choice(TERMS))


def _file_bytes(rng):
    lines = [_line(rng) for _ in range(rng.randint(0, 14))]
    newline = rng.choice(["\n", "\r\n", "\r"])
    data = newline.join(lines).encode("utf-8")
    if rng.random() < 0.2:
        data = b"\xef\xbb\xbf" + data
    return data


def _settings_bytes(value):
    if value == "BOM":
        return b"\xef\xbb\xbf" + json.dumps({"model": "medium"}).encode("utf-8")
    if value == "BROKEN":
        return b"{\"model\": "
    if value == "LIST":
        return b"[1, 2]"
    return json.dumps(value, ensure_ascii=False).encode("utf-8")


def _profile(home, env, model):
    saved_base = index.BASE_DIR
    saved_env = {key: os.environ.get(key) for key in ("ASR_MODEL", "ASR_BEAM")}
    index.BASE_DIR = home
    try:
        for key in ("ASR_MODEL", "ASR_BEAM"):
            if env.get(key) is None:
                os.environ.pop(key, None)
            else:
                os.environ[key] = env[key]
        return index.asr_profile(model)
    finally:
        index.BASE_DIR = saved_base
        for key, value in saved_env.items():
            if value is None:
                os.environ.pop(key, None)
            else:
                os.environ[key] = value


def cases():
    rng = random.Random(20261131)
    out = []
    for i in range(120):
        home = tempfile.mkdtemp(prefix="sc_asr_")
        try:
            files = {}
            for rel in FILES:
                if rng.random() < 0.7:
                    files[rel] = _file_bytes(rng)
            setting = SETTINGS[i % len(SETTINGS)]
            if setting is not None:
                files["conf/settings.json"] = _settings_bytes(setting)
            for rel, data in files.items():
                path = os.path.join(home, *rel.split("/"))
                os.makedirs(os.path.dirname(path), exist_ok=True)
                with open(path, "wb") as handle:
                    handle.write(data)
            env = {"ASR_MODEL": rng.choice(ENV_MODEL), "ASR_BEAM": rng.choice(ENV_BEAM)}
            model = rng.choice([None, None, "", "large-v3-turbo"])
            out.append({"files": {rel: base64.b64encode(data).decode("ascii") for rel, data in files.items()},
                        "env": env, "model": model, "result": _profile(home, env, model)})
        finally:
            shutil.rmtree(home, ignore_errors=True)
    # The repository's own glossaries and settings, as CI checks them out.
    out.append({"repo": True, "env": {}, "model": None, "result": _profile(index.BASE_DIR, {}, None)})
    return out
