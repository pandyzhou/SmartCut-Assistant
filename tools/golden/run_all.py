# -*- coding: utf-8 -*-
"""Dump what the Python code returns, for the golden tests of the C# port.

The reference job of ci.yml runs this on Windows (where SmartCut runs) before its .NET
tests; dotnet/tests/SmartCut.Tests/Golden keeps a copy of the output for the dotnet workflow::

    python tools/golden/run_all.py <output dir>

Every g_*.py module listed below has NAME and cases(); each becomes
<output dir>/<NAME>.json.  Nothing in this folder ships with the app.
"""
from __future__ import annotations

import json
import os
import platform
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, ROOT)
sys.path.insert(1, HERE)

MODULES = ("g_py_compat", "g_cut_strength", "g_pr_workflow", "g_autocut",
           "g_silence_trim", "g_boundary", "g_spans", "g_captions", "g_remap",
           "g_opencc", "g_coords", "g_media", "g_asr_profile", "g_evidence", "g_terms", "g_audio", "g_features",
           "g_edit_plan", "g_render", "g_pipeline", "g_llm", "g_model_editor", "g_script_writer", "g_transitions", "g_finish", "g_director_text", "g_director_audio", "g_director_loop", "g_visual", "g_memory", "g_seam", "g_render_qc", "g_bridge_routes", "g_proofread")


def main(argv):
    if len(argv) != 2:
        print("用法：python tools/golden/run_all.py <输出目录>", file=sys.stderr)
        return 2
    out_dir = os.path.abspath(argv[1])
    os.makedirs(out_dir, exist_ok=True)
    # Modules that make files for the C# tests (g_media's media files) put them here.
    os.environ["SMARTCUT_GOLDEN_OUT"] = out_dir
    for module_name in MODULES:
        module = __import__(module_name)
        cases = module.cases()
        doc = {
            "schema": 1,
            "module": module.NAME,
            "python": platform.python_version(),
            "cwd": os.getcwd(),
            "cases": cases,
        }
        path = os.path.join(out_dir, module.NAME + ".json")
        with open(path, "w", encoding="utf-8", newline="\n") as handle:
            json.dump(doc, handle, ensure_ascii=False, allow_nan=False,
                      separators=(",", ":"))
        print("%s：%d 个用例 -> %s" % (module.NAME, len(cases), path))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
