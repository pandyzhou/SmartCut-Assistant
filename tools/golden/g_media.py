# -*- coding: utf-8 -*-
"""Reference outputs of the media helpers.

Without ffmpeg: index.probe_streams on ffmpeg banners (as bytes, so the UTF-8 /
GBK fallback of index._text is covered), index._track_label, the ffmpeg
arguments extract_audio_wav, load_audio_window_mono16k and
autocut.probe_track_levels build, and installer.FFMPEG_SOURCES.

With SMARTCUT_FFMPEG naming an ffmpeg.exe (CI downloads the pinned build):
media files are made with it in <output dir>/media and probed, measured and
decoded by the real functions; the C# tests run the same ffmpeg on the same
files and compare.
"""
from __future__ import annotations

import base64
import hashlib
import os
import random
import subprocess
import tempfile

import numpy as np

import autocut
import index
import installer
import media_identity

NAME = "media"

NO_WINDOW = 0x08000000 if os.name == "nt" else 0

OBS_BANNER = """\
Input #0, matroska,webm, from 'D:\\录像\\2026-11-20 20-15-33.mkv':
  Metadata:
    ENCODER         : Lavf61.7.100
  Duration: 01:02:03.45, start: 0.000000, bitrate: 8123 kb/s
  Stream #0:0: Video: h264 (High), yuv420p(tv, bt709, progressive), 1920x1080 [SAR 1:1 DAR 16:9], 60 fps, 60 tbr, 1k tbn (default)
      Metadata:
        DURATION        : 01:02:03.450000000
  Stream #0:1: Audio: aac (LC), 48000 Hz, stereo, fltp (default)
      Metadata:
        title           : Track1
  Stream #0:2: Audio: aac (LC), 48000 Hz, stereo, fltp
  Stream #0:3: Audio: aac (LC), 48000 Hz, mono, fltp
At least one output file must be specified
"""

MP4_BANNER = """\
Input #0, mov,mp4,m4a,3gp,3g2,mj2, from 'C:\\视频\\测试 素材.mp4':
  Metadata:
    major_brand     : isom
    title           : 我的世界 第 3 集
  Duration: 00:10:00.03, start: 0.000000, bitrate: 2500 kb/s
  Stream #0:0[0x1](und): Video: h264 (High) (avc1 / 0x31637661), yuv420p(tv, bt709, progressive), 1280x720 [SAR 1:1 DAR 16:9], 2368 kb/s, 29.97 fps, 29.97 tbr, 30k tbn (default)
  Stream #0:1[0x2](und): Audio: aac (LC) (mp4a / 0x6134706D), 44100 Hz, stereo, fltp, 128 kb/s (default)
  Stream #0:2[0x3](eng): Data: none (tmcd / 0x64636D74), 0 kb/s
"""

SURROUND_BANNER = """\
Input #0, matroska,webm, from 'movie.mkv':
  Duration: 02:13:07.20, start: 0.000000, bitrate: 25000 kb/s
  Stream #0:0: Video: hevc (Main 10), yuv420p10le(tv, bt2020nc/bt2020/smpte2084), 3840x2160 [SAR 1:1 DAR 16:9], 23.98 fps, 23.98 tbr, 1k tbn
  Stream #0:1(chi): Audio: ac3, 48000 Hz, 5.1(side), fltp, 448 kb/s
  Stream #0:2: Audio: truehd, 48000 Hz, 7.1, s32 (24 bit)
  Stream #0:3: Audio: pcm_s16le, 96000 Hz, 3 channels, s16, 4608 kb/s
  Stream #0:4: Audio: opus, 48000 Hz, quad, fltp
  Stream #0:5(chi): Subtitle: subrip (default)
  Stream #0:10(eng): Audio: eac3, 48000 Hz, 6 channels, fltp, 640 kb/s
"""

