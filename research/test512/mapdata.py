#!/usr/bin/env python3
"""Native map_data.esf for the flat test map family (CA's map-data builder stops at 511 regions).

Rebuilt from CA's own 511-region output (tooldatabuilder.modder.x64.dll on test512): every record, value type and
size-field width; validated by diffing against CA's file (compare_mapdata.py). Supports what these maps contain:
land / beach / sea hexes, main town slots, no ports, rivers, fords, impassable borders or areas of interest.

Area key (MASKED_REGIONS_DATA runs, REGION_AREA_DATA links): u16 region | area << REGION_BITS; 9 = CA's layout
(511 regions), 10 = the extended layout a Script-Extender-patched game reads (1023 regions, 63 areas, 0xFFFF none).
Usage: mapdata.py <map.hex> <out map_data.esf> [--bits 10] [--template <CA map_data.esf for the record-name table>]
"""
import argparse, json, struct, sys
from collections import deque
from pathlib import Path
import numpy as np
HERE = Path(__file__).parent
sys.path[:0] = [str(HERE), str(HERE.parent), str(HERE.parent / "guandu")]
import hexmap
from esf import Esf, Rec, Val, Arr
from rebuild_hex import unpack
from hexgrid import DIRS

FORCE5 = {"MAP_DATA", "theatres", "CAMPAIGN_THEATRE", "HEX_MAP_DATA"}   # size fields CA always writes 5 bytes wide
NAMES = ["MAP_DATA", "MAP_FILE_DATA_VERSION", "MAP_FILE_VALIDATION", "THEATRES_AND_REGIONS_FOR_UI", "THEATRE",
         "REGION_KEYS", "theatres", "CAMPAIGN_THEATRE", "HEX_MAP_DATA", "REGIONS_DATA", "MASKED_REGIONS_DATA",
         "REGIONS_BLOCK", "REGION_DATA", "REGION_INDEX", "CONNECTIVITY_DIRECT_TRAVERSABLE_SAME",
         "CONNECTIVITY_DIRECT_NONTRAVERSABLE_SAME", "CONNECTIVITY_DIRECT_TRAVERSABLE_OTHER",
         "CONNECTIVITY_DIRECT_NONTRAVERSABLE_OTHER", "CONNECTIVITY_LAND_INDIRECT_VIA_FORD", "REGION_AREAS",
         "REGION_AREA_DATA", "SETTLEMENT_INFO", "LOGICAL_POSITION_BIT_ARRAY", "PRIMARY_SLOT_AREA_BLOCK",
         "PORT_SLOT_AREA_BLOCK"]


# ---------------- value encoders (CA's optimised types) ----------------
def u16(v): return Val(0x07, struct.pack("<H", v))
def u8(v): return Val(0x06, bytes([v]))
def u64(v): return Val(0x09, struct.pack("<Q", v))
def vec(x, y): return Val(0x0c, struct.pack("<ff", x, y))
def asc(i): return Val(0x0f, struct.pack("<I", i))
def boolv(b): return Val(0x12 if b else 0x13, b"")
def i32z(): return Val(0x19, b"")
def u32o(v):
    if v == 0: return Val(0x14, b"")
    if v == 1: return Val(0x15, b"")
    if v < 0x100: return Val(0x16, bytes([v]))
    if v < 0x10000: return Val(0x17, struct.pack("<H", v))
    if v < 0x1000000: return Val(0x18, bytes([v >> 16 & 255, v >> 8 & 255, v & 255]))
    return Val(0x08, struct.pack("<I", v))
def arr16(vals): return Arr(0x47, struct.pack("<%dH" % len(vals), *vals))
def arr32s(vals): return Arr(0x4f, struct.pack("<%dI" % len(vals), *vals))


def rec(name, version, children=None, groups=None):
    nested = groups is not None
    r = Rec(name, version, 0x80 | (0x40 if nested else 0) | version << 1, nested, groups if nested else [children])
    return r


