# -*- coding: utf-8 -*-
"""Reference outputs of pr_subtitles.to_traditional / to_simplified (OpenCC s2t / t2s)."""
from __future__ import annotations

import os
import random

import opencc
import pr_subtitles

NAME = "opencc"

FIXED = [
    "", "   ", "后台开发", "发型设计", "头发很长", "我们后来去了台湾", "这个机器里面有很多零件",
    "简体中文，繁體中文。", "干燥的天气", "皇后的后面", "一干二净", "面条和表面", "𠮷野家",
    "😀发", "了解了", "范进中举", "只有一只", "後臺開發", "髮型設計", "a-b,c.d?e!f*g",
    "“引号”和‘单引号’", "空格  和\t制表\n换行", "　全角空格",
]


def _keys(name):
    path = os.path.join(os.path.dirname(opencc.__file__), "dictionary", name)
    with open(path, encoding="utf-8") as handle:
        return [line.strip().split("\t")[0] for line in handle if line.strip()]


def _text(rng, phrases, chars, separators):
    parts = []
    for _ in range(rng.randint(1, 12)):
        roll = rng.random()
        if roll < 0.35:
            parts.append(rng.choice(phrases))
        elif roll < 0.7:
            parts.append(rng.choice(chars))
        elif roll < 0.85:
            parts.append(rng.choice(separators))
        else:
            parts.append(rng.choice("abc123我的了是发后"))
    return "".join(parts)


def cases():
    rng = random.Random(20261130)
    s2t = pr_subtitles._converter("s2t")
    t2s = pr_subtitles._converter("t2s")
    separators = list("-,.?!*　，。、；：？！…“”‘’『』「」（）《》 \t\n") + ["  "]
    st_phrases, st_chars = _keys("STPhrases.txt"), _keys("STCharacters.txt")
    ts_phrases, ts_chars = _keys("TSPhrases.txt"), _keys("TSCharacters.txt")
    out = []
    for text in FIXED:
        out.append({"fn": "to_traditional", "text": text,
                    "result": pr_subtitles.to_traditional(text, converter=s2t)})
        out.append({"fn": "to_simplified", "text": text,
                    "result": pr_subtitles.to_simplified(text, converter=t2s)})
    for _ in range(600):
        text = _text(rng, st_phrases, st_chars, separators)
        out.append({"fn": "to_traditional", "text": text,
                    "result": pr_subtitles.to_traditional(text, converter=s2t)})
    for _ in range(400):
        text = _text(rng, ts_phrases, ts_chars, separators)
        out.append({"fn": "to_simplified", "text": text,
                    "result": pr_subtitles.to_simplified(text, converter=t2s)})
    return out
