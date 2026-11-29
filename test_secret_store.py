# -*- coding: utf-8 -*-
from __future__ import annotations

import base64
import ctypes
import sys
import unittest

import secret_store


def _protect(text, entropy=b"SmartCut.llm_api_key"):
    """和 C# SecretProtector.Protect 一样：DPAPI（当前用户）+ 固定熵，再转 base64。"""
    data = text.encode("utf-8")
    source, _a = secret_store._blob(data)
    extra, _b = secret_store._blob(entropy)
    result = secret_store._Blob()
    assert ctypes.windll.crypt32.CryptProtectData(
        ctypes.byref(source), None, ctypes.byref(extra), None, None, 0,
        ctypes.byref(result))
    try:
        return base64.b64encode(ctypes.string_at(result.pbData, result.cbData)).decode()
    finally:
        ctypes.windll.kernel32.LocalFree(result.pbData)


@unittest.skipUnless(sys.platform == "win32", "DPAPI 只有 Windows 有")
class SecretStoreTest(unittest.TestCase):
    def test_reads_key_encrypted_by_the_csharp_app(self):
        blob = _protect("sk-测试-123")
        self.assertEqual("sk-测试-123", secret_store.unprotect(blob))
        self.assertEqual("sk-测试-123", secret_store.api_key(
            {"llm_api_key": "", "llm_api_key_dpapi": blob}))

    def test_plain_key_from_the_python_settings_page_wins(self):
        blob = _protect("old")
        self.assertEqual("new", secret_store.api_key(
            {"llm_api_key": "new", "llm_api_key_dpapi": blob}))

    def test_other_entropy_or_damaged_text_gives_nothing(self):
        self.assertEqual("", secret_store.unprotect(_protect("x", b"other")))
        self.assertEqual("", secret_store.unprotect("不是 base64"))
        self.assertEqual("", secret_store.unprotect(""))
        self.assertEqual("", secret_store.api_key(None))


if __name__ == "__main__":
    unittest.main()