MP3_BANNER = """\
Input #0, mp3, from 'song.mp3':
  Metadata:
    comment         : recorded at 60 fps capture, Video: x, 12x34
  Duration: 00:03:21.12, start: 0.025057, bitrate: 320 kb/s
  Stream #0:0: Audio: mp3 (mp3float), 44100 Hz, stereo, fltp, 320 kb/s
  Stream #0:1: Video: mjpeg (Baseline), yuvj420p(pc, bt470bg/unknown/unknown), 600x600 [SAR 1:1 DAR 1:1], 90k tbr, 90k tbn (attached pic)
"""

ODD_BANNERS = [
    "",
    "C:\\nope.mp4: No such file or directory\n",
    "Input #0, flv, from 'live.flv':\n  Duration: N/A, start: 0.000000, bitrate: N/A\n"
    "  Stream #0:0: Video: h264 (Constrained Baseline), yuv420p(progressive), 1280x720, 1.2.3 fps, 30 tbr, 1k tbn\n"
    "  Stream #0:1: Audio: aac (LC), 44100 Hz, stereo, fltp\n",
    "Input #0, mpeg, from 'dvd.vob':\r\n  Duration: 00:01:00.00, start: 0.287267, bitrate: 6000 kb/s\r\n"
    "  Stream #0:0[0x1e0]: Video: mpeg2video (Main), yuv420p(tv, top first), 720x576 [SAR 16:15 DAR 4:3], 25 fps, 25 tbr, 90k tbn\r\n"
    "  Stream #0:1[0x80]: Audio: ac3, 48000 Hz, 5.1(side), fltp, 448 kb/s\r\n"
    "  Stream #1:0: Audio: mp2, 48000 Hz, downmix, s16p, 192 kb/s\r\n",
    "  Duration:\x1c00:00:05.50, bitrate: 1 kb/s\n  Stream #0:0: Audio:\x1fpcm_s16le, 16000 Hz, mono, s16\n",
    "  Duration: 00:00:\u0661\u0662.5, bitrate: 1 kb/s\n"
    "  Stream #0:\u0661: Audio: aac, \u0664\u0668\u0660\u0660\u0660 Hz, \u0662 channels, fltp\n",
    "progress\rframe=  100 fps= 25 q=28.0\r  Stream #0:0: Video: vp9 (Profile 0), yuv420p(tv), 1920x1080, 59.94 fps\n"
    "  Stream #0:1(eng): Audio: opus, 48000 Hz, 2.1, fltp\n",
    "  Stream #0:0: Audio: aac\n  Stream #0:1: Audio: , 48000 Hz\n  Stream #0:2: Video: rawvideo, bgr24, 2x2, 1k fps\n",
    "Duration: 99:59:59.999999, start\n  Stream #0:0: Data: bin_data\n  Stream #0:1: Attachment: ttf\n",
]

VIDEO_CODECS = ["h264 (High)", "hevc (Main 10)", "h264 (High) (avc1 / 0x31637661)", "av1 (libdav1d) (Main)",
                "vp9 (Profile 0)", "mpeg4 (Simple Profile)", "mjpeg (Baseline)", "prores (HQ) (apch / 0x68637061)"]
AUDIO_CODECS = ["aac (LC)", "aac (LC) (mp4a / 0x6134706D)", "opus", "mp3 (mp3float)",
                "pcm_s16le ([1][0][0][0] / 0x0001)", "flac", "ac3", "eac3", "truehd", "vorbis", "pcm_f32le"]
LAYOUTS = ["mono", "stereo", "quad", "5.1", "5.1(side)", "7.1", "3 channels", "6 channels", "2 channels",
           "downmix", "2.1", "", "stereo(back)", "octagonal", "16 channels"]
RATES = ["48000 Hz", "44100 Hz", "16000 Hz", "8000 Hz", "96000 Hz", "22050 Hz", "", "0 Hz", "1 Hz", "999 Hz"]
FPS = ["29.97", "30", "59.94", "23.98", "60", "25", "1k", "0.5", "120", "29.970"]
TITLES = ["回放", "第 2 集：下界", "Track1", "测试, 1920x1080", "OBS 录像 60 fps"]