def fix_widths(r):
    """Minimal uleb widths everywhere except CA's 5-byte records (sizes, counts and groups; HEX_MAP_DATA's array)."""
    w = 5 if r.name in FORCE5 else 0
    r.widths = (w, w, [w] * len(r.groups))
    for g in r.groups:
        for c in g:
            if isinstance(c, Rec): fix_widths(c)
            elif isinstance(c, Arr): c.width = 5 if r.name == "HEX_MAP_DATA" else 0


# ---------------- map analysis ----------------
class Map:
    def __init__(self, path):
        m = hexmap.load(str(path)); self.m = m
        self.W, self.H = m["w"], m["h"]
        g = np.frombuffer(Path(path).read_bytes(), np.uint8, 16 * self.W * self.H, m["body_off"]).reshape(self.H, self.W, 16)
        self.f = unpack(g)
        self.names = m["lists"]["land_regions"] + m["lists"]["sea_regions"]
        self.nland = len(m["lists"]["land_regions"])
        self.ground_names = m["lists"]["ground_types"] + m["lists"]["water_types"]

    def nbrs(self, c, r):
        for d, (dc, dr) in enumerate(DIRS[c & 1]):
            nc, nr = c + dc, r + dr
            if 0 <= nc < self.W and 0 <= nr < self.H: yield d, nc, nr


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("hex"); ap.add_argument("out"); ap.add_argument("--bits", type=int, default=9)
    ap.add_argument("--playable-index", required=True); ap.add_argument("--maxx", type=float, default=595.1)
    ap.add_argument("--maxy", type=float, default=541.7862)
    ap.add_argument("--colours", required=True, help="layout.json (region colours in map.hex order)")
    a = ap.parse_args()
    data = build(Map(a.hex), a.bits, a.playable_index, a.maxx, a.maxy, json.load(open(a.colours))["regions"])
    Path(a.out).write_bytes(data)
    print(f"map_data.esf {len(data):,} bytes, {a.bits} region bits -> {a.out}")


