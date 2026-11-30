# -*- coding: utf-8 -*-
"""autopilot's analysis stage runs the C# analyzer (smartcut.exe analyze) when it is installed."""
from __future__ import annotations

import os
import tempfile
import unittest
from unittest import mock

import autopilot


class DotnetAnalyzerSwitchTest(unittest.TestCase):
    def _with_exe(self, base):
        exe = os.path.join(base, "bin", "smartcut", "smartcut.exe")
        os.makedirs(os.path.dirname(exe))
        open(exe, "wb").close()
        return exe

    def test_installed_exe_is_the_default(self):
        with tempfile.TemporaryDirectory() as base:
            exe = self._with_exe(base)
            for value in ("", "dotnet"):
                with self.subTest(value=value), mock.patch.object(autopilot, "BASE", base), \
                        mock.patch.dict(os.environ, {"SMARTCUT_ANALYZE": value, "SMARTCUT_ANALYZE_EXE": ""}):
                    self.assertEqual(autopilot._dotnet_analyzer_exe(), exe)

    def test_python_can_be_asked_for(self):
        with tempfile.TemporaryDirectory() as base:
            self._with_exe(base)
            with mock.patch.object(autopilot, "BASE", base), \
                    mock.patch.dict(os.environ, {"SMARTCUT_ANALYZE": "Python", "SMARTCUT_ANALYZE_EXE": ""}):
                self.assertIsNone(autopilot._dotnet_analyzer_exe())

    def test_missing_exe_keeps_the_python_analyzer(self):
        with tempfile.TemporaryDirectory() as base:
            with mock.patch.object(autopilot, "BASE", base), \
                    mock.patch.dict(os.environ, {"SMARTCUT_ANALYZE": "", "SMARTCUT_ANALYZE_EXE": ""}):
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
