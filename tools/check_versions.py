"""Check that modinfo.json version == csproj <Version> == the top CHANGELOG.md section.

Usage: python3 tools/check_versions.py <repo_root>   (prints the version on success)
"""
import glob, json, os, re, sys

root = sys.argv[1]
mi = json.load(open(os.path.join(root, "modinfo.json"), encoding="utf-8-sig"))["version"]

csproj = glob.glob(os.path.join(root, "*.csproj"))
cp = re.search(r"<Version>([^<]+)</Version>", open(csproj[0], encoding="utf-8").read()) if csproj else None
cp = cp.group(1).strip() if cp else None

cl = re.search(r"^## \[?(?!Unreleased)([^\]\s]+)\]?", open(os.path.join(root, "CHANGELOG.md"), encoding="utf-8").read(), re.M | re.I)
cl = cl.group(1) if cl else None

ok = mi == cp == cl
print(f"modinfo.json={mi}  csproj={cp}  CHANGELOG top={cl}")
if not ok:
    print("::error::Versions differ. Bump modinfo.json, the csproj <Version> and add the CHANGELOG section together.")
    sys.exit(1)
