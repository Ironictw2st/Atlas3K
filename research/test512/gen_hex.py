#!/usr/bin/env python3
"""Generate the test map.hex: a flat plains block inside a sea ring, on vanilla's 892 x 702 grid.

 - land: rows of near-square cells (world units), N_LAND regions; each region gets a main town slot at its cell
   centre (provincial capital: 19 hexes, radius 2; resource region: 7 hexes, radius 1) and sprawl one ring wider
 - sea: the ring around the land, cut into N_SEA wedges by angle around the map centre
 - land hexes touching sea are beach; sea hexes touching land are sea_coast; a 2-hex frame on the map edge
 - no roads, rivers, trade routes, ports or areas of interest
Writes out/map.hex and out/layout.json (regions, provinces, town hexes, colours) for the DB / terrain scripts.
"""
import json, math, random, struct, sys, time, zlib
import numpy as np
from pathlib import Path
HERE = Path(__file__).parent
sys.path[:0] = [str(HERE), str(HERE.parent), str(HERE.parent / "guandu")]
import hexmap
from config import *
from rebuild_hex import pack
from hexgrid import HX, HZ, neighbour_arrays, to_cube


def row_layout(n, x0, x1, z0, z1):
    """n near-square cells over the world rectangle: rows of equal height, cells per row spread evenly."""
    rows = max(1, round(math.sqrt(n * (z1 - z0) / (x1 - x0))))
    per = [n // rows + (1 if i < n % rows else 0) for i in range(rows)]
    cells = []
    for i, k in enumerate(per):
        za, zb = z0 + (z1 - z0) * i / rows, z0 + (z1 - z0) * (i + 1) / rows
        for j in range(k):
            cells.append((x0 + (x1 - x0) * j / k, x0 + (x1 - x0) * (j + 1) / k, za, zb, i))
    return cells


def unique_colours(n, rng, taken):
    out = []
    while len(out) < n:
        c = tuple(rng.randrange(16, 240) for _ in range(3))
        if all(sum(abs(a - b) for a, b in zip(c, o)) > 12 for o in taken): taken.append(c); out.append(c)
    return out


def main():
    assert N_LAND % PROVINCE_SIZE == 0, "N_LAND must be a multiple of PROVINCE_SIZE"
    cols, rows = np.meshgrid(np.arange(W), np.arange(H))
    x = cols * HX; z = rows * HZ + (cols & 1) * (HZ / 2)
    edge_ring = SEA_RING if N_SEA else FRAME           # no sea regions: land everywhere (the frame stays impassable)
    land = (cols >= SEA_RING) & (cols < W - SEA_RING) & (rows >= SEA_RING) & (rows < H - SEA_RING) if N_SEA else np.ones((H, W), bool)
    x0, x1 = edge_ring * HX, (W - edge_ring) * HX
    z0, z1 = edge_ring * HZ, (H - edge_ring) * HZ
    cells = row_layout(N_LAND, x0, x1, z0, z1)

    region = np.full((H, W), -1, np.int32)
    for i, (xa, xb, za, zb, _) in enumerate(cells):
        region[land & (x >= xa) & (x < xb) & (z >= za) & (z < zb)] = i
    # rounding at the block edge: any land hex left unassigned joins the nearest cell centre
    cx = np.array([(c[0] + c[1]) / 2 for c in cells]); cz = np.array([(c[2] + c[3]) / 2 for c in cells])
    for r, c in zip(*np.nonzero(land & (region < 0))):
        region[r, c] = int(np.argmin((cx - x[r, c]) ** 2 + (cz - z[r, c]) ** 2))
    # sea wedges by angle around the map centre
    mx, mz = W * HX / 2, H * HZ / 2
    ang = (np.arctan2(z - mz, x - mx) + 2 * math.pi) % (2 * math.pi)
    if N_SEA:
        wedge = np.minimum((ang / (2 * math.pi) * N_SEA).astype(np.int32), N_SEA - 1)
        region[~land] = N_LAND + wedge[~land]

    nb = neighbour_arrays(H, W)
    near_sea = np.zeros((H, W), bool); near_land = np.zeros((H, W), bool); redge = np.zeros((H, W), np.int32)
    for d, (nr, nc, ok) in enumerate(nb):
        near_sea |= ok & ~land[nr, nc]; near_land |= ok & land[nr, nc]
        redge |= np.where(ok & (region[nr, nc] != region), 1 << d, 0)

    terr = np.where(land, np.where(near_sea, 2, 0), 1)                       # 0 land, 1 sea, 2 beach
    ground = np.where(land, GROUND_PLAINS, np.where(near_land, GROUND_SEA_COAST, GROUND_SEA_OCEAN))
    imp = np.zeros((H, W), np.int32)
    frame = (cols < FRAME) | (cols >= W - FRAME) | (rows < FRAME) | (rows >= H - FRAME)
    imp[frame & land] = 1

    # towns: hex nearest each cell centre, footprint = cube-distance ball
    slot = np.full((H, W), -1, np.int32); sprawl = np.zeros((H, W), np.int32)
    cq, cr_ = cols, -rows - (cols + (cols & 1)) // 2                      # hexgrid.to_cube, vectorised
    regions = []
    for i, cell in enumerate(cells):
        capital = i % PROVINCE_SIZE == 0
        tc = int(round(((cell[0] + cell[1]) / 2) / HX)); tz = (cell[2] + cell[3]) / 2
        tr = int(round((tz - (tc & 1) * HZ / 2) / HZ))
        q0, r0, _ = to_cube(tc, tr)
        dist = np.maximum.reduce([abs(cq - q0), abs(cr_ - r0), abs((cq + cr_) - (q0 + r0))])
        rad = 2 if capital else 1
        foot = (dist <= rad) & (region == i); ring = (dist <= rad + 1) & (region == i)
        assert foot.sum() == (19 if capital else 7), (i, int(foot.sum()))
        slot[foot] = 0; sprawl[ring] = 1
        regions.append(dict(key=land_key(i), sea=False, province=province_key(i // PROVINCE_SIZE), capital=capital,
                            town=[tc, tr], hexes=int((region == i).sum())))
    # enclaves (optional): ENCLAVES regions spread over the map each get 3 detached 7-hex pieces inside the region whose
    # town is nearest due north of theirs -> 3 extra land areas each (area keys >= 2 for the 10-bit layout test)
    for i in np.linspace(N_LAND // 8, N_LAND - N_LAND // 8, ENCLAVES).astype(int) if ENCLAVES else []:
        tc, tr = regions[i]["town"]
        j = int(region[min(H - edge_ring - 1, tr + int(0.8 * (cells[i][3] - cells[i][2]) / HZ)), tc])
        jc, jr = regions[j]["town"]
        for dc, dr in ((-9, 0), (9, 0), (0, 9)):
            q0, r0, _ = to_cube(jc + dc, jr + dr)
            blob = (np.maximum.reduce([abs(cq - q0), abs(cr_ - r0), abs((cq + cr_) - (q0 + r0))]) <= 1)
            assert (region[blob] == j).all() and not sprawl[blob].any() and (terr[blob] == 0).all(), (i, j, dc, dr)
            region[blob] = i
        regions[i]["enclaves_in"] = land_key(j)
    if ENCLAVES:
        redge[:] = 0
        for d, (nr, nc, ok) in enumerate(nb): redge |= np.where(ok & (region[nr, nc] != region), 1 << d, 0)
        for r in regions: r["hexes"] = int((region == int(r["key"].rsplit("_", 1)[1])).sum())
    for j in range(N_SEA):
        regions.append(dict(key=sea_key(j), sea=True, hexes=int((region == N_LAND + j).sum())))
    assert all(r["hexes"] > 0 for r in regions), "empty region"

    f = dict(terr=terr, region=region, imp=imp, slot=slot, sprawl=sprawl, road=np.zeros_like(terr), bridge=np.zeros_like(terr),
             river=np.zeros_like(terr), trade=np.zeros_like(terr), ground=ground, attr=np.full_like(terr, -1),
             climate=np.full_like(terr, CLIMATE_TEMPERATE), aoi=np.full_like(terr, -1), restr=np.zeros_like(terr),
             b9=np.zeros((H, W), np.uint8), redge=redge)
    rec = pack(f)

    # header: vanilla's lists except the region lists; colour tables one unique colour per region
    van = hexmap.load(str(VAN_HEX)); rng = random.Random(PREFIX)
    taken = []
    land_cols = unique_colours(N_LAND, rng, taken); sea_cols = unique_colours(N_SEA, rng, taken)
    for r, c in zip(regions, land_cols + sea_cols): r["colour"] = "%02X%02X%02X" % c
    def s(v): b = v.encode(); return struct.pack("<I", len(b)) + b
    def lst(v): return struct.pack("<I", len(v)) + b"".join(s(e) for e in v)
    def tab(cs): return struct.pack("<I", len(cs)) + b"".join(bytes([*c, 255]) for c in cs)
    lists = dict(van["lists"], land_regions=[r["key"] for r in regions if not r["sea"]], sea_regions=[r["key"] for r in regions if r["sea"]])
    body = struct.pack("<4I", 0, 19, int(time.time()), 0) + s(van["game"]) + s(MAP)
    body += b"".join(lst(lists[k]) for k in hexmap.LIST_NAMES) + tab(land_cols) + tab(sea_cols)
    body += struct.pack("<II", W, H) + rec.tobytes()
    OUT.mkdir(exist_ok=True)
    (OUT / "map.hex").write_bytes(body + struct.pack("<I", zlib.crc32(body) & 0xFFFFFFFF))
    json.dump(dict(map=MAP, w=W, h=H, n_land=N_LAND, n_sea=N_SEA, regions=regions), open(OUT / "layout.json", "w"), indent=0)

    m = hexmap.load(str(OUT / "map.hex"))
    assert (m["w"], m["h"]) == (W, H) and len(m["lists"]["land_regions"]) == N_LAND and len(m["lists"]["sea_regions"]) == N_SEA
    hx = [r["hexes"] for r in regions if not r["sea"]]; hs = [r["hexes"] for r in regions if r["sea"]] or [0]
    print(f"map.hex {W}x{H}: {N_LAND} land (hexes {min(hx)}-{max(hx)}) + {N_SEA} sea (hexes {min(hs)}-{max(hs)}) = "
          f"{N_LAND + N_SEA} regions; {N_LAND // PROVINCE_SIZE} provinces; rows {cells[-1][4] + 1}")


if __name__ == "__main__":
    main()
