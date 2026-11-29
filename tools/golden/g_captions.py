# -*- coding: utf-8 -*-
"""Reference outputs of subtitles.py's caption text, pagination and SRT writing."""
from __future__ import annotations

import os
import random
import re
import tempfile

import subtitles

NAME = "captions"

CLEAN_TEXTS = [
    "", "   ", "你好……世界", "你好…，世界", "好的。……。然后", "好的，……，然后",
    "test...ok", "test..ok", "a. . .b", "我们⋯⋯走吧", "结束。。。开始", "结束。。开始",
    "多个  空格\t和制表", "第一行\n\n第二行…", "OK…行", "…开头", "结尾…", "😀……😀",
    "嗯……好的！……？", "a…b…c", "……", "a\r\nb… c",
]

CHUNK_TEXTS = [
    "", "好", "嗯", "嗯 好的", "我们今天来做一个新的机器然后把材料放进去看看效果怎么样",
    "这个东西其实很简单 我们先把它放到这里 然后再看下一步",
    "如果你觉得这个方法不好的话那么我们可以换一个方法来做因为这样更快",
    "把我们的东西放到箱子里面去然后再拿出来看看到底有没有问题出现",
    "OK let's go 然后 we will build it", "第一句话。第二句话！第三句？",
    "呃 这个 呃 那个 就是说 我们要 做一个 很长很长很长很长很长的句子",
    "物品栏里面有很多材料物品可以用来合成新的东西所以要好好利用",
    "现在开始后续的步骤上面下面左边右边这里那里都要看一看才行",
    "A1B2C3D4E5F6G7H8I9J0K1L2M3N4O5", "😀😀😀😀😀我们😀😀😀😀😀然后😀😀😀😀😀",
    "好的，那么，接下来，我们，就，开始，吧。", "行 好 行 好 行 好 行 好 行 好 行 好",
]


def _random_sentence(rng):
    pieces = ["我们", "然后", "这个", "材料", "放进去", "看看", "效果", "所以", "OK", "test",
              "嗯", "呃", "好的", "其实", "把我们", "机器", "合成", "一下", "😀", "……", "。",
              "，", "！", " ", "  ", "因为", "这样的话", "123"]
    return "".join(rng.choice(pieces) for _ in range(rng.randint(1, 25)))


def _words_for(rng, text, start, end, broken=False):
    compact = re.sub(r"\s+", "", text)
    tokens = []
    i = 0
    while i < len(compact):
        n = rng.randint(1, 3)
        tokens.append(compact[i:i + n])
        i += n
    if not tokens:
        return []
    words = []
    span = max(end - start, 0.01)
    t = start
    for token in tokens:
        width = span / len(tokens)
        word = {"start": round(t, 3), "end": round(t + width * rng.uniform(0.5, 1.0), 3)}
        word["word" if rng.random() < 0.5 else "text"] = token
        if rng.random() < 0.3:
            word["probability"] = round(rng.uniform(0.0, 1.0), 3)
        words.append(word)
        t += width
    if broken and words:
        choice = rng.random()
        if choice < 0.3:
            words.pop()
        elif choice < 0.6:
            words[0]["start"] = words[0]["end"] + 1.0
        else:
            words[-1].pop("end", None)
    return words


def _segments(rng, count):
    rows = []
    evidence = []
    t = rng.uniform(0.0, 5.0)
    for _ in range(count):
        text = rng.choice(CHUNK_TEXTS[1:] + [_random_sentence(rng)])
        start = round(t, 3)
        end = round(t + rng.choice([0.02, 0.3, 1.5, 4.0, rng.uniform(0.5, 12.0)]), 3)
        rows.append([start, end, text])
        style = rng.random()
        if style < 0.35:
            evidence.append({"words": _words_for(rng, text, start, end)})
        elif style < 0.5:
            evidence.append({"words": _words_for(rng, text, start, end, broken=True)})
        elif style < 0.6:
            evidence.append(_words_for(rng, text, start, end))
        else:
            evidence.append({})
        t = end + rng.choice([-0.5, -0.01, 0.0, 0.2, 1.0])
    return rows, evidence