def _stream_line(rng, input_index, index_value, kind):
    tag = rng.choice(["", "", "[0x1]", "[0x1e0]", "[0x%x]" % (index_value + 1)])
    lang = rng.choice(["", "", "(und)", "(eng)", "(chi)", "(zho)"])
    head = "  Stream #%d:%d%s%s: %s: " % (input_index, index_value, tag, lang, kind)
    if kind == "Video":
        parts = [rng.choice(VIDEO_CODECS), "yuv420p(tv, bt709, progressive)"]
        if rng.random() < 0.9:
            parts.append("%dx%d [SAR 1:1 DAR 16:9]" % (rng.choice([1920, 1280, 3840, 720, 2]),
                                                       rng.choice([1080, 720, 2160, 576, 2])))
        if rng.random() < 0.85:
            parts.append("%s fps" % rng.choice(FPS))
        parts += ["%s tbr" % rng.choice(FPS), "1k tbn"]
        line = ", ".join(parts)
        if rng.random() < 0.3:
            line += " (default)"
        return head + line
    if kind == "Audio":
        parts = [rng.choice(AUDIO_CODECS)]
        for value in (rng.choice(RATES), rng.choice(LAYOUTS)):
            if value:
                parts.append(value)
        parts.append(rng.choice(["fltp", "s16", "s32 (24 bit)", "s16p"]))
        if rng.random() < 0.5:
            parts.append("%d kb/s" % rng.choice([64, 128, 192, 320]))
        return head + ", ".join(parts)
    if kind == "Subtitle":
        return head + rng.choice(["subrip", "ass", "mov_text (tx3g / 0x67337874)", "hdmv_pgs_subtitle"])
    return head + rng.choice(["none (tmcd / 0x64636D74), 0 kb/s", "bin_data", "none"])


def _random_banner(rng):
    lines = ["Input #0, %s, from '%s':" % (rng.choice(["matroska,webm", "mov,mp4,m4a,3gp,3g2,mj2", "flv", "avi"]),
                                           rng.choice(["D:\\录像\\a.mkv", "C:/x/y.mp4", "素材 01.mov"]))]
    if rng.random() < 0.6:
        lines += ["  Metadata:", "    title           : %s" % rng.choice(TITLES)]
    if rng.random() < 0.9:
        if rng.random() < 0.1:
            lines.append("  Duration: N/A, start: 0.000000, bitrate: N/A")
        else:
            lines.append("  Duration: %02d:%02d:%s, start: 0.000000, bitrate: %d kb/s" % (
                rng.randint(0, 12), rng.randint(0, 59),
                rng.choice(["%05.2f" % rng.uniform(0, 59.99), "%02d" % rng.randint(0, 59),
                            "%09.6f" % rng.uniform(0, 59.99)]),
                rng.randint(100, 30000)))
    index_value = 0
    for _ in range(rng.randint(0, 7)):
        kind = rng.choice(["Video", "Audio", "Audio", "Audio", "Subtitle", "Data"])
        lines.append(_stream_line(rng, rng.choice([0, 0, 0, 1]), index_value, kind))
        if rng.random() < 0.3:
            lines += ["      Metadata:", "        handler_name    : %s" % rng.choice(TITLES)]
        index_value += rng.choice([1, 1, 1, 2])
    if rng.random() < 0.5:
        lines.append("At least one output file must be specified")
    return rng.choice(["\n", "\r\n"]).join(lines) + "\n"


class _Done:
    def __init__(self, stderr=b"", stdout=b"", returncode=1):
        self.stderr = stderr
        self.stdout = stdout
        self.returncode = returncode


def _probe_bytes(data):
    saved = index._run, index.find_ffmpeg
    index._run = lambda cmd, **kw: _Done(stderr=data)
    index.find_ffmpeg = lambda: "ffmpeg"
    try:
        return index.probe_streams("x.mp4")
    finally:
        index._run, index.find_ffmpeg = saved


