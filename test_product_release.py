# -*- coding: utf-8 -*-
"""Fast offline checks for product metadata, docs and the source installer."""
from __future__ import annotations

from pathlib import Path
import re
import subprocess
import tempfile
import unittest
from unittest import mock

import installer
import product_info


ROOT = Path(__file__).resolve().parent


class ProductReleaseTests(unittest.TestCase):
    def test_product_metadata_is_canonical(self):
        self.assertEqual("SmartCut 智能剪辑助手", product_info.PRODUCT_NAME)
        self.assertEqual("SmartCutAssistant", product_info.PRODUCT_ID)
        self.assertEqual("1.1.6", product_info.VERSION)
        self.assertIn("瓜子神教大主教", product_info.COPYRIGHT)
        self.assertIn("不无聊的子枫哥", product_info.COPYRIGHT)
        self.assertNotIn("DeepSeek", product_info.COPYRIGHT)
        self.assertNotIn("Codex", product_info.COPYRIGHT)

    def test_required_docs_and_tutorial_targets_exist(self):
        required = (
            "README.md", "NOTICE.md", "THIRD_PARTY_NOTICES.md",
            "RELEASE_CHECKLIST.md", "docs/安装指南.md", "docs/Premiere插件.md",
            "docs/API模型.md", "docs/字幕与工程.md", "docs/故障排查.md",
            "docs/开发与构建.md",
        )
        for relative in required:
            self.assertTrue((ROOT / relative).is_file(), relative)

        for relative in ("README.md", "NOTICE.md", "docs/开发与构建.md"):
            text = (ROOT / relative).read_text(encoding="utf-8")
            for target in re.findall(r"\[[^]]+\]\(([^)#]+)(?:#[^)]+)?\)", text):
                if re.match(r"^[a-z]+://", target, re.I):
                    continue
                self.assertTrue((ROOT / relative).parent.joinpath(target).resolve().exists(),
                                "%s -> %s" % (relative, target))

    def test_ui_has_real_tutorial_and_subtitle_actions(self):
        cards = (ROOT / "cards_ui.py").read_text(encoding="utf-8")
        autoedit = (ROOT / "ui_autoedit.py").read_text(encoding="utf-8")
        self.assertNotIn("self._stub(", cards)
        self.assertNotIn("def _stub(", cards)
        self.assertIn('self.quick_sub("srt")', cards)
        self.assertIn('self.quick_sub("ass")', cards)
        self.assertNotIn("使用说明.txt", autoedit)
        self.assertNotIn("待改记录.md", autoedit)

    def test_runtime_requirements_cover_imported_optional_features(self):
        text = (ROOT / "requirements.txt").read_text(encoding="utf-8").lower()
        for package in ("opencc-python-reimplemented", "rapidocr-onnxruntime",
                        "onnxruntime", "pillow", "pyclipper", "shapely"):
            self.assertIn(package, text)
        self.assertNotIn("pyinstaller", text)

    def test_missing_command_returns_diagnostic_instead_of_crashing(self):
        result = installer.run(["__smartcut_missing_command_1b9f2c__"])
        self.assertEqual(127, result.returncode)
        self.assertTrue(result.stderr)

    def test_no_python_launcher_or_path_candidate_is_handled(self):
        missing = subprocess.CompletedProcess([], 127, "", "not found")
        with mock.patch.object(installer, "run", return_value=missing), \
                mock.patch.object(installer, "python_is_usable", return_value=None), \
                mock.patch.object(installer.glob, "glob", return_value=[]), \
                mock.patch.object(installer.shutil, "which", return_value=None):
            self.assertEqual((None, "未找到"), installer.find_base_python())

    def test_missing_winget_gives_manual_install_hint(self):
        with mock.patch.object(installer.subprocess, "run", side_effect=FileNotFoundError("winget")), \
                mock.patch.object(installer, "log") as log:
            self.assertIsNone(installer.install_python_312())
        output = "\n".join(str(call.args[0]) for call in log.call_args_list if call.args)
        self.assertIn("https://www.python.org/downloads/", output)

    def test_requirements_change_invalidates_install_stamp(self):
        with tempfile.TemporaryDirectory() as temp:
            req = Path(temp) / "requirements.txt"
            stamp = Path(temp) / "requirements.sha256"
            req.write_text("numpy>=1.26\n", encoding="utf-8")
            with mock.patch.object(installer, "REQ_FILE", str(req)), \
                    mock.patch.object(installer, "DEPS_STAMP", str(stamp)), \
                    mock.patch.object(installer, "deps_ok", return_value=True):
                self.assertFalse(installer.dependencies_current())
                stamp.write_text(installer.requirements_digest(), encoding="ascii")
                self.assertTrue(installer.dependencies_current())
                req.write_text("numpy>=1.26\nopencc-python-reimplemented\n", encoding="utf-8")
                self.assertFalse(installer.dependencies_current())

    def test_repeated_dependency_setup_skips_network(self):
        with mock.patch.object(installer.os.path, "isfile", return_value=True), \
                mock.patch.object(installer, "dependencies_current", return_value=True), \
                mock.patch.object(installer, "run") as run, \
                mock.patch.object(installer, "log"):
            self.assertTrue(installer.ensure_deps())
            run.assert_not_called()

    def test_missing_requirements_stops_before_pip(self):
        with mock.patch.object(installer.os.path, "isfile", return_value=False), \
                mock.patch.object(installer, "run") as run, \
                mock.patch.object(installer, "log"):
            self.assertFalse(installer.ensure_deps())
            run.assert_not_called()

    def test_removed_noop_cli_options(self):
        source = (ROOT / "autocut.py").read_text(encoding="utf-8")
        self.assertNotIn('add_argument("--ratio"', source)
        self.assertNotIn('add_argument("--target-min"', source)
        self.assertIn('add_argument("--keep-percent"', source)


if __name__ == "__main__":
    unittest.main()
