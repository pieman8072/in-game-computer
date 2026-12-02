"""Print the CHANGELOG.md section for one version (the GitHub release notes, and from there the Mod DB changelog).

Usage: python3 tools/release_notes.py <version> [<changelog path>]
Exits 1 if the section is missing or empty.
"""
import re, sys

ver = sys.argv[1].lstrip("v")
path = sys.argv[2] if len(sys.argv) > 2 else "CHANGELOG.md"
text = open(path, encoding="utf-8").read()
m = re.search(rf"^## \[?{re.escape(ver)}\]?[^\n]*\n(.*?)(?=^## |\Z)", text, re.M | re.S)
body = m.group(1).strip() if m else ""
if not body:
    print(f"::error::CHANGELOG.md has no section for {ver}", file=sys.stderr)
    sys.exit(1)
print(body)