def _probe_cases(rng):
    texts = [OBS_BANNER, MP4_BANNER, SURROUND_BANNER, MP3_BANNER] + ODD_BANNERS
    blobs = [text.encode("utf-8") for text in texts]
    blobs.append(MP4_BANNER.encode("gbk"))
    blobs.append(OBS_BANNER.replace("Track1", "游戏声").encode("gbk"))
    blobs.append(b"\xff\xfe  Stream #0:0: Audio: aac, 48000 Hz, stereo\n  Duration: 00:00:01.00\n")
    blobs.append("  Stream #0:0: Audio: aac, 48000 Hz, stereo, title ".encode("utf-8") + b"\xe4\xb8\n")
    for i in range(400):
        text = _random_banner(rng)
        blobs.append(text.encode("gbk" if i % 9 == 0 else "utf-8"))
    return [{"fn": "probe_streams", "stderr": base64.b64encode(blob).decode("ascii"),
             "result": _probe_bytes(blob)} for blob in blobs]


def _label_cases():
    out = []
    for ordinal in (0, 1, 7):
        for codec in ("aac", "pcm_s16le", ""):
            for channels in (0, 1, 2, 3, 4, 6, 8, 16):
                for rate in (0, 1, 999, 1000, 8000, 44100, 48000, 96000):
                    out.append({"fn": "track_label", "ordinal": ordinal, "codec": codec, "channels": channels,
                                "sample_rate": rate,
                                "result": index._track_label(ordinal, codec, channels, rate)})
    return out


def _stream_arg(rng):
    roll = rng.random()
    if roll < 0.15:
        return None
    if roll < 0.25:
        return []
    if roll < 0.6:
        return rng.randint(0, 9)
    return [rng.randint(0, 9) for _ in range(rng.randint(1, 4))]


def _tracks(stream):
    return [stream] if isinstance(stream, int) else [t for t in (stream or []) if isinstance(t, int)]


def _command_cases(rng):
    out = []
    calls = []

    def capture(cmd, **kw):
        calls.append(list(cmd))
        return _Done(stdout=b"\x00\x00", returncode=kw.pop("_rc", 1))

    def capture_ok(cmd, **kw):
        calls.append(list(cmd))
        return _Done(stdout=b"\x00\x00", returncode=0)

    saved = index._run, index.find_ffmpeg, index.probe_streams, subprocess.run
    index.find_ffmpeg = lambda: "ffmpeg"
    try:
        index._run = capture
        limits = [None, 0, 0.0, 180, 12.5, 3.25, 1e-5, 1234567.0, 0.1 + 0.2, 7200.000001, 2.5e-7]
        for i in range(160):
            stream = _stream_arg(rng)
            limit = limits[i % len(limits)]
            rate = rng.choice([16000, 48000])
            normalize = rng.random() < 0.4
            del calls[:]
            index.extract_audio_wav("in 素材.mp4", "C:\\tmp\\out.wav", stream, limit, rate, normalize)
            out.append({"fn": "extract_args", "tracks": _tracks(stream), "max_seconds": limit, "sr": rate,
                        "normalize": normalize, "args": calls[0][1:]})

        subprocess.run = capture_ok
        starts = [-1.0, 0.0, 0.04, 1.25, 12.3456789, 3599.9999995, 7.0000005]
        for i in range(160):
            stream = _stream_arg(rng)
            start = starts[i % len(starts)] if i < 40 else rng.uniform(-2.0, 4000.0)
            end = start + rng.choice([-1.0, 0.0, 0.0499, 0.05, 0.051, 3.5, rng.uniform(0, 30)])
            del calls[:]
            index.load_audio_window_mono16k("in 素材.mp4", stream, start, end)
            out.append({"fn": "window_args", "tracks": _tracks(stream), "start": start, "end": end,
                        "args": calls[0][1:] if calls else None})

        durations = [0.0, 30.0, 59.999, 60.0, 60.0001, 75.0, 3600.125, 7199.99, 1e-3, 61.0 / 3.0 * 9]
        for i, duration in enumerate(durations * 3):
            streams = [{"ordinal": k, "label": "音轨 %d · aac 立体声 48kHz" % (k + 1)}
                       for k in range(rng.randint(0, 3))]
            seconds = [12.0, 5, 8, 3.3, 0.5, 8.000001][i % 6]
            index.probe_streams = lambda src, _d=duration, _s=streams: {"duration": _d, "audio_streams": _s}
            del calls[:]
            result = autocut.probe_track_levels("in 素材.mp4", seconds)
            out.append({"fn": "level_args", "duration": duration, "seconds": seconds,
                        "ordinals": [s["ordinal"] for s in streams],
                        "args": [call[1:-1] for call in calls], "result": result})
    finally:
        index._run, index.find_ffmpeg, index.probe_streams, subprocess.run = saved
    return out


