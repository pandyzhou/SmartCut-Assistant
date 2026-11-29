# -*- coding: utf-8 -*-
"""SMARTCUT_BRIDGE=dotnet switches the Premiere bridge to the C# smartcut.exe."""
import os
import sys
import tempfile
import unittest
from unittest import mock

import app_main


class DotnetBridgeSwitchTests(unittest.TestCase):
    def test_python_bridge_stays_default(self):
        with tempfile.TemporaryDirectory() as root, mock.patch.dict(os.environ, {}, clear=False):
            os.environ.pop("SMARTCUT_BRIDGE", None)
            self.assertIsNone(app_main._dotnet_bridge_exe(root))

    def test_opt_in_finds_exe_beside_the_app(self):
        with tempfile.TemporaryDirectory() as root:
            exe = os.path.join(root, "bin", "smartcut", "smartcut.exe")
            os.makedirs(os.path.dirname(exe))
            open(exe, "wb").close()
            with mock.patch.dict(os.environ, {"SMARTCUT_BRIDGE": "dotnet", "SMARTCUT_BRIDGE_EXE": ""}):
                self.assertEqual(exe, app_main._dotnet_bridge_exe(root))

    def test_opt_in_without_exe_falls_back(self):
        with tempfile.TemporaryDirectory() as root:
            with mock.patch.dict(os.environ, {"SMARTCUT_BRIDGE": "dotnet", "SMARTCUT_BRIDGE_EXE": ""}):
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
