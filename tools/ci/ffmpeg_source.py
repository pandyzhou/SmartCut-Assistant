# -*- coding: utf-8 -*-
"""Print the first pinned FFmpeg build of installer.FFMPEG_SOURCES as GitHub step outputs.

    python tools/ci/ffmpeg_source.py >> $GITHUB_OUTPUT

Reads installer.py without importing it, so CI uses exactly the build the app installs.
"""
from __future__ import annotations

import ast
import os

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


def main():
    with open(os.path.join(ROOT, "installer.py"), encoding="utf-8") as handle:
        tree = ast.parse(handle.read())
    for node in tree.body:
        if isinstance(node, ast.Assign) and any(getattr(t, "id", "") == "FFMPEG_SOURCES" for t in node.targets):
            url, _label, size, sha256 = ast.literal_eval(node.value)[0]
            print("url=%s" % url)
            print("size=%d" % size)
            print("sha256=%s" % sha256.lower())
            return 0
    raise SystemExit("installer.py 里没有 FFMPEG_SOURCES")


if __name__ == "__main__":
    raise SystemExit(main())
