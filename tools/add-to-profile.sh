#!/bin/sh
# Usage: sh tools/add-to-profile.sh <profile folder>
# Puts the Release build of Blame Finder into a test profile before a test run, so every mod test runs with it.
# Other repos' test scripts call this from the sibling blame-finder folder. Does nothing when:
#   - MB_NO_BLAME=1 (only for Blame Finder's own clean runs),
#   - the profile already has a BlameFinder.dll (installed from a release, for example),
#   - the Release build doesn't exist (it says so; build with: dotnet build -c Release src/BlameFinder).
P="$1"
[ -d "$P/BepInEx" ] || { echo "Blame Finder: no BepInEx folder in $P"; exit 0; }
rm -rf "$P/BepInEx/plugins/BlameFinderTest"
[ -n "$MB_NO_BLAME" ] && exit 0
find "$P/BepInEx/plugins" -name BlameFinder.dll 2>/dev/null | grep -q . && exit 0
BF="$(cd "$(dirname "$0")/.." && pwd)/src/BlameFinder/bin/Release/netstandard2.1/BlameFinder.dll"
[ -f "$BF" ] || { echo "Blame Finder: no Release build at $BF, so this run is without it"; exit 0; }
mkdir -p "$P/BepInEx/plugins/BlameFinderTest" && cp "$BF" "$P/BepInEx/plugins/BlameFinderTest/" && echo "Blame Finder added for this run"
