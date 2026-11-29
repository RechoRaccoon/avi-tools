"""Fails when a package file or folder has no .meta (Unity needs one with a stable GUID for every asset)."""
import os
import sys

root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
missing = []
guids = {}
for dirpath, dirnames, filenames in os.walk(root):
    dirnames[:] = [d for d in dirnames if not d.startswith(".") and not d.endswith("~")]
    for name in dirnames + [f for f in filenames if not f.startswith(".") and not f.endswith(".meta")]:
        p = os.path.join(dirpath, name)
        if not os.path.exists(p + ".meta"):
            missing.append(os.path.relpath(p, root))
    for f in filenames:
        if f.endswith(".meta"):
            for line in open(os.path.join(dirpath, f), encoding="utf-8"):
                if line.startswith("guid:"):
                    g = line.split(":", 1)[1].strip()
                    if g in guids:
                        missing.append(f"duplicate guid {g}: {f} and {guids[g]}")
                    guids[g] = f
if missing:
    print("\n".join("Missing .meta: " + m if not m.startswith("duplicate") else m for m in missing))
    sys.exit(1)
print(f"{len(guids)} metas OK")
