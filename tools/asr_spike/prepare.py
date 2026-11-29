# -*- coding: utf-8 -*-
"""Build the ASR spike recording from FLEURS Mandarin (google/fleurs, cmn_hans_cn, CC-BY-4.0).

    python tools/asr_spike/prepare.py <cache dir> <output dir> [minutes] [seed]

Downloads the test split once into <cache dir> (no login needed), picks distinct
sentences at random until the requested length, and joins them into one long
recording with pauses of known length between them, so the engines face long
audio like a real video. Writes into <output dir>:

- long.wav: the recording, 16 kHz mono 16-bit;
- long_asr.wav: the same levelled by index.normalize_for_asr, as the app feeds
  its recogniser (the C# engines read this one; the Python baseline levels
  long.wav itself, exactly as index_video does);
- manifest.json: every sentence with its place in the recording, where its
  speech starts and ends (from the clip's energy), and its transcript.
"""
from __future__ import annotations

import json
import os
import random
import struct
import sys
import tarfile
import urllib.request

import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, ROOT)

import index  # noqa: E402

BASE = "https://huggingface.co/datasets/google/fleurs/resolve/main/data/cmn_hans_cn/"
# local name -> (path under the dataset folder, exact size)
FILES = {"test.tsv": ("test.tsv", 491487), "test.tar.gz": ("audio/test.tar.gz", 525346466)}
RATE = 16000
PAUSES = (0.35, 0.5, 0.8, 1.2, 2.0, 3.0)
NOISE_RMS = 10 ** (-70 / 20)


def download(cache_dir):
    os.makedirs(cache_dir, exist_ok=True)
    for name, (remote, size) in FILES.items():
        path = os.path.join(cache_dir, name)
        if os.path.isfile(path) and os.path.getsize(path) == size:
            continue
        part = path + ".part"
        print("下载 %s（%.0f MB）…" % (name, size / 1048576), flush=True)
        request = urllib.request.Request(BASE + remote, headers={"User-Agent": "Mozilla/5.0"})
        with urllib.request.urlopen(request, timeout=120) as response, open(part, "wb") as handle:
            while True:
                block = response.read(1 << 20)
                if not block:
                    break
                handle.write(block)
        if os.path.getsize(part) != size:
            raise RuntimeError("%s 大小不对：%d" % (name, os.path.getsize(part)))
        os.replace(part, path)


def read_rows(cache_dir):
    rows = []
    with open(os.path.join(cache_dir, "test.tsv"), encoding="utf-8") as handle:
        for line in handle:
            parts = line.rstrip("\n").split("\t")
            if len(parts) >= 7:
                rows.append({"id": parts[0], "file": parts[1], "text": parts[2],
                             "samples": int(parts[5]), "gender": parts[6]})
    return rows


def choose(rows, minutes, seed):
    rng = random.Random(seed)
    order = list(rows)
    rng.shuffle(order)
    picked, seen, total = [], set(), 0.0
    for row in order:
        if row["text"] in seen:
            continue
        seen.add(row["text"])
        picked.append(row)
        total += row["samples"] / RATE
        if total >= minutes * 60:
            break
    return picked


