#!/usr/bin/env bash
# Publish the Chromium helper program (helper/CefHelper.csproj) for each platform the browser supports and zip each
# one into obj/helpers/cefhelper-<rid>.zip, which IngameComputer.csproj embeds in the mod DLL.
# Framework-dependent: it runs on the .NET 10 runtime the game already needs.
#
# Usage: bash tools/build_helpers.sh [<repo_root>]
set -euo pipefail
ROOT="$(cd "${1:-.}" && pwd)"
OUT="$ROOT/obj/helpers"
mkdir -p "$OUT"
for RID in win-x64 linux-x64; do
  PUB="$ROOT/obj/helper-publish/$RID"
  rm -rf "$PUB"
  dotnet publish "$ROOT/helper/CefHelper.csproj" -c Release -r "$RID" --self-contained false -o "$PUB" -nologo -v q
  rm -f "$PUB"/*.pdb
  # Chromium needs an 8 MiB main-thread stack (renderer crashed on real sites with the apphost's 1 MiB).
  [ "$RID" = "win-x64" ] && python3 "$ROOT/tools/set_stack.py" "$PUB/IngameComputer.CefHelper.exe"
  python3 - "$PUB" "$OUT/cefhelper-$RID.zip" <<'EOF'
import os, sys, zipfile
src, dst = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(dst, "w", zipfile.ZIP_DEFLATED) as z:
    for name in sorted(os.listdir(src)):
        info = zipfile.ZipInfo(name)
        info.compress_type = zipfile.ZIP_DEFLATED
        info.external_attr = (0o755 if not name.endswith((".dll", ".json")) else 0o644) << 16
        with open(os.path.join(src, name), "rb") as f:
            z.writestr(info, f.read())
print(dst, ":", ", ".join(sorted(os.listdir(src))))
EOF
done
