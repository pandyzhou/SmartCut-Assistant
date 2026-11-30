# -*- coding: utf-8 -*-
"""CycloneDX SBOM and third-party notices for the C# release (SmartCutApp.exe / smartcut.exe).

Reads ``dotnet list <project> package --include-transitive --format json`` output (one file per
shipped project, after the release build restored them), looks up each package's licence in its
.nuspec in the NuGet package folder, and writes:

    <out>/SmartCut-dotnet.cdx.json         CycloneDX 1.5 SBOM
    <out>/THIRD_PARTY_NOTICES_DOTNET.txt   package, version, licence (and licence files in full)

Usage (in the release workflow):
    python tools/release/dotnet_sbom.py --version 2.0.0 --runtime 10.0.1 --out staging \\
        list-cli.json list-app.json

The bundled .NET runtime is listed from --runtime; the OpenCC dictionaries compiled into
SmartCut.Core carry their own NOTICE/LICENSE. Components the app downloads on the user's machine
(FFmpeg, ASR and language models, llama.cpp) are not part of the package and are only named.
"""
from __future__ import annotations

import argparse
import json
import os
import sys
import uuid
import xml.etree.ElementTree as ET
from datetime import datetime, timezone

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
OPENCC = os.path.join(ROOT, "dotnet", "src", "SmartCut.Core", "OpenCC")
# Packages whose .nuspec declares no licence: id (lower case) -> SPDX expression, checked by hand.
MANUAL = os.path.join(os.path.dirname(os.path.abspath(__file__)), "dotnet_licenses.json")

DOWNLOADED = (
    "FFmpeg（BtbN 构建，GPL）——首次需要时从上游下载并按固定 SHA-256 校验，不随安装包分发",
    "SenseVoice 语音识别模型（sherpa-onnx 导出）——首次需要时下载并校验",
    "llama.cpp（b12559，MIT）——用户在“本地模型档位”里选择下载",
    "Qwen3 GGUF 本地模型（Apache-2.0）——用户在“本地模型档位”里选择下载",
)


def packages(list_files):
    """{(id, version)} of every top-level and transitive package of the given projects."""
    found = {}
    for path in list_files:
        with open(path, encoding="utf-8-sig") as handle:
            doc = json.load(handle)
        for project in doc.get("projects") or []:
            for framework in project.get("frameworks") or []:
                for key in ("topLevelPackages", "transitivePackages"):
                    for item in framework.get(key) or []:
                        version = item.get("resolvedVersion") or item.get("requestedVersion")
                        if item.get("id") and version:
                            found.setdefault((item["id"].lower(), version), item["id"])
    return sorted(((name, version) for (_low, version), name in found.items()), key=lambda p: (p[0].lower(), p[1]))


def nuget_root():
    configured = os.environ.get("NUGET_PACKAGES")
    if configured:
        return configured
    return os.path.join(os.path.expanduser("~"), ".nuget", "packages")


def nuspec_info(root, name, version):
    """Licence expression or file text, project URL, authors and copyright from the .nuspec."""
    folder = os.path.join(root, name.lower(), version.lower())
    path = os.path.join(folder, name.lower() + ".nuspec")
    info = {"license": None, "license_text": None, "url": None, "authors": None, "copyright": None}
    if not os.path.isfile(path):
        return info
    tree = ET.parse(path)
    meta = next((child for child in tree.getroot() if child.tag.endswith("metadata")), None)
    if meta is None:
        return info
    values = {child.tag.split("}")[-1]: child for child in meta}
    lic = values.get("license")
    if lic is not None and (lic.text or "").strip():
        if lic.get("type") == "file":
            text_path = os.path.join(folder, lic.text.strip().replace("/", os.sep))
            info["license"] = "file:" + lic.text.strip()
            if os.path.isfile(text_path):
                with open(text_path, encoding="utf-8-sig", errors="replace") as handle:
                    info["license_text"] = handle.read().strip()
        else:
            info["license"] = lic.text.strip()
    elif values.get("licenseUrl") is not None:
        info["license"] = "url:" + (values["licenseUrl"].text or "").strip()
    for key, tag in (("url", "projectUrl"), ("authors", "authors"), ("copyright", "copyright")):
        if values.get(tag) is not None and (values[tag].text or "").strip():
            info[key] = values[tag].text.strip()
    return info


def licences(info):
    value = info["license"]
    if not value:
        return []
    if value.startswith("file:"):
        return [{"license": {"name": "见随附许可文件 " + value[5:]}}]
    if value.startswith("url:"):
        return [{"license": {"name": "见许可链接", "url": value[4:]}}]
    return [{"expression": value}]


