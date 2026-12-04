"""python -I tools/check_private.py <file or folder>...
Looks inside files (including binary ones) for things that shouldn't be public: names, temporary folders and session IDs.
Names are checked by the pre-commit search too. First it tests itself, so a broken search can't look like a clean result.
Prints each problem, and exits 1 if there are any."""
import os, re, sys

NAMES = [bytes(x[::-1], "ascii") for x in ("ebasi", "aroxi", "kcirreh")]   # spelled backwards, so this file passes its own check
BAD = [re.compile(re.escape(n), re.I) for n in NAMES] + [
    # %USERPROFILE%\AppData is the same for everyone, so only that exact form is allowed
    re.compile(rb"(?<!%USERPROFILE%\\)AppData[\\/]+(Local|Roaming|LocalLow)", re.I),
    re.compile(rb"[\\/]Temp[\\/]", re.I),
    re.compile(rb"scratch" + rb"pad", re.I),
    re.compile(rb"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", re.I),
]


def find(data):
    out = []
    # Windows text can also be stored with a zero after each letter
    for d in (data, data[::2], data[1::2]):
        for r in BAD:
            out += [(r.pattern.decode("ascii", "replace"), m.start(), re.sub(rb"[^\x20-\x7e]", b".", d[max(0, m.start() - 30):m.end() + 30]).decode()) for m in list(r.finditer(d))[:2]]
    return out


def main():
    sample = b"\x00\x01C:\\Users\\xxxxx\\AppData\\Local\\Temp\\a\\" + NAMES[0] + b"\x00"
    assert len({p for p, _, _ in find(sample)}) >= 3 and find(NAMES[1].decode().encode("utf-16-le")) and not find(b"C:\\Users\\xxxxx\\Claude\\lethal-company\\unity-assets"), "the search itself is broken"
    allowed, real = b"%USERPROFILE%\\AppData\\LocalLow\\Game", [b"C:\\Users\\xxxxx\\AppData\\LocalLow\\Game", b"USERPROFILE\\AppData\\LocalLow", b"\\AppData\\Roaming\\x"]
    assert not find(allowed) and all(find(x) for x in real), "the AppData search is broken"
    paths = []
    for a in sys.argv[1:]:
        if os.path.isdir(a): paths += [os.path.join(d, n) for d, _, ns in os.walk(a) for n in ns]
        else: paths.append(a)
    assert paths, "nothing to check"
    bad = 0
    for p in paths:
        for pattern, at, text in find(open(p, "rb").read()):
            bad += 1
            print(f"{p}: {text!r}")
    print(f"check_private: {len(paths)} files, {bad} problems")
    sys.exit(1 if bad else 0)


main()
