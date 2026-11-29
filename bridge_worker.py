# -*- coding: utf-8 -*-
"""Python half of the C# Premiere bridge while SmartCut is being ported.

The C# bridge (``smartcut.exe bridge``) answers the Premiere panel itself and
runs this script for the parts that still live in Python, one process per
request::

    python bridge_worker.py smart-edit        streams log / progress, then result or error
    python bridge_worker.py transcribe        request body on stdin
    python bridge_worker.py timeline | view | step | plan | focus
    python bridge_worker.py key               key spec (e.g. Ctrl+K) on stdin

Every answer is one line ``@@SMARTCUT@@ {json}`` on stdout; anything else the
pipeline prints goes to stderr, so it can never corrupt the protocol.  The
behaviour mirrors the handlers in sync_server.py exactly.
"""
from __future__ import annotations

import json
import os
import sys

PREFIX = "@@SMARTCUT@@ "


def _protocol_stream():
    """Keep the real stdout for protocol lines and send everything else to stderr."""
    stream = sys.stdout
    sys.stdout = sys.stderr
    return stream


def _emit(stream, payload):
    stream.write(PREFIX + json.dumps(payload, ensure_ascii=False) + "\n")
    stream.flush()


def _answer(stream, payload, status=200):
    _emit(stream, {"status": status, "payload": payload})


def smart_edit(stream):
    """The worker of sync_server.start_smart_edit, reporting through the protocol."""
    import pr_workflow
    import sync_server

    sequence = sync_server.load_sequence()
    if not sequence:
        _emit(stream, {"error": "还没有 PR 序列数据，先读取当前序列"})
        return 0

    def job_log(message):
        text = str(message)
        sync_server._log("SMART_EDIT " + text)
        _emit(stream, {"log": text})

    def job_progress(payload):
        _emit(stream, {"progress": dict(payload or {})})

    try:
        video = sequence.get("video") or []
        source = str(video[0].get("path") or "") if video else ""
        found = sync_server.find_index(source) if source else None
        index_dir = found[1] if found else None
        result = pr_workflow.run(
            sequence, sync_server.BASE, index_dir=index_dir,
            log=job_log, on_progress=job_progress)
        result.update(sync_server.allocate_project_paths(source))
        subtitle_result = pr_workflow.write_editable_subtitle_tracks(
            result.get("index_dir") or index_dir,
            result.get("keep_spans") or [], result["project_path"],
            log=job_log)
        result["subtitle_tracks"] = list(subtitle_result.get("tracks") or [])
        result["subtitle_count"] = int(subtitle_result.get("count") or 0)
        result["subtitle_converter"] = str(subtitle_result.get("converter") or "")
        if result["subtitle_tracks"]:
            job_log("PR 可编辑字幕：简体中文、繁体中文各 %d 条" % result["subtitle_count"])
        if subtitle_result.get("warning"):
            job_log("PR 可编辑字幕：%s" % subtitle_result["warning"])
        _emit(stream, {"result": result})
    except Exception as exc:  # noqa: BLE001
        _emit(stream, {"error": str(exc)})
    return 0


def transcribe(stream, raw):
    import sync_server

    try:
        requested_tracks = None
        if raw.strip():
            payload = json.loads(raw)
            if not isinstance(payload, dict):
                raise ValueError("字幕音轨参数格式无效")
            requested_tracks = payload.get("tracks", "")
        result = sync_server.transcribe_sequence(
            log=print, requested_tracks=requested_tracks)
    except (ValueError, TypeError, json.JSONDecodeError) as exc:
        return _answer(stream, {"ok": False, "error": str(exc)}, 400)
    except Exception as exc:  # noqa: BLE001
        return _answer(stream, {"ok": False, "error": "转写失败：%s" % exc})
    return _answer(stream, result)


def timeline(stream):
    import sync_server

    try:
        data = sync_server.build_timeline()
        if not data:
            return _answer(stream, {"ok": False,
                                    "error": "还没有剪好的时间轴（先在软件里剪一条）"})
        return _answer(stream, {"ok": True, "timeline": data})
    except Exception as exc:  # noqa: BLE001
        return _answer(stream, {"ok": False, "error": "服务异常：%s" % exc})


def view(stream):
    import sync_server

    try:
        return _answer(stream, sync_server.build_view())
    except Exception as exc:  # noqa: BLE001
        return _answer(stream, {"ok": False, "error": "服务异常：%s" % exc})


def step_or_plan(stream, command):
    import sync_server

    view_data = sync_server.build_view()
    if not view_data.get("ok"):
        return _answer(stream, view_data)
    try:
        import pr_engine
        if command == "step":
            return _answer(stream, pr_engine.step(view_data, sync_server.BASE, log=print))
        result = pr_engine.plan(view_data, sync_server.BASE, log=print)
    except Exception as exc:  # noqa: BLE001
        prefix = "AI 出方案失败" if command == "step" else "AI 剪辑失败"
        return _answer(stream, {"ok": False, "error": "%s：%s" % (prefix, exc)})
    try:
        clips = view_data.get("clips") or []
        cache = dict(result)
        cache["source"] = clips[0].get("path") if clips else ""
        cache["media_duration"] = max((float(c["out"]) for c in clips), default=0.0)
        with open(os.path.join(sync_server.BASE, "工作目录", "last_plan.json"),
                  "w", encoding="utf-8") as handle:
            json.dump(cache, handle, ensure_ascii=False)
    except (OSError, ValueError, TypeError):
        pass
    return _answer(stream, result)


def key(stream, spec):
    import sync_server

    ok, message = sync_server.send_keys(spec.strip())
    sync_server._log("KEY %s → %s" % (spec.strip(), message))
    return _answer(stream, {"ok": ok, "message": message})


def focus(stream):
    import sync_server

    ok, message = sync_server.click_timeline()
    sync_server._log("FOCUS → %s" % message)
    return _answer(stream, {"ok": ok, "message": message})


def main(argv):
    stream = _protocol_stream()
    command = argv[1] if len(argv) > 1 else ""
    try:
        if command == "smart-edit":
            return smart_edit(stream)
        if command == "transcribe":
            return transcribe(stream, sys.stdin.read()) or 0
        if command == "timeline":
            return timeline(stream) or 0
        if command == "view":
            return view(stream) or 0
        if command in ("step", "plan"):
            return step_or_plan(stream, command) or 0
        if command == "key":
            return key(stream, sys.stdin.read()) or 0
        if command == "focus":
            return focus(stream) or 0
    except Exception as exc:  # noqa: BLE001
        _answer(stream, {"ok": False, "error": "服务异常：%s" % exc})
        return 1
    _answer(stream, {"ok": False, "error": "未知的桥接命令：%s" % command}, 404)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv))
