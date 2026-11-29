# -*- coding: utf-8 -*-
"""Python built-ins the C# port reproduces exactly.

float repr() and round(), json.dumps string escaping, str.splitlines() and
strip(), float()/int() on text, and ntpath (os.path on Windows).
"""
from __future__ import annotations

import json
import math
import ntpath
import os
import random
import struct

NAME = "py_compat"

FIXED_FLOATS = [
    0.0, -0.0, 1.0, -1.0, 0.1, 0.2, 0.3, 0.5, 1.5, 2.5, -2.5, 2.675, 1.005,
    0.125, 0.375, 0.0005, 0.0015, 0.0025, 1.0005, 0.30000000000000004,
    1 / 3, 2 / 3, 100.0, 123.456, 1e15, 1e16, 1e17, 1e22, 1e100, 1e-4,
    1e-5, 1.5e-5, 1e-7, 5e-7, 2.5e-6, 9999999999999998.0,
    1234567890123456.0, 12345678901234567.0, 5e-324, 2.2250738585072014e-308,
    1.7976931348623157e308, 3600.0004999999, 123456.123456789, 0.0001,
    0.00011, 0.001, 254016000000.0, -123.4565, 4.0005, 7.0000005,
]

JSON_STRINGS = [
    "", "abc", 'say "hi"', "back\\slash", "line\nbreak\r\ttab\b\f",
    "\x00\x01\x1f\x7f", "中文路径", "emoji 😀 and 𝄞", "\u2028\u2029",
    "é ü ß", "~ !", "/slash/", "\ufeff", "\u0085",
]

LINE_TEXTS = [
    "", "\n", "a", "a\n", "a\nb", "a\r\nb", "a\rb", "a\n\nb", "a\r\n\r\nb\r",
    "a\x0bb\x0cc\x1cd\x1de\x1ef\x1fg", "a\x85b\u2028c\u2029d", "\r\n", "x\r\r\ny",
]

STRIP_TEXTS = [
    "", " a ", "\t\n a b \r\n", "\x1c\x1d\x1e\x1fx\x1f", "\xa0x\u3000",
    "\u200bx\u200b", "\u2000\u200ax\u202f\u205f", "\x85x\x85", "\ufeffx",
]

FLOAT_TEXTS = [
    "0", "1", "-1", "+1", "1.5", " 2.5 ", "1.", ".5", ".", "1e3", "1E-3", "1e+3",
    "1_000", "1__000", "_1", "1_", "1_0.5_5", "1e1_0", "inf", "-inf", "+Infinity",
    "nan", "-NaN", "infinity", "in", "1e400", "-1e400", "1e-400", "0x10", "1,5",
    "", "  ", "abc", "1.5.5", "--1", "+-1", "\t3\n", "١٢", "\u00a07\u3000",
    "\x1c5", "0.000", "10.000", "123.456", "-0", "-0.0", "00012", "1e", "e1", "1.e5",
]

INT_TEXTS = [
    "0", "1", "-1", "+7", " 12 ", "1_000", "1__0", "_1", "1_", "1.0", "", " ",
    "abc", "١٢", "０７", "0012", "9223372036854775807", "--1", "\t5\n", "1e3",
    "\u00a09", "\x1c9",
]

PATHS = [
    "C:/a/b.mp4", "C:\\a\\..\\b\\.\\c.mp4", "c:\\Users\\张三\\视频\\Clip.MP4",
    "D:\\x\\", "D:/x//y///z.mp4", "\\\\server\\share\\dir\\f.mp4",
    "\\\\server\\share", "//server/share/a.mp4", "media\\a.mp4", "./a/../b.mp4",
    "..\\up.mp4", "", ".", "\\rooted\\x.mp4", "C:\\", "C:\\..\\x.mp4",
    "\\\\?\\C:\\long\\path.mp4", "C:\\a\\b\\..\\..\\..\\c.mp4",
    "E:\\ÄÖÜ\\Ελληνικά\\ПРИВЕТ.mp4",
]


def _floats(rng):
    values = list(FIXED_FLOATS)
    for exponent in range(-12, 23):
        for _ in range(30):
            values.append(rng.random() * 10.0 ** exponent)
    for _ in range(500):
        values.append(round(rng.uniform(-100000.0, 100000.0), rng.randint(0, 9)))
    for _ in range(500):
        value = struct.unpack("<d", struct.pack("<Q", rng.getrandbits(64)))[0]
        if math.isfinite(value):
            values.append(value)
    for _ in range(300):
        whole = rng.randint(-10 ** 7, 10 ** 7)
        values.append((whole + 0.5) / 1000.0)
        values.append((whole + 0.5) / 1000000.0)
    return values


def _float_case(value):
    case = {
        "kind": "float", "x": value, "repr": repr(value),
        "round0": round(value, 0), "round3": round(value, 3),
        "round6": round(value, 6),
        "g": format(value, "g"), "f2": "%.2f" % value, "f6": "%.6f" % value,
    }
    if abs(value) < 2.0 ** 53:
        case["round_int"] = round(value)
    return case


def _sum_lists(rng):
    lists = [[], [-0.0], [-0.0, 0.0], [0.1] * 10, [1e16, 1.0, -1e16], [1e100, 1.0, -1e100],
             [0.1, 0.2, 0.3], [3.0, -1e-17, 1e-17], [2.0 ** 53, 1.0, 1.0]]
    for _ in range(400):
        scale = 10.0 ** rng.randint(-6, 12)
        lists.append([round(rng.uniform(-scale, scale), rng.randint(0, 9))
                      for _ in range(rng.randint(1, 30))])
    for _ in range(100):
        lists.append([rng.choice([1e15, -1e15, 0.001, 3.3, -7.25, 1e-9])
                      for _ in range(rng.randint(2, 12))])
    return lists


def _parsed(convert, text):
    try:
        return convert(text)
    except ValueError:
        return None


def cases():
    rng = random.Random(20261129)
    out = [_float_case(value) for value in _floats(rng)]
    out += [{"kind": "sum", "values": values, "result": sum(values)}
            for values in _sum_lists(rng)]
    out += [{"kind": "json_string", "s": s, "json": json.dumps(s)}
            for s in JSON_STRINGS]
    out += [{"kind": "splitlines", "s": s, "lines": s.splitlines()}
            for s in LINE_TEXTS]
    out += [{"kind": "strip", "s": s, "strip": s.strip()} for s in STRIP_TEXTS]
    for text in FLOAT_TEXTS:
        value = _parsed(float, text)
        out.append({"kind": "float_text", "s": text,
                    "value": None if value is None else repr(value)})
    out += [{"kind": "int_text", "s": text, "value": _parsed(int, text)}
            for text in INT_TEXTS]
    cwd = os.getcwd()
    for path in PATHS:
        out.append({
            "kind": "path", "p": path, "cwd": cwd,
            "normpath": ntpath.normpath(path),
            "abspath": ntpath.abspath(path),
            "normcase": ntpath.normcase(path),
            "norm_key": ntpath.normcase(ntpath.abspath(path)),
        })
    return out