def manual_licences(path=MANUAL):
    if not os.path.isfile(path):
        return {}
    with open(path, encoding="utf-8") as handle:
        return {key.lower(): value for key, value in json.load(handle).items() if not key.startswith("_")}


def build(version, runtime, list_files, stamp=None, serial=None, root=None, manual=None):
    root = root or nuget_root()
    manual = manual_licences() if manual is None else manual
    rows = []
    for name, ver in packages(list_files):
        info = nuspec_info(root, name, ver)
        if not info["license"] and name.lower() in manual:
            info["license"] = manual[name.lower()]
        rows.append((name, ver, info))
    components = []
    for name, ver, info in rows:
        component = {"type": "library", "bom-ref": "pkg:nuget/%s@%s" % (name, ver), "name": name,
                     "version": ver, "purl": "pkg:nuget/%s@%s" % (name, ver)}
        if licences(info):
            component["licenses"] = licences(info)
        if info["url"]:
            component["externalReferences"] = [{"type": "website", "url": info["url"]}]
        components.append(component)
    if runtime:
        components.append({"type": "framework", "bom-ref": "pkg:nuget/Microsoft.NETCore.App.Runtime.win-x64@" + runtime,
                           "name": "Microsoft.NETCore.App.Runtime.win-x64", "version": runtime,
                           "purl": "pkg:nuget/Microsoft.NETCore.App.Runtime.win-x64@" + runtime,
                           "licenses": [{"expression": "MIT"}]})
    components.append({"type": "data", "bom-ref": "opencc-dictionaries", "name": "OpenCC dictionaries",
                       "licenses": [{"expression": "Apache-2.0"}],
                       "externalReferences": [{"type": "website", "url": "https://github.com/BYVoid/OpenCC"}]})
    sbom = {
        "bomFormat": "CycloneDX", "specVersion": "1.5",
        "serialNumber": "urn:uuid:%s" % (serial or uuid.uuid4()), "version": 1,
        "metadata": {
            "timestamp": stamp or datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            "component": {"type": "application", "bom-ref": "smartcut", "name": "SmartCut 智能剪辑助手（C# 版）",
                          "version": version, "licenses": [{"expression": "MIT"}]},
        },
        "components": components,
    }
    lines = ["SmartCut 智能剪辑助手（C# 版）%s 第三方组件说明" % version, "",
             "本软件以 MIT 许可发布（见 LICENSE）。安装包里还包含下列第三方组件，各自按其许可分发。", ""]
    for name, ver, info in rows:
        lines.append("%s %s" % (name, ver))
        lines.append("  许可：%s" % (info["license"] or "未在包里声明"))
        for label, key in (("项目", "url"), ("作者", "authors"), ("版权", "copyright")):
            if info[key]:
                lines.append("  %s：%s" % (label, info[key]))
        if info["license_text"]:
            lines += ["", info["license_text"], ""]
        lines.append("")
    if runtime:
        lines += ["Microsoft .NET Runtime %s（随程序自包含发布）" % runtime, "  许可：MIT",
                  "  项目：https://github.com/dotnet/runtime", ""]
    lines += ["OpenCC 简繁转换词典（编进 SmartCut.Core）", "  许可：Apache-2.0", ""]
    for file_name in ("NOTICE.txt", "LICENSE.txt"):
        path = os.path.join(OPENCC, file_name)
        if os.path.isfile(path):
            with open(path, encoding="utf-8-sig") as handle:
                lines += [handle.read().strip(), ""]
    lines += ["不随安装包分发、在用户机器上按需下载的组件："] + ["  · " + item for item in DOWNLOADED] + [""]
    return sbom, "\n".join(lines)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--version", required=True)
    parser.add_argument("--runtime", default="")
    parser.add_argument("--out", required=True)
    parser.add_argument("lists", nargs="+")
    args = parser.parse_args(argv)
    sbom, notices = build(args.version, args.runtime, args.lists)
    missing = [c["name"] for c in sbom["components"] if c["type"] == "library" and "licenses" not in c]
    os.makedirs(args.out, exist_ok=True)
    with open(os.path.join(args.out, "SmartCut-dotnet.cdx.json"), "w", encoding="utf-8", newline="\n") as handle:
        json.dump(sbom, handle, ensure_ascii=False, indent=2)
        handle.write("\n")
    with open(os.path.join(args.out, "THIRD_PARTY_NOTICES_DOTNET.txt"), "w", encoding="utf-8-sig", newline="\r\n") as handle:
        handle.write(notices + "\n")
    print("SBOM：%d 个组件" % len(sbom["components"]))
    if missing:
        print("这些包没有声明许可，发布前要人工确认：%s" % ", ".join(missing), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
