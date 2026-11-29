# -*- coding: utf-8 -*-
"""Score the ASR spike: character error rate, utterance boundaries, speed.

    python tools/asr_spike/evaluate.py <data dir> <results dir> <report dir>

<data dir>/manifest.json is what prepare.py wrote; every <results dir>/*.json is
one engine's output (see README.md in this folder). Writes report.md and
report.json into <report dir>, and appends the table to $GITHUB_STEP_SUMMARY.

Text is compared after the same normalisation for every engine: NFKC,
traditional to simplified (OpenCC, as the app does), lower case, digits written
as Chinese digit characters (so "1980" and "一九八零" agree), and everything but
letters and digits removed. The error rate is over the whole recording, aligned
once, so engines that cut sentences differently are judged the same way.
"""
from __future__ import annotations

import json
import os
import statistics
import sys
import unicodedata

from rapidfuzz.distance import Levenshtein

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, ROOT)

import pr_subtitles  # noqa: E402

DIGITS = str.maketrans("0123456789〇", "零一二三四五六七八九零")
# A recognised unit this far from any speech counts as made up in a pause.
GAP_MARGIN = 0.30


def normalize(text):
    text = unicodedata.normalize("NFKC", text or "")
    text = pr_subtitles.to_simplified(text)
    text = text.lower().translate(DIGITS)
    return "".join(ch for ch in text if ch.isalnum())


def units(result):
    """Words with times where the engine gives them, else whole segments."""
    out = []
    for segment in result.get("segments") or []:
        words = segment.get("words") or []
        if words:
            out += [(float(w["start"]), float(w["end"]), str(w.get("text") or "")) for w in words]
        else:
            out.append((float(segment["start"]), float(segment["end"]), str(segment.get("text") or "")))
    return sorted(out, key=lambda unit: (unit[0], unit[1]))


def windows(utterances, duration):
    """Split the recording into one window per utterance, cutting each pause in half."""
    bounds = []
    for i, utt in enumerate(utterances):
        start = 0.0 if i == 0 else (utterances[i - 1]["offset"] + utterances[i - 1]["duration"] + utt["offset"]) / 2
        end = duration if i == len(utterances) - 1 else \
            (utt["offset"] + utt["duration"] + utterances[i + 1]["offset"]) / 2
        bounds.append((start, end))
    return bounds


def percentile(values, q):
    if not values:
        return None
    values = sorted(values)
    pos = (len(values) - 1) * q
    low = int(pos)
    high = min(low + 1, len(values) - 1)
    return values[low] + (values[high] - values[low]) * (pos - low)


def error_rates(utterances, hyp_text):
    refs = [normalize(utt["text"]) for utt in utterances]
    owner = []
    for i, ref in enumerate(refs):
        owner += [i] * len(ref)
    ref_all = "".join(refs)
    hyp_all = normalize(hyp_text)
    edits = [0] * len(refs)
    for op in Levenshtein.editops(ref_all, hyp_all):
        pos = op.src_pos if op.tag != "insert" else max(0, op.src_pos - 1)
        if owner:
            edits[owner[min(pos, len(owner) - 1)]] += 1
    total = sum(len(ref) for ref in refs)
    plain = [i for i, utt in enumerate(utterances) if not any(ch.isdigit() for ch in utt["text"])]
    plain_total = sum(len(refs[i]) for i in plain)
    return {
        "cer": sum(edits) / total if total else None,
        "cer_no_digits": sum(edits[i] for i in plain) / plain_total if plain_total else None,
        "ref_chars": total,
        "hyp_chars": len(hyp_all),
        "per_utterance": edits,
    }


def boundaries(utterances, duration, found):
    def near(unit):
        middle = (unit[0] + unit[1]) / 2
        return any(utt["speech_start"] - GAP_MARGIN <= middle <= utt["speech_end"] + GAP_MARGIN for utt in utterances)

    spoken = [u for u in found if normalize(u[2])]
    # Text made up in a pause is counted on its own, not as a late start or early end.
    made_up = sum(len(normalize(u[2])) for u in spoken if not near(u))
    spoken = [u for u in spoken if near(u)]
    bounds = windows(utterances, duration)
    start_errors, end_errors, missed = [], [], []
    for utt, (low, high) in zip(utterances, bounds):
        mine = [u for u in spoken if low <= (u[0] + u[1]) / 2 < high]
        if not mine:
            missed.append(utt["id"])
            continue
        start_errors.append(abs(min(u[0] for u in mine) - utt["speech_start"]) * 1000)
        end_errors.append(abs(max(u[1] for u in mine) - utt["speech_end"]) * 1000)
    return {
        "start_median_ms": percentile(start_errors, 0.5),
        "start_p90_ms": percentile(start_errors, 0.9),
        "end_median_ms": percentile(end_errors, 0.5),
        "end_p90_ms": percentile(end_errors, 0.9),
        "missed_utterances": missed,
        "chars_in_pauses": made_up,
    }


