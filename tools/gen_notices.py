#!/usr/bin/env python3
"""Generate THIRD-PARTY-NOTICES.txt: every open-source component shipped with FastDesk and its
license text. Re-run after changing dependencies:

    python3 tools/gen_notices.py --pdfium <pdfium dir> > THIRD-PARTY-NOTICES.txt
"""
import argparse, glob, json, os, subprocess, sys

ap = argparse.ArgumentParser()
ap.add_argument("--pdfium", required=True, help="unpacked pdfium-binaries directory (has LICENSE, licenses/)")
ap.add_argument("--nuget", default=os.path.expanduser("~/.nuget/packages"))
ap.add_argument("--dotnet", default=os.path.expanduser("~/.dotnet"))
a = ap.parse_args()

out = []
def section(title):
    out.append("\n" + "=" * 78 + "\n" + title + "\n" + "=" * 78 + "\n")
def read(p):
    with open(p, encoding="utf-8", errors="replace") as f:
        return f.read().strip() + "\n"

out.append("""FastDesk — Third-Party Notices
==============================

FastDesk includes the open-source components listed below. Each is used under its own
license, reproduced in this file. These licenses apply to the listed components only; they
do not change the license of FastDesk itself.
""")

# ---------------------------------------------------------------- PDFium
section("PDFium (pdfium-binaries build chromium/8179) — BSD-3-Clause / Apache-2.0 and bundled libraries")
out.append(read(os.path.join(a.pdfium, "LICENSE")))
for p in sorted(glob.glob(os.path.join(a.pdfium, "licenses", "*"))):
    out.append("\n--- " + os.path.basename(p) + " ---\n")
    out.append(read(p))

# ---------------------------------------------------------------- SkiaSharp
for pkg in ["skiasharp", "skiasharp.views.wpf", "skiasharp.nativeassets.win32"]:
    d = sorted(glob.glob(os.path.join(a.nuget, pkg, "*")))[-1]
    section(f"{pkg} {os.path.basename(d)} (NuGet) — MIT")
    out.append(read(os.path.join(d, "LICENSE.txt")))
    tp = os.path.join(d, "THIRD-PARTY-NOTICES.txt")
    if os.path.exists(tp):
        out.append("\n--- third-party notices of " + pkg + " (Skia and its dependencies) ---\n")
        out.append(read(tp))

# ---------------------------------------------------------------- WebView2 SDK (앙카 / 스리브 산출 window)
d = sorted(glob.glob(os.path.join(a.nuget, "microsoft.web.webview2", "*")))[-1]
section(f"Microsoft.Web.WebView2 {os.path.basename(d)} (NuGet) — BSD-3-Clause")
lic = next((p for p in [os.path.join(d, "LICENSE.txt"), os.path.join(d, "license.txt")] if os.path.exists(p)), None)
out.append(read(lic) if lic else "Copyright (C) Microsoft Corporation. All rights reserved. See https://www.nuget.org/packages/Microsoft.Web.WebView2/ for the license.\n")

# ---------------------------------------------------------------- pdf.js (inside the aiwa counting engine)
section("PDF.js (Mozilla) — Apache-2.0 (Assets/anchor/engine, the aiwa 앙카 / 스리브 counting engine)")
out.append(read(os.path.join(os.path.dirname(__file__), "..", "ui", "FastDesk.UI", "Assets", "anchor", "engine", "LICENSE-pdfjs.txt")))

# ---------------------------------------------------------------- ONNX Runtime + orientation model (바로 세우기)
d = sorted(glob.glob(os.path.join(a.nuget, "microsoft.ml.onnxruntime", "*")))[-1]
section(f"Microsoft.ML.OnnxRuntime {os.path.basename(d)} (NuGet) — MIT")
out.append(read(os.path.join(d, "LICENSE")))
tp = os.path.join(d, "ThirdPartyNotices.txt")
if os.path.exists(tp):
    out.append("\n--- ONNX Runtime third-party notices ---\n")
    out.append(read(tp))
section("RapidOrientation document orientation model (PaddlePaddle PP-LCNet, ONNX) — Apache-2.0 (Assets/orientation)")
out.append(read(os.path.join(os.path.dirname(__file__), "..", "ui", "FastDesk.UI", "Assets", "orientation", "NOTICE.txt")))
out.append(read(os.path.join(os.path.dirname(__file__), "..", "ui", "FastDesk.UI", "Assets", "anchor", "engine", "LICENSE-pdfjs.txt")))

# ---------------------------------------------------------------- .NET
section(".NET runtime and WPF (self-contained) — MIT")
out.append(read(os.path.join(a.dotnet, "LICENSE.txt")))
tpn = os.path.join(a.dotnet, "ThirdPartyNotices.txt")
if os.path.exists(tpn):
    out.append("\n--- .NET third-party notices ---\n")
    out.append(read(tpn))

# ---------------------------------------------------------------- Rust crates
meta = json.loads(subprocess.check_output(
    ["cargo", "metadata", "--format-version", "1", "--filter-platform", "x86_64-pc-windows-msvc"],
    cwd=os.path.join(os.path.dirname(__file__), "..")))
pkgs = {p["id"]: p for p in meta["packages"]}
nodes = {n["id"]: n for n in meta["resolve"]["nodes"]}
root = next(p["id"] for p in meta["packages"] if p["name"] == "fastdesk-core")
seen, stack = set(), [root]
while stack:  # normal (non-dev, non-build) dependencies only = what is linked into fastdesk_core.dll
    i = stack.pop()
    if i in seen:
        continue
    seen.add(i)
    for d in nodes[i]["deps"]:
        if any(k["kind"] is None for k in d["dep_kinds"]):
            stack.append(d["pkg"])
seen.discard(root)
crates = sorted((pkgs[i] for i in seen), key=lambda p: (p["name"], p["version"]))

section("Rust crates linked into fastdesk_core.dll")
for p in crates:
    out.append(f"  {p['name']} {p['version']} — {p.get('license') or 'see license file'}\n")

PREF = ["LICENSE-MIT", "LICENSE.MIT", "LICENSE-MIT.md", "license-mit", "LICENSE", "LICENSE.md", "LICENSE.txt", "COPYING",
        "LICENSE-ZLIB", "LICENSE-ZLIB.md", "LICENSE-BSD", "LICENSE-CC0", "LICENSE-APACHE", "LICENSE-APACHE.md", "UNLICENSE"]
apache_needed = False
for p in crates:
    d = os.path.dirname(p["manifest_path"])
    files = {f.lower(): f for f in os.listdir(d)}
    chosen = []
    for want in PREF:
        f = files.get(want.lower())
        if f and f not in chosen:
            chosen.append(f)
            if not want.upper().startswith("LICENSE-APACHE") and want.upper() != "UNLICENSE":
                break
    for extra in ["LICENSE-UNICODE"]:  # "AND" licenses are always added
        f = files.get(extra.lower())
        if f and f not in chosen:
            chosen.append(f)
    lic = p.get("license") or ""
    out.append(f"\n--- {p['name']} {p['version']} ({lic}) ---\n")
    if chosen:
        for f in chosen:
            out.append(read(os.path.join(d, f)))
    else:
        out.append(f"License: {lic}. Source: {p.get('repository') or 'crates.io/crates/' + p['name']}\n")
    if lic.strip() == "Apache-2.0" or (chosen and chosen[0].upper().startswith("LICENSE-APACHE")):
        apache_needed = True

sys.stdout.write("".join(out))
