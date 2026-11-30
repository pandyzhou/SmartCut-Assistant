# -*- coding: utf-8 -*-
"""The Premiere bridge is the C# smartcut.exe when installed; SMARTCUT_BRIDGE=python keeps Python."""
import os
import sys
import tempfile
import unittest
from unittest import mock

import app_main


class DotnetBridgeSwitchTests(unittest.TestCase):
    @staticmethod
    def _with_exe(root):
        exe = os.path.join(root, "bin", "smartcut", "smartcut.exe")
        os.makedirs(os.path.dirname(exe))
        open(exe, "wb").close()
        return exe

    def test_installed_exe_is_the_default(self):
        with tempfile.TemporaryDirectory() as root:
            exe = self._with_exe(root)
            for value in ("", "dotnet"):
                with self.subTest(value=value), \
                        mock.patch.dict(os.environ, {"SMARTCUT_BRIDGE": value, "SMARTCUT_BRIDGE_EXE": ""}):
                    self.assertEqual(exe, app_main._dotnet_bridge_exe(root))

    def test_python_bridge_can_be_asked_for(self):
        with tempfile.TemporaryDirectory() as root:
            self._with_exe(root)
            with mock.patch.dict(os.environ, {"SMARTCUT_BRIDGE": "python", "SMARTCUT_BRIDGE_EXE": ""}):
                self.assertIsNone(app_main._dotnet_bridge_exe(root))

    def test_without_exe_falls_back(self):
        with tempfile.TemporaryDirectory() as root:
            with mock.patch.dict(os.environ, {"SMARTCUT_BRIDGE": "", "SMARTCUT_BRIDGE_EXE": ""}):
                self.assertIsNone(app_main._dotnet_bridge_exe(root))

    def test_bridge_command_carries_home_python_and_parent(self):
        with tempfile.TemporaryDirectory() as root, \
                mock.patch.dict(os.environ, {"SMARTCUT_BRIDGE_PORT": "17999"}), \
                mock.patch("subprocess.Popen") as popen:
            app_main._start_dotnet_bridge("C:/x/smartcut.exe", root)
            command = popen.call_args.args[0]
            self.assertEqual(["C:/x/smartcut.exe", "bridge", "--home", root,
                              "--python", sys.executable, "--parent-pid", str(os.getpid()),
                              "--port", "17999"], command)


if __name__ == "__main__":
    unittest.main()
