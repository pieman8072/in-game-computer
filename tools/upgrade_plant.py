#!/usr/bin/env python3
"""Upgrade test (CI only, branches named ci/upgrade*).

The workflow first runs the PREVIOUS release's browser test on the data folder, so the new version starts on top of
a real engine folder and browser profile left by the old one, like for every player who updates. This script changes
that old test a little before it is built: after it has loaded example.com it leaves a cookie and some site data
there, and waits long enough for Chromium to write them to disk. The new version's test then reports whether they
are still there ("from an earlier run on this data folder, example.com has: ..."), which tells whether logins
survive the engine change.

Usage: python tools/upgrade_plant.py <old checkout>/harness/Program.cs
"""
import sys

path = sys.argv[1]
src = open(path, encoding="utf-8").read()
mark = 'Check("real website loads (example.com)"'
at = src.find(mark)
if at < 0:
    sys.exit(f"upgrade_plant: '{mark}' not found in {path}")
eol = src.find("\n", at) + 1
plant = (
    "            b.ExecuteJavaScript(\"document.cookie='igc_upgrade=1; max-age=31536000; path=/; Secure; SameSite=Lax';"
    "try{localStorage.setItem('igc_upgrade','1')}catch(e){}\");\n"
    "            // Chromium writes cookies to disk every 30 seconds; the test doesn't shut it down cleanly.\n"
    "            System.Threading.Thread.Sleep(35000);\n"
)
open(path, "w", encoding="utf-8").write(src[:eol] + plant + src[eol:])
print("upgrade_plant: added after:", src[at:eol].strip()[:90])
