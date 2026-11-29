# -*- coding: utf-8 -*-
from __future__ import annotations

import unittest
from unittest import mock

import ffmpeg_filter_script as fs


class FilterScriptOptionTest(unittest.TestCase):
    def setUp(self):
        fs.option.cache_clear()
        self.addCleanup(fs.option.cache_clear)

    def test_modern_ffmpeg_reads_the_graph_with_slash_option(self):
        with mock.patch.object(fs, "_accepts", side_effect=lambda ff, opt: opt == fs.MODERN):
            self.assertEqual(["-/filter_complex", "g.txt"], fs.args("ffmpeg-8", "g.txt"))

    def test_old_ffmpeg_keeps_filter_complex_script(self):
        with mock.patch.object(fs, "_accepts", side_effect=lambda ff, opt: opt == fs.LEGACY):
            self.assertEqual(fs.LEGACY, fs.option("ffmpeg-6"))

    def test_probe_runs_once_per_ffmpeg(self):
        with mock.patch.object(fs, "_accepts", return_value=True) as probe:
            fs.option("a")
            fs.option("a")
            fs.option("b")
        self.assertEqual(2, probe.call_count)

    def test_unrunnable_ffmpeg_falls_back_to_modern(self):
        with mock.patch.object(fs, "_accepts", side_effect=OSError("missing")):
            self.assertEqual(fs.MODERN, fs.option("missing.exe"))

    def test_missing_binary_end_to_end(self):
        self.assertEqual(fs.MODERN, fs.option("C:/no/such/ffmpeg.exe"))


if __name__ == "__main__":
    unittest.main()