def _pcm(samples):
    pcm = (samples * 32768.0).astype("<i2").tobytes()
    return {"n": int(samples.size), "sha256": hashlib.sha256(pcm).hexdigest()}


def _make(ffmpeg, folder, name, args):
    path = os.path.join(folder, name)
    subprocess.run([ffmpeg, "-hide_banner", "-loglevel", "error", "-y", *args, path],
                   check=True, capture_output=True, creationflags=NO_WINDOW)
    return path


def _media_files(ffmpeg, folder):
    os.makedirs(folder, exist_ok=True)
    x264 = ["-c:v", "libx264", "-preset", "ultrafast", "-crf", "40", "-pix_fmt", "yuv420p"]
    files = {}
    files["obs.mkv"] = _make(ffmpeg, folder, "obs.mkv", [
        "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30:duration=75",
        "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=75",
        "-f", "lavfi", "-i", "anullsrc=channel_layout=stereo:sample_rate=48000",
        "-f", "lavfi", "-i", "sine=frequency=220:sample_rate=48000:duration=75",
        "-f", "lavfi", "-i", "aevalsrc=exprs='0.3*sin(2*PI*300*t)*lt(mod(t,2),1.2)':s=48000:d=75",
        "-filter_complex", "[1:a]volume=0.2,aformat=channel_layouts=stereo[a1];[3:a]volume=0.0015[a3]",
        "-map", "0:v", "-map", "[a1]", "-map", "2:a", "-map", "[a3]", "-map", "4:a", "-t", "75",
        *x264, "-c:a", "aac", "-b:a", "64k"])
    files["voice.wav"] = _make(ffmpeg, folder, "voice.wav", [
        "-f", "lavfi", "-i", "aevalsrc=exprs='0.25*sin(2*PI*200*t)*lt(mod(t,1),0.6)':s=44100:d=5",
        "-c:a", "pcm_s16le"])
    files["测试 素材.mp4"] = _make(ffmpeg, folder, "测试 素材.mp4", [
        "-f", "lavfi", "-i", "testsrc=size=160x120:rate=25:duration=12",
        "-f", "lavfi", "-i", "sine=frequency=1000:sample_rate=44100:duration=12",
        "-map", "0:v", "-map", "1:a", *x264, "-c:a", "aac", "-b:a", "96k", "-ac", "2"])
    files["surround.mka"] = _make(ffmpeg, folder, "surround.mka", [
        "-f", "lavfi", "-i", "sine=frequency=500:sample_rate=48000:duration=6",
        "-filter_complex",
        "[0:a]asplit=3[x][y][z];"
        "[x]pan=5.1(side)|FL=c0|FR=c0|FC=c0|LFE=c0|SL=c0|SR=c0[s51];"
        "[y]pan=7.1|FL=c0|FR=c0|FC=c0|LFE=c0|BL=c0|BR=c0|SL=c0|SR=c0[s71];"
        "[z]volume=0.5[m]",
        "-map", "[s51]", "-map", "[s71]", "-map", "[m]",
        "-c:a:0", "ac3", "-c:a:1", "flac", "-c:a:2", "pcm_s16le"])
    files["silent_video.mp4"] = _make(ffmpeg, folder, "silent_video.mp4", [
        "-f", "lavfi", "-i", "testsrc=size=160x120:rate=24:duration=4", *x264])
    return files