def wav_samples(data):
    """Mono 16 kHz samples of a WAV file: PCM 16-bit or IEEE float 32-bit (FLEURS uses float)."""
    if data[:4] != b"RIFF" or data[8:12] != b"WAVE":
        raise ValueError("不是 WAV 文件")
    pos, fmt, payload = 12, None, None
    while pos + 8 <= len(data):
        tag, size = data[pos:pos + 4], struct.unpack("<I", data[pos + 4:pos + 8])[0]
        body = data[pos + 8:pos + 8 + size]
        if tag == b"fmt ":
            fmt = struct.unpack("<HHIIHH", body[:16])
        elif tag == b"data":
            payload = body
        pos += 8 + size + (size & 1)
    if fmt is None or payload is None:
        raise ValueError("WAV 缺少 fmt 或 data")
    tag, channels, rate, _rate, _align, bits = fmt
    if channels != 1 or rate != RATE:
        raise ValueError("需要 16 kHz 单声道，得到 %d 声道 %d Hz" % (channels, rate))
    if tag == 3 and bits == 32:
        return np.frombuffer(payload[:len(payload) // 4 * 4], dtype="<f4").astype(np.float32)
    if tag == 1 and bits == 16:
        return np.frombuffer(payload[:len(payload) // 2 * 2], dtype="<i2").astype(np.float32) / 32768.0
    raise ValueError("不支持的 WAV 格式 %d / %d 位" % (tag, bits))


def speech_bounds(clip):
    """Where speech starts and ends in a clip, from 10 ms frame energy."""
    hop = RATE // 100
    frames = len(clip) // hop
    if frames < 5:
        return 0.0, len(clip) / RATE
    energy = (clip[:frames * hop].astype(np.float64).reshape(frames, hop) ** 2).mean(axis=1)
    db = 10 * np.log10(np.maximum(energy, 1e-12))
    floor, peak = np.percentile(db, 10), np.percentile(db, 99)
    loud = db > floor + max(6.0, 0.25 * (peak - floor))
    run = 3  # 30 ms above the threshold counts as speech
    starts = [i for i in range(frames - run + 1) if loud[i:i + run].all()]
    if not starts:
        return 0.0, len(clip) / RATE
    first = starts[0]
    last = starts[-1] + run
    return first * hop / RATE, last * hop / RATE


def write_wav(path, samples):
    pcm = (np.clip(samples, -1.0, 1.0) * 32767.0).round().astype("<i2").tobytes()
    header = b"RIFF" + struct.pack("<I", 36 + len(pcm)) + b"WAVEfmt " + struct.pack(
        "<IHHIIHH", 16, 1, 1, RATE, RATE * 2, 2, 16) + b"data" + struct.pack("<I", len(pcm))
    with open(path, "wb") as handle:
        handle.write(header + pcm)


def main(argv):
    if len(argv) < 3:
        print(__doc__, file=sys.stderr)
        return 2
    cache_dir, out_dir = argv[1], argv[2]
    minutes = float(argv[3]) if len(argv) > 3 else 10.0
    seed = int(argv[4]) if len(argv) > 4 else 20261129
    download(cache_dir)
    picked = choose(read_rows(cache_dir), minutes, seed)
    wanted = {row["file"]: row for row in picked}
    clips = {}
    with tarfile.open(os.path.join(cache_dir, "test.tar.gz"), "r:gz") as archive:
        for member in archive:
            name = member.name.replace("\\", "/").rsplit("/", 1)[-1]
            if member.isfile() and name in wanted:
                clips[name] = wav_samples(archive.extractfile(member).read())
    missing = [name for name in wanted if name not in clips]
    if missing:
        raise RuntimeError("压缩包里缺少 %d 个文件，例如 %s" % (len(missing), missing[0]))

    rng = np.random.default_rng(seed)
    pause_rng = random.Random(seed + 1)
    pieces = [rng.normal(0.0, NOISE_RMS, RATE).astype(np.float32)]
    position = 1.0
    utterances = []
    for row in picked:
        clip = clips[row["file"]]
        start, end = speech_bounds(clip)
        utterances.append({
            "id": row["id"], "file": row["file"], "gender": row["gender"], "text": row["text"],
            "offset": position, "duration": len(clip) / RATE,
            "speech_start": position + start, "speech_end": position + end,
        })
        pieces.append(clip)
        position += len(clip) / RATE
        pause = pause_rng.choice(PAUSES)
        pieces.append(rng.normal(0.0, NOISE_RMS, int(round(pause * RATE))).astype(np.float32))
        position += int(round(pause * RATE)) / RATE
    audio = np.concatenate(pieces)

    os.makedirs(out_dir, exist_ok=True)
    write_wav(os.path.join(out_dir, "long.wav"), audio)
    levelled = index.normalize_for_asr(index.read_wav_mono(os.path.join(out_dir, "long.wav")))
    write_wav(os.path.join(out_dir, "long_asr.wav"), levelled)
    manifest = {
        "source": "FLEURS 普通话测试集（google/fleurs cmn_hans_cn，CC-BY-4.0）",
        "note": "%d 句不同的朗读句子，随机种子 %d，句间停顿 %s 秒" % (
            len(utterances), seed, "/".join("%g" % p for p in PAUSES)),
        "sample_rate": RATE, "audio": "long.wav", "asr_audio": "long_asr.wav",
        "duration": len(audio) / RATE, "utterances": utterances,
    }
    # The Whisper settings the app uses, so whisper.cpp gets the same prompt and beam.
    profile = index.asr_profile("large-v3")
    manifest["whisper"] = {key: profile[key] for key in ("initial_prompt", "hotwords", "beam_size", "vad_parameters")}
    with open(os.path.join(out_dir, "manifest.json"), "w", encoding="utf-8") as handle:
        json.dump(manifest, handle, ensure_ascii=False, indent=1)
    print("%d 句，%.1f 分钟 -> %s" % (len(utterances), manifest["duration"] / 60, out_dir))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