def cases():
    rng = random.Random(20261130)
    out = []
    for text in CLEAN_TEXTS:
        out.append({"fn": "clean_caption_text", "text": text,
                    "result": subtitles.clean_caption_text(text)})
    texts = CHUNK_TEXTS + [_random_sentence(rng) for _ in range(250)]
    for text in texts:
        target, maximum, minimum = rng.choice([(15, 15, 6), (10, 12, 4), (20, 25, 8), (4, 4, 2), (0, 0, 0)])
        out.append({"fn": "semantic_caption_chunks", "text": text, "target": target,
                    "max": maximum, "min": minimum,
                    "result": subtitles.semantic_caption_chunks(
                        text, target_chars=target, max_chars=maximum, min_chars=minimum)})
        mc, ml = rng.choice([(15, 1), (8, 2), (1, 1), (20, 3), (5, 1)])
        out.append({"fn": "_wrap", "text": text, "max_chars": mc, "max_lines": ml,
                    "result": subtitles._wrap(text, mc, ml)})
        out.append({"fn": "_balanced_pages", "text": text, "max_chars": mc, "max_lines": ml,
                    "result": subtitles._balanced_pages(text, mc, ml)})
    for _ in range(200):
        text = _random_sentence(rng)
        start = round(rng.uniform(0.0, 50.0), 3)
        end = round(start + rng.uniform(0.1, 8.0), 3)
        words = _words_for(rng, text, start, end, broken=rng.random() < 0.3)
        times = subtitles._word_boundary_times(text, words, start, end)
        out.append({"fn": "_word_boundary_times", "text": text, "words": words,
                    "start": start, "end": end,
                    "result": None if times is None else sorted(times.items())})
    for _ in range(200):
        rows, evidence = _segments(rng, rng.randint(0, 8))
        mc, ml = rng.choice([(15, 1), (8, 2), (12, 1), (20, 2)])
        with_words = rng.random() < 0.7
        style = {"max_chars": mc, "max_lines": ml}
        out.append({"fn": "paginate_segments", "segments": rows, "max_chars": mc, "max_lines": ml,
                    "word_segments": evidence if with_words else None,
                    "result": subtitles.paginate_segments(
                        rows, style, mc, evidence if with_words else None)})
        normalized, repairs = subtitles.normalize_caption_overlaps(rows, return_repairs=True)
        out.append({"fn": "normalize_caption_overlaps", "segments": rows,
                    "result": {"segments": normalized, "repairs": repairs}})
        paginated = rng.random() < 0.3
        handle, path = tempfile.mkstemp(suffix=".srt")
        os.close(handle)
        try:
            _path, count = subtitles.write_srt(
                {}, path, style=style, max_chars=mc, segments=rows,
                word_segments=evidence if with_words else None, paginated=paginated)
            with open(path, "rb") as source:
                written = source.read().decode("utf-8")
        finally:
            os.remove(path)
        out.append({"fn": "write_srt", "segments": rows, "max_chars": mc, "max_lines": ml,
                    "word_segments": evidence if with_words else None, "paginated": paginated,
                    "result": {"text": written, "count": count}})
    stamps = [0.0, -1.0, 0.0004, 0.0005, 0.0015, 0.9995, 0.9999, 1.0, 59.9995, 59.999, 60.0,
              3599.9995, 3600.0, 3661.123, 86399.999, 360000.5, 12.3456, 7.0005]
    stamps += [round(rng.uniform(0.0, 20000.0), rng.randint(0, 6)) for _ in range(300)]
    for t in stamps:
        out.append({"fn": "_tc_srt", "t": t, "result": subtitles._tc_srt(t)})
    return out
