# -*- coding: utf-8 -*-
"""读 C# 版设置页加密保存的 API Key（conf/settings.json 的 llm_api_key_dpapi）。

C# 版用 Windows DPAPI（当前用户）加密，熵是 ``SmartCut.llm_api_key``，再存成 base64。
只有同一台电脑上的同一个 Windows 账户能解开；解不开、不是 Windows 时返回空串。
"""
from __future__ import annotations

import base64
import binascii
import ctypes
import sys

FIELD = "llm_api_key_dpapi"
_ENTROPY = b"SmartCut.llm_api_key"


class _Blob(ctypes.Structure):
    _fields_ = [("cbData", ctypes.c_uint32),
                ("pbData", ctypes.POINTER(ctypes.c_char))]


def _blob(data):
    buffer = ctypes.create_string_buffer(data, len(data))
    return _Blob(len(data), ctypes.cast(buffer, ctypes.POINTER(ctypes.c_char))), buffer


def unprotect(text) -> str:
    if sys.platform != "win32" or not isinstance(text, str) or not text.strip():
        return ""
    try:
        data = base64.b64decode(text.strip(), validate=True)
    except (binascii.Error, ValueError):
        return ""
    source, _keep_source = _blob(data)
    entropy, _keep_entropy = _blob(_ENTROPY)
    result = _Blob()
    crypt32 = ctypes.windll.crypt32
    kernel32 = ctypes.windll.kernel32
    if not crypt32.CryptUnprotectData(ctypes.byref(source), None,
                                      ctypes.byref(entropy), None, None, 0,
                                      ctypes.byref(result)):
        return ""
    try:
        return ctypes.string_at(result.pbData, result.cbData).decode("utf-8", "replace")
    finally:
        kernel32.LocalFree(result.pbData)


def api_key(settings) -> str:
    """明文 llm_api_key 优先（Python 设置页写的），没有再解密 C# 写的那份。"""
    if not isinstance(settings, dict):
        return ""
    plain = str(settings.get("llm_api_key") or "").strip()
    return plain or unprotect(settings.get(FIELD)).strip()
