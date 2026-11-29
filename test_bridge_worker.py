# -*- coding: utf-8 -*-
"""The Python half of the C# Premiere bridge answers in its one-line protocol."""
import json
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = os.path.dirname(os.path.abspath(__file__))


def run_worker(home, *args, stdin=""):
    env = dict(os.environ, SMARTCUT_HOME=home, PYTHONUTF8="1", PYTHONIOENCODING="utf-8")
    done = subprocess.run(
        [sys.executable, os.path.join(ROOT, "bridge_worker.py"), *args],
        input=stdin, capture_output=True, text=True, encoding="utf-8", env=env,
        cwd=home, timeout=120)
    lines = [line[len("@@SMARTCUT@@ "):] for line in done.stdout.splitlines()
             if line.startswith("@@SMARTCUT@@ ")]
    return [json.loads(line) for line in lines], done


class BridgeWorkerProtocolTests(unittest.TestCase):
    def test_timeline_without_edits_reports_missing_timeline(self):
        with tempfile.TemporaryDirectory() as home:
            messages, done = run_worker(home, "timeline")
            self.assertEqual(1, len(messages), done.stderr)
            self.assertEqual(200, messages[0]["status"])
            self.assertFalse(messages[0]["payload"]["ok"])
            self.assertIn("还没有剪好的时间轴", messages[0]["payload"]["error"])

    def test_smart_edit_without_sequence_reports_error(self):
        with tempfile.TemporaryDirectory() as home:
            messages, done = run_worker(home, "smart-edit")
            self.assertEqual([{"error": "还没有 PR 序列数据，先读取当前序列"}], messages, done.stderr)

    def test_transcribe_rejects_non_object_body_like_the_python_bridge(self):
        with tempfile.TemporaryDirectory() as home:
            messages, done = run_worker(home, "transcribe", stdin="[1, 2]")
            self.assertEqual(400, messages[-1]["status"], done.stderr)
            self.assertEqual("字幕音轨参数格式无效", messages[-1]["payload"]["error"])

    def test_unknown_command_is_refused(self):
        with tempfile.TemporaryDirectory() as home:
            messages, _done = run_worker(home, "nonsense")
            self.assertEqual(404, messages[-1]["status"])
            self.assertFalse(messages[-1]["payload"]["ok"])


if __name__ == "__main__":
    unittest.main()
