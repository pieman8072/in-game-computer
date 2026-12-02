#!/usr/bin/env bash
# Fetch the CefGlue C# bindings for CEF (OutSystems/CefGlue, MIT) at a pinned commit and copy them into
# external/cefglue, so the mod, the helper and the browser test compile them in (one DLL, no extra assemblies).
# The pinned commit is generated for CEF 120.1.8: keep CefEnvironment.CefVersion in step when changing it.
#
# Usage: bash tools/fetch_cefglue.sh [<repo_root>]
set -euo pipefail
ROOT="${1:-.}"
COMMIT=4fdf9cee5c2a9c49708abe27a774a585e1c7e388
DEST="$ROOT/external/cefglue"

if [ -f "$DEST/.commit" ] && [ "$(cat "$DEST/.commit")" = "$COMMIT" ]; then
  echo "CefGlue $COMMIT already in $DEST"; exit 0
fi

TMP=$(mktemp -d)
git -C "$TMP" init -q
git -C "$TMP" remote add origin https://github.com/OutSystems/CefGlue
git -C "$TMP" fetch -q --depth 1 origin "$COMMIT"
git -C "$TMP" checkout -q FETCH_HEAD

rm -rf "$DEST"
mkdir -p "$DEST"
cp "$TMP/LICENSE" "$DEST/LICENSE"
# Same files as CefGlue.csproj compiles: everything except Wrapper/ and the disabled cef_string_t.
( cd "$TMP/CefGlue" && find . -name '*.cs' ! -path './Wrapper/*' ! -name '*.disabled.cs' -print0 ) |
while IFS= read -r -d '' f; do
  mkdir -p "$DEST/$(dirname "$f")"
  # Their warnings are not ours to fix: silence them so the mod still builds with -warnaserror.
  { echo '#pragma warning disable'; cat "$TMP/CefGlue/$f"; } > "$DEST/$f"
done
echo "$COMMIT" > "$DEST/.commit"
echo "CefGlue $COMMIT: $(find "$DEST" -name '*.cs' | wc -l) files in $DEST"
rm -rf "$TMP"
