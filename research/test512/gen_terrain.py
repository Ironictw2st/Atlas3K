#!/usr/bin/env python3
"""Flat kit terrain project for the test map, from vanilla's 3k_dlc07_main_map project (same raster sizes / world).

 - .terry: vanilla's with every entity layer dropped (no props, rivers, lakes, VFX); terrain_setup -> MAP
 - height (+ lf_heights): LAND_HEIGHT on land, a short ramp at the coast down to SEABED_HEIGHT under the sea
 - sea_height (+ lf_sea_heights): SEA_MAP everywhere (the seabed the generic_sea tiles use)
 - blend: BLEND_LAND / BLEND_SEA; tree: 19 (vanilla's "no tree" value) everywhere
 - climate_map_g.png (full) / climate_map.png (quarter, [::4, ::4]): temperate (0, 85, 0)
 - tile_map.png: from out/map.hex, 2x2 px per hex: generic land, sea_coast on beach hexes, generic_sea, black filler
Writes out/project/ (installed into the kit by build.sh).
"""
import re, shutil, sys
import numpy as np
from pathlib import Path
from PIL import Image
from scipy import ndimage
Image.MAX_IMAGE_PIXELS = None
HERE = Path(__file__).parent
sys.path[:0] = [str(HERE), str(HERE.parent), str(HERE.parent / "guandu")]
import hexmap
from config import *
from rebuild_hex import unpack
from tiff16 import write_gray16
from tilemap_hex import hex_pixels

FULL, HALF, QUARTER = (W * 8, H * 8 + 4), (W * 4, H * 4 + 2), (W * 2, H * 2 + 1)
WORLD = (595.0999755859375, 541.7861938476562)          # vanilla raster world
TIF_P = {"compression": "tiff_lzw", "tiffinfo": {277: 1, 339: 1, 284: 1}}


def hex_fields():
    m = hexmap.load(str(OUT / "map.hex"))
    g = np.frombuffer((OUT / "map.hex").read_bytes(), np.uint8, 16 * W * H, m["body_off"]).reshape(H, W, 16)
    return unpack(g)


def land_raster(land_hex, size):
    """Land mask on a raster of `size` (north-up): each pixel takes the hex nearest its world position."""
    w, h = size
    x = (np.arange(w) + 0.5) * WORLD[0] / w
    col = np.clip(np.rint(x / 0.668).astype(np.int64), 0, W - 1)
    out = np.zeros((h, w), bool)
    for py in range(h):
        z = (h - py - 0.5) * WORLD[1] / h
        row = np.clip(np.rint((z - (col & 1) * 0.386) / 0.772).astype(np.int64), 0, H - 1)
        out[py] = land_hex[row, col]
    return out


def save_p(path, arr, palette, size):
    im = Image.fromarray(arr.astype(np.uint8), "P"); im.putpalette(palette)
    im.save(path, strip_size=size[0] * 2, **TIF_P)


def main():
    f = hex_fields()
    P = OUT / "project"
    if P.exists(): shutil.rmtree(P)
    P.mkdir(parents=True)
    terry = (VAN_PROJECT / f"{VAN_MAP}.terry").read_text(encoding="utf-8")
    ids = {typ: re.search(rf'type="{typ}" size="[^"]*" id="[0-9a-f]+"/>\s*<pc type="QTU::TerrainMapLayer">\s*<data id="([0-9a-f]+)"', terry).group(1)
           for typ in ("BlendCampaign", "LowFrequencyHeight", "LowFrequencyHeightSea", "CampaignTree")}

    land = land_raster(f["terr"] != 1, FULL)
    d_in = ndimage.distance_transform_edt(land); d_out = ndimage.distance_transform_edt(~land)
    t_in = np.clip(d_in / 8.0, 0, 1); t_out = np.clip(d_out / 40.0, 0, 1)
    s = lambda t: t * t * (3 - 2 * t)
    height = np.where(land, 15000 + (LAND_HEIGHT - 15000) * s(t_in), 13500 - (13500 - SEABED_HEIGHT) * s(t_out))
    height = np.rint(height).astype(np.uint16)
    write_gray16(P / f"{MAP}.height.{ids['LowFrequencyHeight']}.tif", height); write_gray16(P / "lf_heights.tif", height)
    sea = np.full((HALF[1], HALF[0]), SEA_MAP, np.uint16)
    write_gray16(P / f"{MAP}.sea_height.{ids['LowFrequencyHeightSea']}.tif", sea); write_gray16(P / "lf_sea_heights.tif", sea)

    van_blend = Image.open(VAN_PROJECT / f"{VAN_MAP}.blend.{ids['BlendCampaign']}.tif")
    save_p(P / f"{MAP}.blend.{ids['BlendCampaign']}.tif", np.where(land, BLEND_LAND, BLEND_SEA), van_blend.getpalette(), FULL)
    van_tree = Image.open(VAN_PROJECT / f"{VAN_MAP}.tree.{ids['CampaignTree']}.tif")
    save_p(P / f"{MAP}.tree.{ids['CampaignTree']}.tif", np.full((QUARTER[1], QUARTER[0]), 19), van_tree.getpalette(), QUARTER)

    clim = np.zeros((FULL[1], FULL[0], 3), np.uint8); clim[..., 1] = 85
    Image.fromarray(clim).save(P / "climate_map_g.png"); Image.fromarray(clim[::4, ::4]).save(P / "climate_map.png")
    shutil.copy2(VAN_PROJECT / "climate_change.py", P)

    tm = np.zeros((QUARTER[1], QUARTER[0], 4), np.uint8); tm[..., 3] = 255
    code = np.where(f["terr"] == 1, TILE_SEA, np.where(f["terr"] == 2, TILE_COAST, TILE_LAND))
    ys, xs = hex_pixels(W, H)
    for k in range(4):
        tm[ys[..., k], xs[..., k], 0] = code >> 16; tm[ys[..., k], xs[..., k], 1] = (code >> 8) & 255; tm[ys[..., k], xs[..., k], 2] = code & 255
    Image.fromarray(tm, "RGBA").save(P / "tile_map.png")

    # project file: no entity layers
    terry = terry.replace(f"terrain/campaigns/{VAN_MAP}/", f"terrain/campaigns/{MAP}/")
    terry = re.sub(r'(<project version="\d+" id=")[0-9a-f]+"', r'\g<1>1a512e57e512ab1"', terry, count=1)   # not vanilla's project id
    terry, n = re.subn(r"\s*<entity id=\"[0-9a-f]+\".*?</entity>", "", terry, flags=re.S)
    (P / f"{MAP}.terry").write_text(terry, encoding="utf-8", newline="")
    print(f"project -> {P}: dropped {n} layers; land px {land.mean():.1%}; height {height.min()}-{height.max()}; tile map {QUARTER}")


if __name__ == "__main__":
    main()