def _identity_cases(folder, files):
    """media_identity on the made files, a file smaller than one sample, and path normalisation."""
    out = []
    tiny = os.path.join(folder, "tiny.bin")
    with open(tiny, "wb") as handle:
        handle.write(bytes(range(256)) * 4)
    for name, path in list(files.items()) + [("tiny.bin", tiny)]:
        identity = media_identity.source_identity(path)
        out.append({"fn": "identity", "file": name, "path": path,
                    "normalized": media_identity.normalized_path(path),
                    "fingerprint": media_identity.sampled_sha256(path),
                    "fingerprint_small": media_identity.sampled_sha256(path, 1000),
                    "identity": identity,
                    "purpose_key": media_identity.identity_key(identity, "pcm-cache")})
    temp = tempfile.gettempdir()
    existing = os.path.join(temp, "smartcut-golden-路径.txt")
    with open(existing, "w", encoding="utf-8") as handle:
        handle.write("x")
    for path in (existing, existing.replace("\\", "/"), os.path.join(temp, "missing-dir", "缺少.mp4"),
                 os.path.join(temp, "missing-dir", "..", "smartcut-golden-路径.txt")):
        out.append({"fn": "normalized_path", "path": path, "create": existing,
                    "result": media_identity.normalized_path(path)})
    return out


def _real_cases(ffmpeg, folder):
    out = []
    saved = index.find_ffmpeg
    index.find_ffmpeg = lambda: ffmpeg
    try:
        files = _media_files(ffmpeg, folder)
        out += _identity_cases(folder, files)
        for name, path in files.items():
            info = index.probe_streams(path)
            out.append({"fn": "real_probe", "file": name, "result": info})
            levels = autocut.probe_track_levels(path)
            autocut.round = lambda value, digits=None: value  # the level before rounding
            try:
                raw = autocut.probe_track_levels(path)
            finally:
                del autocut.round
            out.append({"fn": "real_levels", "file": name, "result": levels, "raw": [row["db"] for row in raw]})
            if info["has_video"]:
                for step in (2.0, 1.0):
                    times, diffs = index.sample_motion(path, step, 96)
                    out.append({"fn": "real_motion", "file": name, "step": step,
                                "times": [float(t) for t in times], "diffs": [float(d) for d in diffs]})
            ordinals = [stream["ordinal"] for stream in info["audio_streams"]] or [0]
            for ordinal in ordinals:
                out.append({"fn": "real_decode", "file": name, "tracks": [ordinal],
                            "pcm": _pcm(index.load_audio_mono16k(path, ordinal))})
            if len(ordinals) > 1:
                out.append({"fn": "real_decode", "file": name, "tracks": ordinals,
                            "pcm": _pcm(index.load_audio_mono16k(path, ordinals))})
            if not info["audio_streams"]:
                continue
            for tracks, start, end in (([ordinals[0]], 1.25, 4.5), (ordinals[-2:], 0.0, 3.0)):
                out.append({"fn": "real_window", "file": name, "tracks": tracks, "start": start, "end": end,
                            "pcm": _pcm(index.load_audio_window_mono16k(path, tracks, start, end))})
            for tracks, limit, normalize in (([ordinals[0]], None, True), (ordinals, 3.5, False),
                                             (ordinals[:2], None, True)):
                handle, wav = tempfile.mkstemp(suffix=".wav")
                os.close(handle)
                try:
                    ok = index.extract_audio_wav(path, wav, tracks, limit, 16000, normalize)
                    samples = index.read_wav_mono(wav) if ok else np.zeros(0, dtype=np.float32)
                finally:
                    os.remove(wav)
                out.append({"fn": "real_extract", "file": name, "tracks": tracks, "max_seconds": limit,
                            "normalize": normalize, "ok": ok, "pcm": _pcm(samples)})
    finally:
        index.find_ffmpeg = saved
    return out


def cases():
    rng = random.Random(20261130)
    out = _probe_cases(rng)
    out += _label_cases()
    out += _command_cases(rng)
    out.append({"fn": "ffmpeg_sources", "result": [list(source) for source in installer.FFMPEG_SOURCES]})
    ffmpeg = os.environ.get("SMARTCUT_FFMPEG")
    golden_out = os.environ.get("SMARTCUT_GOLDEN_OUT")
    if ffmpeg and golden_out:
        out += _real_cases(ffmpeg, os.path.join(golden_out, "media"))
    return out
