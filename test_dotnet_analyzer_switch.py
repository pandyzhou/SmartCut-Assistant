# -*- coding: utf-8 -*-
"""The switch that lets autopilot's analysis stage run the C# analyzer (smartcut.exe analyze)."""
from __future__ import annotations

import os
import tempfile
import unittest
from unittest import mock

import autopilot


class DotnetAnalyzerSwitchTest(unittest.TestCase):
    def test_off_unless_asked(self):
        with mock.patch.dict(os.environ, {"SMARTCUT_ANALYZE": ""}):
            self.assertIsNone(autopilot._dotnet_analyzer_exe())

    def test_uses_exe_next_to_the_app_when_asked(self):
        with tempfile.TemporaryDirectory() as base:
            exe = os.path.join(base, "bin", "smartcut", "smartcut.exe")
            os.makedirs(os.path.dirname(exe))
            open(exe, "wb").close()
            with mock.patch.object(autopilot, "BASE", base), \
                    mock.patch.dict(os.environ, {"SMARTCUT_ANALYZE": "dotnet", "SMARTCUT_ANALYZE_EXE": ""}):
                self.assertEqual(autopilot._dotnet_analyzer_exe(), exe)

    def test_missing_exe_keeps_the_python_analyzer(self):
        with tempfile.TemporaryDirectory() as base:
            with mock.patch.object(autopilot, "BASE", base), \
                    mock.patch.dict(os.environ, {"SMARTCUT_ANALYZE": "dotnet", "SMARTCUT_ANALYZE_EXE": ""}):
                self.assertIsNone(autopilot._dotnet_analyzer_exe())

    def test_command_matches_index_py_arguments(self):
        with mock.patch.object(autopilot, "BASE", "C:\\SmartCut"), \
                mock.patch("llm_gateway.backend_signature", return_value="local"):
            self.assertEqual(
                autopilot._dotnet_analyzer_command("smartcut.exe", "D:\\录像\\a.mkv", "D:\\索引\\a"),
                ["smartcut.exe", "analyze", "D:\\录像\\a.mkv", "--out", "D:\\索引\\a", "--step", "2",
                 "--home", "C:\\SmartCut", "--backend-signature", "local"])


if __name__ == "__main__":
    unittest.main()
