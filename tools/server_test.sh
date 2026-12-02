#!/usr/bin/env bash
# Boot a real Vintage Story dedicated server with the mod, run the mod's self-test, collect results.
#
# Usage: tools/server_test.sh <game_dir> <mod_zip> <modid> <results_dir> [<extra Mod DB ids, comma separated>] [<game version>]
#
# Vintage Doctor (Comp-any/Vintage-Doctor, latest release) is installed alongside, as on every server test.
# Fails if: the mod isn't loaded, an error/exception in the logs mentions the mod, the server crashes,
# the self-test reports any FAIL or never finishes, or Vintage Doctor reports a problem (✖) with the mod.
# Needs GH_TOKEN for the doctor download.
set -uo pipefail

GAME="$1"; ZIP="$2"; MODID="$3"; RESULTS="$4"; EXTRA="${5:-}"; GV="${6:-}"
DATA="$(mktemp -d)/data"
mkdir -p "$DATA/Mods" "$DATA/ModConfig" "$RESULTS"
cp "$ZIP" "$DATA/Mods/"

# Turn the self-test on (this file only exists in CI).
echo '{ "SelfTestOnStart": true }' > "$DATA/ModConfig/$MODID.json"

# Vintage Doctor, the debug mod used on every server test.
DOCTOR_TAG=$(gh api repos/Comp-any/Vintage-Doctor/releases/latest --jq .tag_name)
gh release download "$DOCTOR_TAG" -R Comp-any/Vintage-Doctor -p 'vintagedoctor_*.zip' -D "$DATA/Mods/"
echo "Vintage Doctor $DOCTOR_TAG" > "$RESULTS/doctor-version.txt"
cat "$RESULTS/doctor-version.txt"

MOD_NAME=$(unzip -p "$ZIP" modinfo.json | jq -r .name)
MOD_VER=$(unzip -p "$ZIP" modinfo.json | jq -r .version)

# Optional: other Mod DB mods to load alongside.
if [ -n "$EXTRA" ]; then
  echo "Fetching extra mods: $EXTRA"
  curl -fsSL "https://mods.vintagestory.at/api/v2/mods/install-information?ids=${EXTRA}&gv=${GV}" -o "$RESULTS/extra-mods.json" \
    && jq -r '.. | strings | select(test("^https?://.*\\.zip($|\\?)"))' "$RESULTS/extra-mods.json" | sort -u | while read -r url; do
         echo "  $url"; curl -fsSL "$url" -o "$DATA/Mods/$(basename "${url%%\?*}")" || echo "::warning::could not download $url"
       done \
    || echo "::warning::could not resolve extra mods '$EXTRA'"
fi
ls -1 "$DATA/Mods" > "$RESULTS/mods-loaded.txt"

echo "Starting server (data: $DATA)"
sleep infinity | dotnet "$GAME/VintagestoryServer.dll" --dataPath "$DATA" > "$DATA/stdout.log" 2>&1 &
PID=$!
REPORT="$DATA/ModData/$MODID/selftest.txt"
CHECKUP="$DATA/ModData/vintagedoctor/startup-checkup.txt"
MAINLOG="$DATA/Logs/server-main.log"

# Wait (max 10 min) for both the self-test and the doctor's start-up check-up, or for the server to die.
export REPORT MAINLOG PID
timeout 600 bash -c 'until { [ -f "$REPORT" ] && grep -q "^DONE" "$REPORT" && grep -q "\[vintagedoctor\] Check-up after start-up" "$MAINLOG" 2>/dev/null; } || ! kill -0 "$PID" 2>/dev/null; do sleep 2; done' \
  || echo "Timed out waiting for the self-test / doctor check-up"
kill -0 "$PID" 2>/dev/null || echo "Server process exited early"
sleep 2   # let the doctor finish writing its file

kill -INT "$PID" 2>/dev/null
for i in $(seq 1 20); do kill -0 "$PID" 2>/dev/null || break; sleep 1; done
kill -9 "$PID" 2>/dev/null || true
pkill -f "sleep infinity" 2>/dev/null || true

