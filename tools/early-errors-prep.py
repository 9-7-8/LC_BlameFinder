"""python -I tools/early-errors-prep.py <profile dir> <Sell Bodies fork zip>
Test run early-errors (QUEUE 5j): installs the Sell Bodies v81 fork into a TEST profile and damages the first data
block of its asset bundle, so Unity refuses the bundle ("Failed to decompress data...") and Sell Bodies logs its own
error, both inside its Awake, before Blame Finder and the smoke test load. Only for MB- test profiles."""
import os, struct, sys, zipfile
prof, zpath = sys.argv[1], sys.argv[2]
assert os.path.basename(prof.rstrip("/\\")).startswith("MB-"), "test profiles (MB-...) only"
dest = os.path.join(prof, "BepInEx", "plugins", "9_7_8-SellBodiesFixed_v81_Fork")
with zipfile.ZipFile(zpath) as z:
    for n in z.namelist():
        if n.endswith("/"): continue
        rel = n[len("BepInEx/plugins/"):] if n.startswith("BepInEx/plugins/") else n
        out = os.path.join(dest, rel); os.makedirs(os.path.dirname(out), exist_ok=True)
        with open(out, "wb") as f: f.write(z.read(n))
bundle = os.path.join(dest, "SellBodies", "sellbodies")
b = bytearray(open(bundle, "rb").read())
assert b[:8] == b"UnityFS\0"
p = 8 + 4
for _ in range(2): p = b.index(0, p) + 1          # unity version, revision (C strings)
size, csize, usize, flags = struct.unpack_from(">qIII", b, p); p += 20
p = (p + 15) // 16 * 16                            # format 7+: aligned to 16
if not flags & 0x80: p += csize                    # block info right after the header
for i in range(p + 8, p + 520): b[i] ^= 0xA5         # garble the start of the first data block
open(bundle, "wb").write(b)
print(f"installed; bundle damaged at {p + 8}..{p + 520} (data starts at {p}, flags {flags:#x})")
