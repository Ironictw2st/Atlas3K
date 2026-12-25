#!/usr/bin/env python3
"""
scale_map_hex.py -- Upscale a CAIME `map.hex` project so it can be opened directly
in CAIME at a larger size, bypassing the per-layer importer.

map.hex format (reverse-engineered):
    [ header prefix ]  bytes 0 .. P     version(@4), game, map name, region names, palette ...
    [ width  int32  ]  P   .. P+4       little-endian
    [ height int32  ]  P+4 .. P+8
    [ hex grid      ]  P+8 .. n-4        w*h records, row-major, 16 bytes/record
                                         (one hex; all layers interleaved, region id = first uint16)
    [ CRC32 footer  ]  last 4 bytes      zlib.crc32(file[:-4]), little-endian

Scaling replicates whole 16-byte records with nearest-neighbor (categorical-safe --
scales every layer at once, never averages), patches the dims field, and recomputes
the CRC32. Open the result in CAIME via File > Open.

Usage:
    python scale_map_hex.py [--scale 2.0 1.5] [--in map.hex] [--out-dir .]
"""

import argparse
import struct
import sys
import zlib
from pathlib import Path

import numpy as np

STRIDE = 16          # bytes per hex record
FOOTER = 4           # CRC32
DIMS = 8             # two int32


def locate_dims(mh):
    """Return (P, w, h): P is the offset of the width int32.

    Found robustly (no hardcoded offset) as the unique P where the two int32 at
    P, P+4 are dimensions consistent with the total file length:
        P + DIMS + STRIDE*w*h + FOOTER == len(mh)
    """
    n = len(mh)
    hits = []
    for P in range(0, min(n - DIMS, 1 << 20)):
        w, h = struct.unpack_from('<II', mh, P)
        if 2 <= w <= 8192 and 2 <= h <= 8192 and P + DIMS + STRIDE * w * h + FOOTER == n:
            hits.append((P, w, h))
            if len(hits) > 1:
                break
    if len(hits) != 1:
        raise ValueError(f"expected exactly one dims location, found {hits!r}")
    return hits[0]


def scale_records(grid, w, h, new_w, new_h):
    """Nearest-neighbor upscale the (h, w, STRIDE) record grid to (new_h, new_w, STRIDE)."""
    row = (np.arange(new_h) * h) // new_h
    col = (np.arange(new_w) * w) // new_w
    return grid[row][:, col]


def scale_map(mh, scale):
    P, w, h = locate_dims(mh)
    new_w = round(w * scale)
    if new_w % 2:                      # CAIME requires even map width
        new_w -= 1
    new_h = round(h * scale)

    grid_start = P + DIMS
    grid = np.frombuffer(mh, np.uint8, STRIDE * w * h, grid_start).reshape(h, w, STRIDE)
    out = scale_records(grid, w, h, new_w, new_h)

    body = mh[:P] + struct.pack('<II', new_w, new_h) + out.tobytes()
    result = body + struct.pack('<I', zlib.crc32(body) & 0xFFFFFFFF)
    return result, (w, h), (new_w, new_h)


def verify(result, src_wh, dst_wh):
    """Self-check the produced file: dims locate uniquely, CRC valid, length exact."""
    P, w, h = locate_dims(result)                       # raises if not unique/consistent
    assert (w, h) == dst_wh, f"dims {w}x{h} != expected {dst_wh}"
    body, foot = result[:-FOOTER], struct.unpack('<I', result[-FOOTER:])[0]
    assert (zlib.crc32(body) & 0xFFFFFFFF) == foot, "CRC32 mismatch"
    assert len(result) == P + DIMS + STRIDE * w * h + FOOTER, "length mismatch"


def main():
    ap = argparse.ArgumentParser(
        description="Upscale a CAIME map.hex project (nearest-neighbor, all layers at once).",
        formatter_class=argparse.ArgumentDefaultsHelpFormatter)
    here = Path(__file__).resolve().parent
    ap.add_argument("--scale", type=float, nargs="+", default=[2.0],
                    help="one or more uniform scale factors")
    ap.add_argument("--in", dest="infile", type=Path, default=here / "map.hex",
                    help="source map.hex")
    ap.add_argument("--out-dir", type=Path, default=here,
                    help="parent folder for scaled_map_xN subfolders")
    args = ap.parse_args()

    mh = args.infile.read_bytes()
    P, w, h = locate_dims(mh)
    print(f"Source: {args.infile}")
    print(f"  {len(mh):,} bytes | dims {w} x {h} = {w*h:,} hexes | header {P} B | "
          f"grid {STRIDE}B/hex | +4B CRC32\n")

    for s in args.scale:
        result, (sw, sh), (nw, nh) = scale_map(mh, s)
        verify(result, (sw, sh), (nw, nh))
        out_dir = args.out_dir / f"scaled_map_x{s:g}"
        out_dir.mkdir(parents=True, exist_ok=True)
        (out_dir / "map.hex").write_bytes(result)

        eff = nw / w
        note = "" if abs(eff - s) < 1e-9 else f"  (width forced even -> {eff:.4f}x horiz)"
        print(f"=== {s:g}x -> {nw} x {nh} = {nw*nh:,} hexes{note} ===")
        print(f"    {len(mh):,} -> {len(result):,} bytes   written: {out_dir / 'map.hex'}")
        if nw >= 2048 or nh >= 2048:
            print(f"    !! {nw} or {nh} >= 2048 -- at/above the 3K engine map limit.")
        print(f"    >> Open in CAIME via File > Open (loads at {nw} x {nh}).\n")

    return 0


if __name__ == "__main__":
    sys.exit(main())
