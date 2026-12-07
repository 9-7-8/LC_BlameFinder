#!/bin/sh
# Usage: sh tools/test-run.sh <run name> <mods list file> [noef|selftest]
# selftest: the Debug build (with SelfTest.cs) in place of the release DLL, started with --blame-finder-test.
# One automated test run: builds the MB-BlameFinder test profile from the list (latest versions from Thunderstore,
# plus what they depend on), installs release/BlameFinder-<version>.zip the way the mod manager does (unless "noef"),
# runs the Modpack Builder smoke test (main menu, new save, land, die, ship leaves, quit), saves the log, the report
# and the smoke test result to test-logs/<run name>/, then deletes the profile and the download cache (the disk is tight).
# Only ever touches the MB-BlameFinder profile. Never starts while the game is open (the smoke test checks that too).
NAME="$1"; LIST="$(cd "$(dirname "$2")" && pwd)/$(basename "$2")"; MODE="$3"
REPO="$(cd "$(dirname "$0")/.." && pwd)"; C="$REPO/.."
ROOT="$(cygpath -u "$APPDATA")/Thunderstore Mod Manager/DataFolder/LethalCompany/profiles"; P="MB-BlameFinder"; DL="$(cygpath -u "$TEMP")/bf-dl"
running() { tasklist //FI "IMAGENAME eq Lethal Company.exe" //NH | grep -qi "lethal company"; }
if running; then echo "Lethal Company is already running: not starting."; exit 2; fi
# Her settings and saves are shared by every profile: snapshot them now, put them back when this script exits (guard.sh, 2026-12-07).
GUARD="$(dirname "$0")/../../modpack-builder/tools/smoketest/guard.sh"
if [ -f "$GUARD" ]; then . "$GUARD"; guard_begin || exit 4; else echo "WARNING: $GUARD not found, so her settings file is NOT protected"; fi
rm -rf "$ROOT/$P"; mkdir -p "$DL"
python -I "$C/lethal-company/tools/build_profile.py" "$P" "$LIST" "$DL" > "$DL.build.txt" 2>&1; grep -E "^(DONE|FAIL)" "$DL.build.txt"
if [ "$MODE" != "noef" ]; then
  ZIP="$(ls "$REPO"/release/BlameFinder-*.zip | tail -1)"
  (cd "$C/modpack-builder/tools/smoketest" && python -I -c "
import sys; sys.path.insert(0,'.'); import lan
lan.install_zip(sys.argv[1], sys.argv[2])" "$ROOT/$P" "$ZIP")
fi
EXTRA=""
if [ "$MODE" = "selftest" ]; then
  dotnet build -c Debug "$(cygpath -w "$REPO/src/BlameFinder")" -v q -nologo >/dev/null || { echo "The Debug build failed."; exit 2; }
  cp "$REPO/src/BlameFinder/bin/Debug/netstandard2.1/BlameFinder.dll" "$ROOT/$P/BepInEx/plugins/9_7_8-BlameFinder/BepInEx/plugins/BlameFinder/" 2>/dev/null     || cp "$REPO/src/BlameFinder/bin/Debug/netstandard2.1/BlameFinder.dll" "$(dirname "$(find "$ROOT/$P/BepInEx/plugins/9_7_8-BlameFinder" -name BlameFinder.dll | head -1)")/" || exit 2
  EXTRA="--blame-finder-test"
fi
python -I "$C/modpack-builder/tools/smoketest/swap-forks.py" "$P" >/dev/null
# BF_PREP: a command run with the profile folder as $1 before the game starts (e.g. early-errors-prep.py)
[ -n "$BF_PREP" ] && { sh -c "$BF_PREP" sh "$ROOT/$P" || exit 2; }
MB_MIN_FREE="${MB_MIN_FREE:-4500}" sh "$C/modpack-builder/tools/smoketest/run.sh" "$P" $EXTRA | tail -1
OUT="$REPO/test-logs/$NAME"; mkdir -p "$OUT"
B="$ROOT/$P/BepInEx"
cp "$B/LogOutput.log" "$B/mb-smoke.txt" "$OUT/" 2>/dev/null
cp "$B/BlameFinder-report.txt" "$OUT/" 2>/dev/null
cp "$ROOT/$P/mods.yml" "$OUT/" 2>/dev/null; cp "$DL.build.txt" "$OUT/build.txt"
head -10 "$OUT/mb-smoke.txt" 2>/dev/null
grep -E "^\[(Warning|Info) *:Blame Finder" "$OUT/LogOutput.log" | cut -c1-260
running && { echo "The game is still open: profile left in place."; exit 1; }
rm -rf "$ROOT/$P" "$DL" "$DL.build.txt" "$(cygpath -u "$TEMP")/mp-unzip/9_7_8-BlameFinder"
