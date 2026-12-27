#!/usr/bin/env bash
# Fetch the CefGlue C# bindings for CEF at a pinned commit and copy them into external/cefglue, so the mod, the
# helper and the browser test compile them in (one DLL, no extra assemblies).
#
# Source: space-wizards/cefglue (MIT), the fork of Xilium CefGlue that Space Station 14's engine keeps up to date
# with current Chromium. The pinned commit is generated for the CEF build in CefEnvironment.CefVersion: change
# COMMIT, CefEnvironment.CefVersion, CefEnvironment.Packages (with their SHA-256) and CEF_VERSION in build.yml
# together. CefRuntime.Load refuses a libcef whose API hash doesn't match the bindings.
#
# Usage: bash tools/fetch_cefglue.sh [<repo_root>]
set -euo pipefail
ROOT="${1:-.}"
REPO=https://github.com/space-wizards/cefglue
COMMIT=4a31c2a42da79f2a6add0cab0c926d4d9734b404   # CEF 154.0.34 (Chromium 154.0.8037.98)
DEST="$ROOT/external/cefglue"

# Goes up when this script changes what it makes of the same commit.
MADE="$COMMIT order2"

if [ -f "$DEST/.commit" ] && [ "$(cat "$DEST/.commit")" = "$MADE" ]; then
  echo "CefGlue $COMMIT already in $DEST"; exit 0
fi

TMP=$(mktemp -d)
git -C "$TMP" init -q
git -C "$TMP" remote add origin "$REPO"
git -C "$TMP" fetch -q --depth 1 origin "$COMMIT"
git -C "$TMP" checkout -q FETCH_HEAD
[ "$(git -C "$TMP" rev-parse HEAD)" = "$COMMIT" ] || { echo "CefGlue: got a different commit than the pinned one"; exit 1; }

rm -rf "$DEST"
mkdir -p "$DEST"
cp "$TMP/LICENSE" "$DEST/LICENSE"
# Exactly the files CefGlue.csproj compiles (it lists them one by one, and leaves a few on disk out), minus the
# message-router wrapper we don't use. Each gets "#pragma warning disable" in front: their warnings are not ours to
# fix, and the mod builds with -warnaserror.
python3 - "$TMP/CefGlue" "$DEST" <<'EOF'
import os, re, sys
src, dst = sys.argv[1], sys.argv[2]
files = []
for project in ("CefGlue.csproj", "CefGlue.g.props"):
    text = open(os.path.join(src, project), encoding="utf-8-sig").read()
    files += [m.replace("\\", "/") for m in re.findall(r'<Compile Include="([^"]+)"', text)]
files = sorted(set(f for f in files if not f.startswith("Wrapper/")))
if len(files) < 400 or any("*" in f for f in files):
    sys.exit(f"CefGlue: unexpected compile list ({len(files)} files): the project layout changed")
for f in files:
    data = open(os.path.join(src, f), "rb").read()
    if data.startswith(b"\xef\xbb\xbf"):
        data = data[3:]
    out = os.path.join(dst, f)
    os.makedirs(os.path.dirname(out), exist_ok=True)
    with open(out, "wb") as o:
        o.write(b"#pragma warning disable\n" + data)
print(f"{len(files)} files")

# Chromium puts functions that were added later at the end of a class's table (cef_parser.py, _version_order_funcs);
# this generator writes them where they stand in the header. Every call behind such a function then lands one place off
# (ResolveHost called GetMediaRouter and ended the process). Put them in Chromium's order.
plain = lambda name: name.replace("_", "").lower()
tables = {plain(f[:-len("_t.g.cs")]): os.path.join(dst, "Interop", "Classes.g", f)
          for f in os.listdir(os.path.join(dst, "Interop", "Classes.g")) if f.endswith("_t.g.cs")}
moved = []
for folder, _, names in os.walk(os.path.join(os.path.dirname(src), "CefGlue.Interop.Gen", "include")):
    for name in sorted(n for n in names if n.endswith(".h")):
        text = open(os.path.join(folder, name), encoding="utf-8", errors="replace").read()
        for cls in re.finditer(r"^class (Cef\w+)[^;{]*\{(.*?)^\};", text, re.M | re.S):
            added = {}
            for attribs, func in re.findall(r"/\*--cef\(((?:(?!\*/).)*)\)--\*/\s*virtual\b[^;]*?\b(\w+)\(", cls.group(2), re.S):
                version = re.search(r"added=(\w+)", attribs)
                added[plain(func)] = 0 if not version else int(version.group(1)) if version.group(1).isdigit() else 10 ** 9
            if not any(added.values()):
                continue
            struct = tables.get(plain(cls.group(1)))
            if struct is None:
                sys.exit(f"CefGlue: no table found for {cls.group(1)}, so its order can't be checked")
            lines = open(struct, encoding="utf-8").read().split("\n")
            slots = [i for i, l in enumerate(lines) if re.search(r"internal delegate\* unmanaged<.*> _(\w+);", l)]
            slots = [i for i in slots if plain(re.search(r" _(\w+);", lines[i]).group(1)) in added]   # not the base class's
            order = sorted(slots, key=lambda i: added[plain(re.search(r" _(\w+);", lines[i]).group(1))])
            if order != slots:
                was = list(lines)
                for to, i in zip(slots, order):
                    lines[to] = was[i]
                open(struct, "w", encoding="utf-8").write("\n".join(lines))
                moved.append(cls.group(1))
print("function tables put in Chromium's order: " + (", ".join(moved) or "none"))
EOF
echo "$MADE" > "$DEST/.commit"
echo "CefGlue $COMMIT: $(find "$DEST" -name '*.cs' | wc -l) files in $DEST"
rm -rf "$TMP"