def build(M, bits, playable_index, maxx, maxy, layout_regions):
    W, H, f = M.W, M.H, M.f
    f32 = np.float32
    hx, hz = f32(maxx) / f32(W - 1), f32(maxy) / f32(H + 0.5)       # CA computes in float32
    region, terr, slot, sprawl, ground = f["region"], f["terr"], f["slot"], f["sprawl"], f["ground"]
    nreg = len(M.names); nland = M.nland
    assert nreg <= (1 << bits) - 1, f"{nreg} regions need more than {bits} region bits"

    # ascii string table: interned in first-use order
    strings = {}
    def S(s):
        if s not in strings: strings[s] = len(strings)
        return strings[s]

    def cx(c): return f32(c) * hx
    def cy(c, r): return f32(r) * hz + f32(c & 1) * (hz / f32(2))
    def bbox_world(cells):
        """CA's: hex index bounds, x +- 2/3 step, y from row_min - 1/2 to row_max + 1 (odd-column offset assumed)"""
        cs = [c for c, r in cells]; rs = [r for c, r in cells]
        return ((f32(min(cs)) * hx - hx * f32(2) / f32(3), f32(min(rs)) * hz - hz / f32(2)),
                (f32(max(cs)) * hx + hx * f32(2) / f32(3), f32(max(rs)) * hz + hz))

    # ---- areas: connected components of (region, class) in row-major first-hex order ----
    sea = terr == 1
    cls = np.where(sea, 4, np.where(terr == 2, 1, 0))          # 0 land, 1 beach, 4 sea
    area_idx = np.full((H, W), -1, np.int32)
    areas = [[] for _ in range(nreg)]                            # per region: list of dicts
    for r0 in range(H):
        for c0 in range(W):
            if area_idx[r0, c0] >= 0: continue
            reg = int(region[r0, c0]); k = len(areas[reg]); cells = []
            q = deque([(c0, r0)]); area_idx[r0, c0] = k
            while q:
                c, r = q.popleft(); cells.append((c, r))
                for _, nc, nr in M.nbrs(c, r):
                    if area_idx[nr, nc] < 0 and region[nr, nc] == reg and cls[nr, nc] == cls[r0, c0]:
                        area_idx[nr, nc] = k; q.append((nc, nr))
            areas[reg].append(dict(type=int(cls[r0, c0]), cells=cells))
    key = (region | (area_idx << bits)).astype(np.int64)
    assert max(len(a) for a in areas) <= (1 << (16 - bits)) - 1

    # ---- hex map data ----
    hexval = np.where(sea, np.where(ground == 17, 1041, 1043), 1033).astype("<u2")
    hexdata = np.zeros((H * W, 3), "<u2"); hexdata[:, 0] = hexval.ravel()

    # ---- UI theatre ----
    S(str(playable_index))
    towns = {}
    for r, c in zip(*np.nonzero(slot == 0)):
        towns.setdefault(int(region[r, c]), []).append((int(c), int(r)))
    lay = {x["key"]: x for x in layout_regions}
    keys_groups = []
    for i in range(nland):
        if i not in towns: continue
        tc, tr = lay[M.names[i]]["town"]
        keys_groups.append([asc(S(M.names[i])), vec(cx(tc), cy(tc, tr))])
    theatre_ui = rec("THEATRES_AND_REGIONS_FOR_UI", 0, groups=[[rec("THEATRE", 0, [asc(0), vec(0, 0), vec(maxx, maxy),
                                                                              rec("REGION_KEYS", 0, groups=keys_groups)])]])
    theatres = rec("theatres", 0, groups=[[rec("CAMPAIGN_THEATRE", 3, [vec(0, 0), vec(maxx, maxy), asc(0),
                                           rec("HEX_MAP_DATA", 5, [u32o(W), u32o(H), Arr(0x46, hexdata.tobytes())])])]])

    # ---- regions ----
    empty = S("")
    blocks = []
    for i in range(nreg):
        name = M.names[i]; is_sea = i >= nland
        cells = [cell for a in areas[i] for cell in a["cells"]]
        (x0, y0), (x1, y1) = bbox_world(cells)
        cs = [c for c, r in cells]; rs = [r for c, r in cells]
        # connectivity: neighbour region -> edge count, discovery order (row-major hexes, directions 0..5)
        same, other = {}, {}
        for r in range(min(rs), max(rs) + 1):
            row = np.nonzero(region[r] == i)[0]
            for c in row:
                for _, nc, nr in M.nbrs(int(c), r):
                    j = int(region[nr, nc])
                    if j == i: continue
                    d = same if (j >= nland) == is_sea else other
                    d.setdefault(j, set()).add((int(c), r))          # border hexes of this region touching j
        conn = lambda d: [[u16(j), u16(len(n))] for j, n in d.items()]
        area_recs = []
        for k, ar in enumerate(areas[i]):
            acs = ar["cells"]; (ax0, ay0), (ax1, ay1) = bbox_world(acs)
            ac = [c for c, r in acs]; arr_ = [r for c, r in acs]
            links = []
            for c, r in sorted(acs, key=lambda t: (t[1], t[0])):
                for _, nc, nr in M.nbrs(c, r):
                    kk = int(key[nr, nc])
                    if kk != key[r, c] and kk not in links: links.append(kk)
            mx, my = (ax0 + ax1) / 2, (ay0 + ay1) / 2
            cc = min(acs, key=lambda t: ((cx(t[0]) - mx) ** 2 + (cy(*t) - my) ** 2, t[1], t[0]))
            area_recs.append([rec("REGION_AREA_DATA", 2, [u8(ar["type"]), vec(ax0, ay0), vec(ax1, ay1), u16(1 if ar["type"] == 4 else 0),
                                                          u16(min(ac)), u16(min(arr_)), u16(max(ac)), u16(max(arr_)),
                                                          arr16(links), arr16([]), u16(cc[0]), u16(cc[1]), u32o(len(acs))])])
        ch = [rec("REGION_INDEX", 0, [u16(i)]), asc(S(name)), u8(int(is_sea)), vec(x0, y0), vec(x1, y1),
              u16(min(cs)), u16(min(rs)), u16(max(cs)), u16(max(rs)), u32o(len(cells)),
              rec("CONNECTIVITY_DIRECT_TRAVERSABLE_SAME", 0, groups=conn(same)),
              rec("CONNECTIVITY_DIRECT_NONTRAVERSABLE_SAME", 0, groups=[]),
              rec("CONNECTIVITY_DIRECT_TRAVERSABLE_OTHER", 0, groups=conn(other)),
              rec("CONNECTIVITY_DIRECT_NONTRAVERSABLE_OTHER", 0, groups=[]),
              rec("CONNECTIVITY_LAND_INDIRECT_VIA_FORD", 0, groups=[]),
              rec("REGION_AREAS", 0, groups=area_recs), boolv(i in towns)]
        if i in towns:
            tc, tr = lay[name]["town"]
            sp = [(int(c), int(r)) for r, c in zip(*np.nonzero((sprawl == 1) & (region == i)))]
            bx0, by0 = min(c for c, r in sp), min(r for c, r in sp); bx1, by1 = max(c for c, r in sp), max(r for c, r in sp)
            bw, bh = bx1 - bx0 + 1, by1 - by0 + 1
            bitsarr = np.zeros(bw * bh, np.uint8)
            for c, r in sp: bitsarr[(r - by0) * bw + (c - bx0)] = 1
            bytes_ = np.packbits(bitsarr, bitorder="little").tobytes()
            slots = sorted(towns[i])
            ch.append(rec("SETTLEMENT_INFO", 1, [rec("LOGICAL_POSITION_BIT_ARRAY", 0, [u16(bx0), u16(by0), u16(bx1), u16(by1), u32o(bw), Arr(0x46, bytes_)]),
                                                 u16(tc), u16(tr), u16(tc), u16(tr),
                                                 rec("PRIMARY_SLOT_AREA_BLOCK", 0, groups=[[u16(c), u16(r)] for c, r in slots]),
                                                 u16(0xFFFF), u16(0xFFFF), rec("PORT_SLOT_AREA_BLOCK", 0, groups=[])]))
        ch += [i32z(), u16(0xFFFF), u16(0), u16(0)]
        blocks.append([rec("REGION_DATA", 1, ch)])

    # ---- masked regions: run-length of area keys, row-major from the south ----
    flat = key.ravel(); runs = []
    start = 0
    for p in range(1, len(flat) + 1):
        if p == len(flat) or flat[p] != flat[start] or p - start == 0xFFFF:
            runs += [int(flat[start]), p - start]; start = p
    masked = rec("MASKED_REGIONS_DATA", 0, groups=[[asc(empty), arr16([]), vec(0, 0), vec(maxx, maxy),
                                                     rec("REGIONS_BLOCK", 0, groups=blocks), arr16(runs)]])
    lists = M.m["lists"]
    str_arrays = [arr32s([S(s) for s in lists["climates"]]), arr32s([S(s) for s in M.ground_names]),
                  arr32s([S(s) for s in lists["attrition"]])]
    col = b"".join(bytes([int(x["colour"][0:2], 16), int(x["colour"][2:4], 16), int(x["colour"][4:6], 16), 255])
                   for x in sorted(layout_regions, key=lambda x: M.names.index(x["key"])))
    regions_data = rec("REGIONS_DATA", 0, [masked] + str_arrays + [Arr(0x48, col), arr32s([S(s) for s in lists["areas_of_interest"]])])
    root = rec("MAP_DATA", 2, [rec("MAP_FILE_DATA_VERSION", 0, [u16(2)]), rec("MAP_FILE_VALIDATION", 0, [u64(M.m["hdr"][2])]),
                               theatre_ui, theatres, regions_data])
    root.tbyte = 0x80                                    # the root always has a long header (version in its own byte)
    fix_widths(root)

    e = Esf.__new__(Esf)
    e.magic = b"\xca\xab\x00\x00"; e.h4 = struct.pack("<II", 0, M.m["hdr"][2]); e.names = NAMES; e.utf16 = []
    e.ascii = [(s, i) for s, i in strings.items()]; e.trailer = b""; e.root = root
    return e.to_bytes()


if __name__ == "__main__":
    main()
