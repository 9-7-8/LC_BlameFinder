"""python -I tools/package_release.py [--check]
Builds the mod in Release, checks the DLL has no test code, then makes the Thunderstore package
release/BlameFinder-<version>.zip. It never posts or uploads anything. With --check it stops after the build and the checks."""
import glob, json, os, re, struct, subprocess, sys, zipfile

R = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
at = lambda *p: os.path.join(R, *p)
src = at("src", "BlameFinder")
version = re.search(r"<Version>([0-9.]+)</Version>", open(os.path.join(src, "BlameFinder.csproj"), encoding="utf-8").read()).group(1)
plugin = open(os.path.join(src, "Plugin.cs"), encoding="utf-8").read()
assert f'Version = "{version}"' in plugin, "Plugin.cs has another version"
assert re.search(rf"^## {re.escape(version)}$", open(at("release", "CHANGELOG.md"), encoding="utf-8").read(), re.M), "no changelog entry for " + version
# A mod has to do something when it's installed: every on/off setting starts on
bools = re.findall(r'Config\.Bind\("[^"]+", "[^"]+", (true|false),', plugin)
assert bools and all(b == "true" for b in bools), "a setting is off by default: " + str(bools)

manifest = {
    "name": "BlameFinder",
    "version_number": version,
    "website_url": "https://github.com/9-7-8/LC_BlameFinder",
    "description": "Which mod is causing the red errors? Names the most likely mod for every error, finds mods that call methods v81 removed, and writes a report to paste into bug reports. Hides nothing.",
    "dependencies": ["BepInEx-BepInExPack-5.4.2305"],
}
assert len(manifest["description"]) <= 250, len(manifest["description"])

with open(at("release", "icon.png"), "rb") as f:
    assert struct.unpack(">II", f.read(24)[16:24]) == (256, 256), "the icon must be 256x256"

dll = os.path.join(src, "bin", "Release", "netstandard2.1", "BlameFinder.dll")
subprocess.run(["dotnet", "build", "-c", "Release", src, "-v", "q", "-nologo"], check=True)
for s in glob.glob(os.path.join(src, "*.cs")) + [os.path.join(src, "BlameFinder.csproj")]:
    assert os.path.getmtime(dll) >= os.path.getmtime(s), "build again: " + os.path.basename(s) + " is newer than the DLL"

# No test harness in a release build (Thunderstore's rule). Blame Finder has none, and this makes sure it stays that way.
TEST_WORDS = ("Test", "Runner2", "SelfCheck")
ilspy = os.path.join(os.path.expanduser("~"), ".dotnet", "tools", "ilspycmd")
listing = subprocess.run([ilspy, "-l", "c", dll], capture_output=True, text=True, check=True).stdout
classes = [l.split(None, 1)[1] for l in listing.splitlines() if l.startswith("Class ")]
assert "BlameFinderMod.Plugin" in classes, "ilspycmd listed no classes: " + listing
test_code = [c for c in classes if any(w in c for w in TEST_WORDS)]
assert not test_code, "the release DLL has test code: " + ", ".join(test_code)
code = subprocess.run([ilspy, dll], capture_output=True, text=True, encoding="utf-8")
assert code.returncode == 0 and "class Plugin" in code.stdout, "ilspycmd could not decompile the DLL: " + code.stderr[-300:]
found = sorted(set(re.findall(r"--mb-|SmokeTest|--blame-finder-test", code.stdout)))
assert not found, "the release DLL has test code in it: " + ", ".join(found)
print("no test code in the release DLL (" + str(len(classes)) + " classes)")
if "--check" in sys.argv: sys.exit(0)

out = at("release", f"BlameFinder-{version}.zip")
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
    z.writestr("manifest.json", json.dumps(manifest, indent=2))
    for name in ("icon.png", "README.md", "CHANGELOG.md"): z.write(at("release", name), name)
    z.write(at("LICENSE"), "LICENSE")
    z.write(dll, "BepInEx/plugins/BlameFinder/BlameFinder.dll")
print("PACKAGE", out, os.path.getsize(out) // 1024, "KB; description", len(manifest["description"]), "characters")
expected = {"manifest.json", "icon.png", "README.md", "CHANGELOG.md", "LICENSE", "BepInEx/plugins/BlameFinder/BlameFinder.dll"}
with zipfile.ZipFile(out) as z:
    assert set(z.namelist()) == expected, z.namelist()   # nothing from the game or other mods
    for i in z.infolist():
        print("  ", i.filename, i.file_size)
        data = z.read(i).lower()
        for word in (b"is" + b"abe", b"ix" + b"ora", b"herr" + b"ick", b"c:" + b"\\users", b"c:" + b"/users"):
            assert word not in data and word.decode().encode("utf-16-le") not in data, (i.filename, "contains a private name or path")
print("no private names or paths in the package")
