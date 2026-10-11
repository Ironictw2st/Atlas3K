#!/usr/bin/env python3
"""Diff two map_data.esf files record by record (ours vs CA's). Strings are compared by text (string-table order
differs), groups in order and, where they differ only in order, as sets. Usage: compare_mapdata.py <ours> <ca> [N]"""
import struct, sys
from collections import Counter, defaultdict
from pathlib import Path
sys.path.insert(0, str(Path(__file__).parent))
from esf import Esf, Rec, Val, Arr


def norm(c, A):
    if isinstance(c, Val):
        if c.type == 0x0f: return ("s", A[struct.unpack("<I", c.raw)[0]])
        if c.type == 0x0c: return ("v",) + tuple(round(x, 4) for x in struct.unpack("<ff", c.raw))
        try: return ("i", c.int())
        except ValueError: return (c.type, c.raw.hex())
    if isinstance(c, Arr):
        if c.type == 0x4f: return ("S", tuple(A[v] for v in struct.unpack("<%dI" % (len(c.data) // 4), c.data)))
        return ("A", c.type, c.data)
    return ("R", c.name)


def main():
    a, b = Esf(open(sys.argv[1], "rb").read()), Esf(open(sys.argv[2], "rb").read())
    N = int(sys.argv[3]) if len(sys.argv) > 3 else 4
    Aa, Ab = {i: s for s, i in a.ascii}, {i: s for s, i in b.ascii}
    issues = defaultdict(list); exact = Counter(); vtypes = Counter()

    def cmp(x, y, path):
        if x.name != y.name or x.version != y.version or x.nested != y.nested or x.tbyte != y.tbyte:
            issues[path].append(f"header {x.name} v{x.version} {x.tbyte:#x} vs {y.name} v{y.version} {y.tbyte:#x}"); return
        if len(x.groups) != len(y.groups):
            issues[path].append(f"groups {len(x.groups)} vs {len(y.groups)}")
        gx = [[norm(c, Aa) for c in g] for g in x.groups]; gy = [[norm(c, Ab) for c in g] for g in y.groups]
        if [[t for t in g if t[0] != "R"] for g in gx] != [[t for t in g if t[0] != "R"] for g in gy]:
            same_set = sorted(map(str, gx)) == sorted(map(str, gy))
            if same_set: issues[path + " (order only)"].append("groups same set, different order")
            else:
                for i, (p, q) in enumerate(zip(gx, gy)):
                    if p != q:
                        d = [(k, s, t) for k, (s, t) in enumerate(zip(p, q)) if s != t][:3]
                        issues[path].append(f"group {i}: {d if d else (len(p), len(q))}"); break
        for g1, g2 in zip(x.groups, y.groups):
            for c1, c2 in zip(g1, g2):
                if isinstance(c1, Val) and isinstance(c2, Val) and c1.type != c2.type and norm(c1, Aa) == norm(c2, Ab):
                    vtypes[(path, c1.type, c2.type)] += 1
            r1 = [c for c in g1 if isinstance(c, Rec)]; r2 = [c for c in g2 if isinstance(c, Rec)]
            for c1, c2 in zip(r1, r2): cmp(c1, c2, path + "/" + c1.name)
        exact[path] += 1

    cmp(a.root, b.root, a.root.name)
    for p, l in sorted(issues.items()):
        print(f"{p}: {len(l)} mismatches")
        for s in l[:N]: print("    ", str(s)[:400])
    for k, v in vtypes.items(): print("value type differs (same value):", k, v)
    ba, bb = a.to_bytes(), b.to_bytes()
    print(f"sizes ours {len(ba):,} CA {len(bb):,}; records compared {sum(exact.values()):,}; paths with issues {len(issues)}")


if __name__ == "__main__":
    main()