# ---------- collect ----------
LOGS=$(ls "$DATA"/Logs/*.log "$DATA/stdout.log" 2>/dev/null)
grep -ih "$MODID\|selftest" $LOGS | sort -u > "$RESULTS/log-mod-lines.txt" || true
grep -ihE "\[(error|fatal)\]|exception" $LOGS | sort -u | head -n 300 > "$RESULTS/log-errors.txt" || true
tail -n 150 "$DATA/stdout.log" > "$RESULTS/stdout-tail.txt" 2>/dev/null || true
cp "$DATA"/Logs/crash*.txt "$RESULTS/" 2>/dev/null || true
cp "$MAINLOG" "$RESULTS/server-main.log" 2>/dev/null || true
[ -f "$REPORT" ] && cp "$REPORT" "$RESULTS/selftest.txt"
[ -f "$CHECKUP" ] && cp "$CHECKUP" "$RESULTS/startup-checkup.txt"
cp "$DATA/ModData/vintagedoctor/last-report-server.txt" "$RESULTS/" 2>/dev/null || true

FAIL=0
fail() { echo "::error::$1"; echo "FAIL: $1" >> "$RESULTS/summary.txt"; FAIL=1; }

if ! grep -qi "$MODID" $LOGS; then fail "Mod '$MODID' does not appear in the server logs: it was not loaded"; fi
MODERRS=$(grep -ihE "\[(error|fatal)\]|exception" $LOGS | grep -i "$MODID" | sort -u)
[ -n "$MODERRS" ] && { echo "$MODERRS"; fail "Errors in the logs mention $MODID (see log-errors.txt)"; }
ls "$DATA"/Logs/crash*.txt >/dev/null 2>&1 && fail "Server wrote a crash log"
grep -ih "\[warning\]" $LOGS | grep -i "$MODID" | sort -u | while IFS= read -r l; do echo "::warning::$l"; done

if [ ! -f "$REPORT" ]; then
  fail "Self-test report $REPORT was never written"
else
  echo "===== self-test ====="; cat "$REPORT"
  grep -q "^DONE" "$REPORT" || fail "Self-test did not finish"
  if grep -q "^FAIL" "$REPORT"; then
    grep "^FAIL" "$REPORT" | while IFS= read -r l; do echo "::error::self-test $l"; done
    fail "Self-test has failures"
  fi
fi

# ---------- Vintage Doctor ----------
if [ ! -f "$CHECKUP" ]; then
  fail "Vintage Doctor wrote no startup-checkup.txt"
else
  grep -h "\[vintagedoctor\] Check-up after start-up" "$MAINLOG" | tail -n1
  MINE=$(awk -v h="== $MOD_NAME " 'index($0,h)==1{on=1;print;next} /^== /{on=0} on' "$CHECKUP")
  echo "$MINE" > "$RESULTS/doctor-mod.txt"
  # The doctor (v1.7.0) only gives a mod its own section when it has something to say about it,
  # so no section = nothing found. "(not loaded)" or a ✖ naming us anywhere is still a failure.
  echo "===== Vintage Doctor: $MOD_NAME ====="; echo "${MINE:-(no section: the doctor found nothing to report for $MOD_NAME)}"
  grep -F "(not loaded)" "$CHECKUP" | grep -qiF -e "$MODID" -e "$MOD_NAME" && fail "Vintage Doctor says $MOD_NAME was not loaded"
  grep "^✖" "$CHECKUP" | grep -qiF -e "$MODID" -e "$MOD_NAME" && fail "Vintage Doctor reports a problem naming $MOD_NAME"
  echo "$MINE" | grep -q "^✖" && fail "Vintage Doctor found a problem with $MOD_NAME (see doctor-mod.txt)"
  GAMESEC=$(awk '/^== The game/{on=1;next} /^== /{on=0} on' "$CHECKUP")
  echo "$GAMESEC" | grep "^✖" | grep -qiF -e "$MODID" -e "$MOD_NAME" && fail "Vintage Doctor's game section has a problem naming $MOD_NAME"
  echo "$MINE" | grep "^⚠" | while IFS= read -r l; do echo "::warning::Vintage Doctor: $l"; done
fi

[ $FAIL -eq 0 ] && echo "PASS: server loaded the mod, the self-test passed and Vintage Doctor found no problem" >> "$RESULTS/summary.txt"
cat "$RESULTS/summary.txt"
exit $FAIL
