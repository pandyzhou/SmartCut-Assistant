"""把滤镜图写进文件后交给 FFmpeg 读入时用哪个参数。

FFmpeg 7.0 起用 ``-/filter_complex 文件``（任何选项前加 ``/`` 都表示从文件读值），
旧的 ``-filter_complex_script`` 在 installer.py 固定的构建里已经删掉，会报
“Unrecognized option”。但用户也可能用 PATH 上更老的 FFmpeg（7.0 以前不认识新写法），
所以对每个 ffmpeg 实际试一次，结果按路径缓存。
"""

import functools
import os
import subprocess
import tempfile

MODERN = "-/filter_complex"
LEGACY = "-filter_complex_script"

_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)


def _accepts(ff, option):
    fd, script = tempfile.mkstemp(suffix=".txt", prefix="smartcut-probe-")
    try:
        with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as handle:
            handle.write("anullsrc=d=0.05\n")
        done = subprocess.run(
            [ff, "-hide_banner", "-loglevel", "error", "-nostdin",
             option, script, "-f", "null", "-"],
            capture_output=True, timeout=30, creationflags=_NO_WINDOW)
        return done.returncode == 0
    finally:
        try:
            os.remove(script)
        except OSError:
            pass


@functools.lru_cache(maxsize=None)
def option(ff):
    """返回 ``ff`` 认的读滤镜文件参数。试不出来时（比如 ff 跑不起来）按新写法。"""
    try:
        if _accepts(ff, MODERN):
            return MODERN
        if _accepts(ff, LEGACY):
            return LEGACY
    except (OSError, subprocess.SubprocessError, ValueError):
        pass
    return MODERN


def args(ff, script_path):
    """``[参数, 路径]``，直接拼进 FFmpeg 命令。"""
    return [option(ff), os.fspath(script_path)]
