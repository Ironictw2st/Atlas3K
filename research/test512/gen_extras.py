#!/usr/bin/env python3
"""Per-map files for campaign_maps/<MAP>/ -> out/stage/campaign_maps/<MAP>/ (Guandu's build_map_extras pattern).

 painted images (3k_overlay_map.dds, three_kingdoms_china_map.png, 3k_main_minimap.png, campaign_map_multiplayer.png,
 campaign_map_records.png, custom_battle_map.png): vanilla's sizes; every pixel takes vanilla's median land or sea
 colour of that image (masks from both map.hex files), so the flat map reads like vanilla's paper map
 built files from the kit working_data: map_data / pathfinding / trade routes / hlp / spd / camera heightmap /
 borders / tree list; lookups renamed to the names the playable-area row uses (3k_main_lookup.*) and the
 3k_main_campaign_map_lookup.* names; vanilla display textures
"""
import shutil, sys
import numpy as np
from pathlib import Path
from PIL import Image
Image.MAX_IMAGE_PIXELS = None
HERE = Path(__file__).parent
sys.path[:0] = [str(HERE), str(HERE.parent), str(HERE.parent / "guandu")]
import hexmap
from config import *
from rebuild_hex import unpack
from build_map_extras import save_dds_rgba

VAN = HERE.parent / "guandu" / "vanilla_mapfiles" / "campaign_maps" / VAN_MAP
WORK = AK / "working_data" / "campaign_maps" / MAP
DST = OUT / "stage" / "campaign_maps" / MAP


def land_mask(path):
    m = hexmap.load(str(path))
    g = np.frombuffer(Path(path).read_bytes(), np.uint8, 16 * m["w"] * m["h"], m["body_off"]).reshape(m["h"], m["w"], 16)
    return (unpack(g)["terr"] != 1)[::-1]                     # north-up


def at(mask, size):
    w, h = size
    ys = ((np.arange(h) + 0.5) * mask.shape[0] / h).astype(int); xs = ((np.arange(w) + 0.5) * mask.shape[1] / w).astype(int)
    return mask[ys[:, None], xs[None, :]]


def paint(van_img, ours, vanilla):
    a = np.array(van_img); size = van_img.size
    vl = at(vanilla, size); ol = at(ours, size)
    land_c = np.median(a[vl], axis=0); sea_c = np.median(a[~vl], axis=0)
    out = np.where(ol[..., None], land_c, sea_c).astype(np.uint8)
    return Image.fromarray(out, van_img.mode)


def main():
    if DST.exists(): shutil.rmtree(DST)
    DST.mkdir(parents=True)
    ours, vanilla = land_mask(OUT / "map.hex"), land_mask(VAN_HEX)
    for n in ("three_kingdoms_china_map.png", "3k_main_minimap.png", "campaign_map_multiplayer.png", "campaign_map_records.png", "custom_battle_map.png"):
        paint(Image.open(VAN / n), ours, vanilla).save(DST / n)
    save_dds_rgba(paint(Image.open(VAN / "3k_overlay_map.dds").convert("RGBA"), ours, vanilla), DST / "3k_overlay_map.dds")
    kc = f"3k_{PREFIX}_start_pos_lookup"
    for suffix in (".tga", ".dds", "_minimap.tga"):
        for name in ("3k_main_lookup", "3k_main_campaign_map_lookup"):
            shutil.copy2(WORK / f"{kc}{suffix}", DST / f"{name}{suffix}")
    for f in ("map_data.esf", "pathfinding.ppd", "trade_routes.ptd", "hlp_data.esf", "spd_data.esf", "camera_heightmap.png",
              "display/borders/borders.pbd", "display/trees/trees.campaign_tree_list"):
        (DST / f).parent.mkdir(parents=True, exist_ok=True); shutil.copy2(WORK / f, DST / f)
    for f in ("display/area_of_interest_spline.dds", "display/borders/textures/border_diffuse.dds",
              "display/borders/textures/border_dotted_diffuse.dds", "display/borders/textures/border_internal_diffuse.dds"):
        (DST / f).parent.mkdir(parents=True, exist_ok=True); shutil.copy2(VAN / f, DST / f)
    print(f"{sum(1 for _ in DST.rglob('*') if _.is_file())} files -> {DST}")


if __name__ == "__main__":
    main()
