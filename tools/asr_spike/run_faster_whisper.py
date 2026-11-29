# -*- coding: utf-8 -*-
"""Baseline for the ASR spike: the app's own first recognition pass.

    python tools/asr_spike/run_faster_whisper.py <data dir> <model size> <output json>

Runs index.transcribe exactly as index_video does for the primary track: the
audio levelled by normalize_for_asr, the prompt, hotwords, beam size and batch
size of index.asr_profile(), faster-whisper's Silero VAD, word timestamps, and
the long-segment split. The repair passes that re-listen to suspicious spots
afterwards are not run; the C# engines are compared on their first pass too.
The model must already be in models/<size>-full (the workflow downloads it).
"""
from __future__ import annotations

import ctypes
import json
import os
import sys
import time
import traceback

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, ROOT)
os.environ.setdefault("SC_DEVICE", "cpu")

import index  # noqa: E402


def peak_memory_mb():
    if os.name != "nt":
        return None

    class Counters(ctypes.Structure):
        _fields_ = [("cb", ctypes.c_ulong), ("PageFaultCount", ctypes.c_ulong),
                    ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
                    ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
                    ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                    ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t)]

    counters = Counters()
    counters.cb = ctypes.sizeof(Counters)
    process = ctypes.windll.kernel32.GetCurrentProcess()
    if not ctypes.windll.psapi.GetProcessMemoryInfo(process, ctypes.byref(counters), counters.cb):
        return None
    return counters.PeakWorkingSetSize / 1048576


def main(argv):
    if len(argv) != 4:
        print(__doc__, file=sys.stderr)
        return 2
    data_dir, model_size, out_path = argv[1:]
    result = {"engine": "faster-whisper %s（现有 Python 版，int8）" % model_size, "model": model_size,
              "threads": max(4, (os.cpu_count() or 8) - 2)}
    try:
        with open(os.path.join(data_dir, "manifest.json"), encoding="utf-8") as handle:
            manifest = json.load(handle)
        audio = index.read_wav_mono(os.path.join(data_dir, manifest["audio"]))
        audio_asr = index.normalize_for_asr(audio)
        profile = index.asr_profile(model_size)
        models_dir = os.path.join(index.BASE_DIR, "models")
        started = time.perf_counter()
        index._load_model(model_size, models_dir)
        result["load_seconds"] = time.perf_counter() - started
        evidence = []
        started = time.perf_counter()
        index.transcribe(audio_asr, model_size=model_size, models_dir=models_dir,
                         initial_prompt=profile["initial_prompt"], hotwords=profile["hotwords"],
                         beam_size=profile["beam_size"], batch_size=profile["batch_size"],
                         evidence_out=evidence, on_status=lambda message: print(message, flush=True))
        result["decode_seconds"] = time.perf_counter() - started
        result["segments"] = [{
            "start": row["start"], "end": row["end"], "text": row["text"],
            "words": [{"start": w["start"], "end": w["end"], "text": w["text"], "probability": w["probability"]}
                      for w in row["words"]],
        } for row in evidence]
        result["settings"] = {key: profile[key] for key in
                              ("beam_size", "batch_size", "vad_parameters", "initial_prompt", "hotwords")}
    except Exception as exc:  # noqa: BLE001
        traceback.print_exc()
        result["error"] = "%s: %s" % (type(exc).__name__, exc)
    result["peak_memory_mb"] = peak_memory_mb()
    with open(out_path, "w", encoding="utf-8") as handle:
        json.dump(result, handle, ensure_ascii=False, indent=1)
    return 0 if "error" not in result else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))
