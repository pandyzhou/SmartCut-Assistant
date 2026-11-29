# -*- coding: utf-8 -*-
"""Reference outputs of the glossary corrections index_video applies after recognition.

The block is reproduced exactly as index_video runs it (fix_names, termbase's
explicit aliases, terms.correct_segments when a full dictionary exists,
proofread's canonical spellings), on random glossaries in throwaway home
folders, with the module paths pointed at them.
"""
from __future__ import annotations

import base64
import os
import random
import shutil
import tempfile

import index
import proofread
import termbase
import terms

NAME = "terms"

PAIRS = [("水槽无战事", ["水槽乌战事", "水草无战事", "水槽 战士"]), ("子枫", ["子凤", "子缝"]), ("硅岩", ["硅盐", "归岩"]),
         ("硅岩锭", ["硅岩定", "硅盐定"]), ("氧化", ["养化"]), ("氧化铀", ["氧化油"]), ("下界合金", ["下届合金"]),
         ("机械动力", ["机械东西"]), ("应用能源", ["AE2", "应用能原"]), ("青金石", ["氢金石"]),
         ("福鲁伊克斯水晶", ["弗里克斯水晶"]), ("高纯福鲁伊克斯水晶", ["高层弗里克斯水晶"]), ("铁锭", ["铁定"]),
         ("铁锭块", ["铁定"])]  # the last two make 铁定 ambiguous
FILLER = "我们今天先把这个做好然后再去挖矿就可以了对吧 ，。"


def _terms_text(rng):
    lines = []
    for right, wrongs in rng.sample(PAIRS, rng.randint(0, len(PAIRS))):
        shape = rng.random()
        if shape < 0.6:
            lines.append("%s|%s" % (right, rng.choice([",", "，"]).join(rng.sample(wrongs, rng.randint(1, len(wrongs))))))
        elif shape < 0.7:
            lines.append(right)
        elif shape < 0.8:
            lines.append("  %s  |  %s , " % (right, wrongs[0]))
        else:
            lines.append("# %s|%s" % (right, wrongs[0]))
    if rng.random() < 0.3:
        lines.insert(0, "# 字幕术语表")
    if rng.random() < 0.2:
        lines.append("")
    return lines


def _names_text(rng):
    lines = []
    for right, wrongs in rng.sample(PAIRS, rng.randint(0, 5)):
        sep = rng.choice([",", "，", " ", " , "])
        lines.append("%s|%s" % (right, sep.join(wrongs)))
    if rng.random() < 0.3:
        lines.append("子枫=子枫")
    return lines


def _encode(rng, lines):
    data = rng.choice(["\n", "\r\n"]).join(lines).encode("utf-8")
    if rng.random() < 0.15:
        data = b"\xef\xbb\xbf" + data
    return data


def _sentence(rng):
    parts = []
    for _ in range(rng.randint(1, 6)):
        if rng.random() < 0.55:
            right, wrongs = rng.choice(PAIRS)
            parts.append(rng.choice(wrongs + [right]))
        else:
            parts.append("".join(rng.choice(FILLER) for _ in range(rng.randint(1, 5))))
    text = "".join(parts)
    return rng.choice([text, " " + text + " ", "", "  "]) if rng.random() < 0.15 else text


def _chain(home, text_segs):
    """index_video's correction block, verbatim apart from logging."""
    saved = (index.BASE_DIR, termbase.TERMS_FILE, terms.USER_TERMS_FILE, list(terms.DICT_CANDIDATES),
             proofread.CONF_DIR, proofread.TERMS_PATH)
    index.BASE_DIR = home
    termbase.TERMS_FILE = os.path.join(home, "conf", "terms.txt")
    terms.USER_TERMS_FILE = termbase.TERMS_FILE
    terms.DICT_CANDIDATES[:] = [os.path.join(home, "kb", "术语_全量.txt"), os.path.join(home, "conf", "asr_terms.txt")]
    proofread.CONF_DIR = os.path.join(home, "conf")
    proofread.TERMS_PATH = termbase.TERMS_FILE
    try:
        _fixed, _nfix = index.fix_names(text_segs)
        if _nfix:
            text_segs = _fixed
        try:
            _fixed, _n = termbase.apply_to_segments([list(x) for x in text_segs])
            if _n:
                text_segs = [(a, b, t) for a, b, t in _fixed]
        except Exception:  # noqa: BLE001
            pass
        try:
            _st = terms.load(force=True)
            if _st.get("terms"):
                text_segs, _n, _ex = terms.correct_segments(text_segs)
        except Exception:  # noqa: BLE001
            pass
        try:
            _items = [(str(_k), str(_s[2]).strip()) for _k, _s in enumerate(text_segs)
                      if len(_s) > 2 and str(_s[2]).strip()]
            if _items:
                _pairs, _table = proofread.load_terms()
                _known = proofread.known_pairs_from_table(_table)
                _changes = {_cid: _fixed for _cid, _text in _items
                            for _fixed in [proofread._canonical_terms(_text, _known)] if _fixed != _text}
                if _changes:
                    text_segs = [(s[0], s[1], _changes.get(str(k), s[2])) if len(s) > 2 else s
                                 for k, s in enumerate(text_segs)]
        except Exception:  # noqa: BLE001
            pass
    finally:
        (index.BASE_DIR, termbase.TERMS_FILE, terms.USER_TERMS_FILE, terms.DICT_CANDIDATES[:],
         proofread.CONF_DIR, proofread.TERMS_PATH) = saved
    return text_segs


def cases():
    rng = random.Random(20261202)
    out = [{"fn": "default_terms", "text": proofread.DEFAULT_TERMS}]
    for i in range(160):
        home = tempfile.mkdtemp(prefix="sc_terms_")
        try:
            files = {}
            if rng.random() < 0.8:
                files["conf/terms.txt"] = _encode(rng, _terms_text(rng))
            if rng.random() < 0.5:
                files["conf/asr_terms.txt"] = _encode(rng, _names_text(rng))
            if rng.random() < 0.3:
                files["kb/术语_全量.txt"] = _encode(rng, [rng.choice(["硅岩锭", "x", "# 注释", "a=铁锭块"])
                                                       for _ in range(rng.randint(0, 3))])
            for rel, data in files.items():
                path = os.path.join(home, *rel.split("/"))
                os.makedirs(os.path.dirname(path), exist_ok=True)
                with open(path, "wb") as handle:
                    handle.write(data)
            segs = [(round(k * 2.5, 2), round(k * 2.5 + 2.0, 2), _sentence(rng)) for k in range(rng.randint(0, 8))]
            if i % 25 == 0:
                segs = [(0.0, 1.0, "  "), (1.0, 2.0, "")]
            result = _chain(home, list(segs))
            created = os.path.join(home, "conf", "terms.txt")
            out.append({"fn": "chain", "files": {rel: base64.b64encode(data).decode("ascii") for rel, data in files.items()},
                        "segs": [list(s) for s in segs], "result": [list(s) for s in result],
                        "terms_file": base64.b64encode(open(created, "rb").read()).decode("ascii")
                        if os.path.isfile(created) else None})
        finally:
            shutil.rmtree(home, ignore_errors=True)
    return out