def score(manifest, result):
    found = units(result)
    # Error rates read the segment text (it carries ITN and punctuation the engine
    # chose); word units only supply the times.
    segments = sorted(result.get("segments") or [], key=lambda seg: (float(seg["start"]), float(seg["end"])))
    text = "".join(str(seg.get("text") or "") for seg in segments)
    utterances = manifest["utterances"]
    scored = {
        "engine": result.get("engine"),
        "model": result.get("model"),
        "word_times": any(seg.get("words") for seg in result.get("segments") or []),
        "load_seconds": result.get("load_seconds"),
        "decode_seconds": result.get("decode_seconds"),
        "rtf": (result["decode_seconds"] / manifest["duration"]) if result.get("decode_seconds") else None,
        "peak_memory_mb": result.get("peak_memory_mb"),
        "threads": result.get("threads"),
        "error": result.get("error"),
    }
    scored.update(error_rates(utterances, text))
    scored.update(boundaries(utterances, manifest["duration"], found))
    return scored


def _fmt(value, pattern):
    return "—" if value is None else pattern % value


def table(rows, manifest):
    lines = [
        "测试音频：%s，%d 句，共 %.1f 分钟（%s）。" % (
            manifest.get("source", "?"), len(manifest["utterances"]), manifest["duration"] / 60,
            manifest.get("note", "")),
        "",
        "| 引擎 | 字错率 | 字错率（不含数字的句子） | 句首误差 中位/P90 | 句尾误差 中位/P90 | 漏掉的句子 | 停顿里多出的字 | 速度（处理时长/音频时长） | 加载 | 内存峰值 |",
        "|---|---|---|---|---|---|---|---|---|---|",
    ]
    for row in rows:
        if row.get("error"):
            lines.append("| %s | 失败：%s | | | | | | | | |" % (row["engine"], row["error"]))
            continue
        lines.append("| %s%s | %s | %s | %s / %s ms | %s / %s ms | %d | %d | %s | %s | %s |" % (
            row["engine"], "" if row["word_times"] else "（无词级时间）",
            _fmt(row["cer"] and row["cer"] * 100, "%.2f%%"),
            _fmt(row["cer_no_digits"] and row["cer_no_digits"] * 100, "%.2f%%"),
            _fmt(row["start_median_ms"], "%.0f"), _fmt(row["start_p90_ms"], "%.0f"),
            _fmt(row["end_median_ms"], "%.0f"), _fmt(row["end_p90_ms"], "%.0f"),
            len(row["missed_utterances"]), row["chars_in_pauses"],
            _fmt(row["rtf"], "%.3f"), _fmt(row["load_seconds"], "%.0f s"),
            _fmt(row["peak_memory_mb"], "%.0f MB")))
    return "\n".join(lines) + "\n"


def main(argv):
    if len(argv) != 4:
        print(__doc__, file=sys.stderr)
        return 2
    data_dir, results_dir, report_dir = argv[1:]
    with open(os.path.join(data_dir, "manifest.json"), encoding="utf-8") as handle:
        manifest = json.load(handle)
    rows = []
    for name in sorted(os.listdir(results_dir)):
        if not name.endswith(".json"):
            continue
        with open(os.path.join(results_dir, name), encoding="utf-8") as handle:
            result = json.load(handle)
        rows.append(score(manifest, result) if not result.get("error") else
                    {"engine": result.get("engine", name), "error": result["error"]})
    rows.sort(key=lambda row: (row.get("error") is not None, row.get("cer") if row.get("cer") is not None else 9))
    os.makedirs(report_dir, exist_ok=True)
    markdown = table(rows, manifest)
    with open(os.path.join(report_dir, "report.md"), "w", encoding="utf-8") as handle:
        handle.write(markdown)
    with open(os.path.join(report_dir, "report.json"), "w", encoding="utf-8") as handle:
        json.dump({"manifest": {k: v for k, v in manifest.items() if k != "utterances"}, "rows": rows},
                  handle, ensure_ascii=False, indent=2)
    summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary:
        with open(summary, "a", encoding="utf-8") as handle:
            handle.write("## 语音识别引擎对比\n\n" + markdown)
    print(markdown)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
