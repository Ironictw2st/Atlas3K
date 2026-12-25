"""Test map for the 512-region limit (2026-10-10): a flat land block in a sea ring, N_LAND + N_SEA regions.

map_data.esf packs an area index as u16 = region | area << 9, so 512 region slots (land + sea). This map sits at
the cap: 448 + 63 = 511, the most CA's map-data builder accepts (512 = out-of-memory loop) and keeps vanilla's hex grid / world size, so it can be regenerated with up to 1024 regions
(~600 hexes each) once the limit is patched: TEST512_LAND / TEST512_SEA env vars override the counts.
"""
import os
from pathlib import Path

N_LAND = int(os.environ.get("TEST512_LAND", 448))
N_SEA = int(os.environ.get("TEST512_SEA", 63))     # 511 total: CA's map-data builder fails (OOM loop) at 512
# AI factions by province index (7 provinces per row of the 448-region layout; Cao Cao, the player, has province 0)
AI_FACTIONS = {2: "yuan_shu", 6: "tao_qian", 38: "liu_biao", 56: "ma_teng", 62: "sun_jian", 87: "liu_bei", 105: "gongsun_zan", 111: "yuan_shao"}
ENCLAVES = int(os.environ.get("TEST512_ENCLAVES", 0))   # regions given 3 detached pieces each (extra areas)
PACK = os.environ.get("TEST512_PACK", "test512.pack")   # output pack name
PROVINCE_SIZE = 4                       # land regions per province (first one in the chunk is the capital)

MAP = "3k_test512_map"
CAMPAIGN = "3k_main_campaign_map"       # the standalone pack repoints the vanilla grand campaign at MAP
PREFIX = "test512"                      # region / province key prefix

# vanilla 3k_dlc07_main_map grid, rasters and world (the flat project is a copy of its kit project)
W, H = 892, 702
SEA_RING = 40                           # hexes of sea between the map edge and the land block
FRAME = 2                               # impassable frame (CA's map-data builder needs it)

GAME = Path(os.environ.get("TK_GAME_DIR", r"C:/Program Files (x86)/Steam/steamapps/common/Total War THREE KINGDOMS"))
AK = GAME / "assembly_kit"              # vanilla kit (Guandu lives here too); the 190E kit is not touched
VAN_MAP = "3k_dlc07_main_map"
VAN_HEX = AK / "raw_data/EmpireDesignData/campaign_maps" / VAN_MAP / "map.hex"
VAN_PROJECT = AK / "raw_data/terrain/campaigns" / VAN_MAP

HERE = Path(__file__).parent
OUT = HERE / "out"
# game files the scripts read but do not ship (extract them from your own install, see README.md)
VANILLA_MAPFILES = Path(os.environ.get("TEST512_VANILLA_MAPFILES", HERE / "vanilla_mapfiles"))   # holds campaign_maps/3k_dlc07_main_map/
VICTORY_OBJECTIVES = Path(os.environ.get("TEST512_VICTORY_OBJECTIVES", HERE / "tmpl" / "victory_objectives.txt"))

# map.hex values (indices into vanilla's lists; ground = ground_types + water_types)
GROUND_PLAINS, GROUND_SEA_COAST, GROUND_SEA_OCEAN = 9, 17, 19
CLIMATE_TEMPERATE = 4

# terrain rasters (u16 heights as in vanilla's project: coastal plains ~16-17k, sea level ~14.2k)
LAND_HEIGHT, SEABED_HEIGHT, SEA_MAP = 17000, 3084, 9594
BLEND_LAND, BLEND_SEA = 4, 0
TILE_LAND, TILE_SEA, TILE_COAST = 0x96aa64, 0x3971b7, 0xffff00     # generic / generic_sea / sea_coast


def land_key(i): return f"{PREFIX}_land_{i:04d}"
def sea_key(i): return f"{PREFIX}_sea_{i:04d}"
def province_key(i): return f"{PREFIX}_province_{i:04d}"
