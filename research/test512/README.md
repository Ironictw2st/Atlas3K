# test512: region-limit test maps for Total War: THREE KINGDOMS

These scripts generate flat test campaign maps with any number of land and sea regions. They were used to find where 3K's region limit comes from and to break it: 511 regions with CA's tools, then 520 and 960 regions with a 10-bit area-key layout plus a Script Extender patch. The findings are in [docs/REGION_LIMIT_511_NOTES.md](../../docs/REGION_LIMIT_511_NOTES.md); how to pick the work up is in [docs/REGION_LIMIT_HANDOFF.md](../../docs/REGION_LIMIT_HANDOFF.md).

These are research scripts from a working setup, not a polished tool. Expect to adapt them.

## What's here

| File | Purpose |
|---|---|
| `config.py` | Region counts and paths. Env overrides: `TEST512_LAND`, `TEST512_SEA`, `TEST512_ENCLAVES`, `TEST512_PACK`, `TK_GAME_DIR` |
| `gen_hex.py` | Generates `map.hex`: the hex grid, regions, provinces and sea wedges |
| `gen_terrain.py` | Flat terrain project, copied from vanilla dlc07 with 0 layers |
| `gen_extras.py` | Extra map images (DDS) |
| `kit_db.py` | Assembly-kit DB rows for the test map (backs up the kit first) |
| `pack_db.py` | DB/text tables for the mod pack, built from templates (see below) |
| `mapdata.py`, `esf.py` | Native `map_data.esf` writer and ESF reader/writer (9- or 10-bit area keys) |
| `compare_mapdata.py` | Compares our `map_data.esf` with CA's builder output |
| `build.sh` | Full pipeline. Stages: `gen install caime native pack startpos` |
| `probe.sh <land> <sea>` | Quick test of whether CA's map-data builder accepts a region count |
| `pack.sh` | Stages the map + DB into `data/<TEST512_PACK>` |
| `pack10.sh` | Makes the 10-bit variant pack (area keys re-encoded as `region \| area << 10`) |
| `startpos.sh`, `sp_build.py` | Startpos through RPFM's server (fine up to 511 regions) |
| `startpos_direct.sh` | Startpos by launching the game directly. Needed for more than 511 regions; inject the SE early |
| `lib/` | Shared helpers: hex grid maths, `map.hex` read/write and scaling, the RPFM MCP client, 16-bit TIFF writer, hex-to-pixel maths, DDS writer |
| `patch_builder_10bit.py` | Patches your own copy of CA's map-data builder DLL for 10-bit area keys |

## Requirements

- Total War: THREE KINGDOMS with the **Assembly Kit**. Builds write into its `working_data` and `raw_data`, so **back the kit up first.**
- Windows, with Git Bash (the `.sh` scripts use `cygpath` and `powershell.exe`) and Python 3 with `numpy`, `scipy` and `Pillow`.
- [RPFM](https://github.com/Frodo45127/rpfm) (`rpfm_cli`, plus `rpfm_server` for `startpos.sh`).
- **CAIME** (Campaign Map Toolkit), for validate, map-data, pathfinding, trade routes, lookup and borders.
- **Atlas3K CLI** (this repo: `dotnet build Atlas3K.slnx -c Release`), for the native terrain steps, `map-data-reencode` and `hlp-spd`.
- For more than 511 regions: a Script Extender build with `map_region_bits = 10`. See the notes in `docs/`.

## Environment variables

| Variable | Used by | Meaning |
|---|---|---|
| `TK_GAME_DIR` | all | Game folder (default: the standard Steam path) |
| `RPFM_CLI` | pack, pack10, startpos | Path to `rpfm_cli.exe` (default: on PATH) |
| `RPFM_SERVER` | startpos.sh | Path to `rpfm_server.exe` |
| `CAIME_BIN` | build, probe | CAIME `bin` folder (Windows path) |
| `CAIME_MAPDATABUILDER` | build (`MAPDATA_SHADOW`) | Path to CAIME's `MapDataBuilder.x64.exe` |
| `CAIME_SRC` | build (borders) | CAIME source tree, used for the borders export |
| `CAIME_RESTORE_KIT` | build | The kit CAIME is pointed back at after the build (default: the vanilla kit) |
| `ATLAS3K_CLI` | build, pack10 | Path to `Atlas3K.Cli.exe` |
| `TEST512_BACKUP_DIR` | kit_db.py | Where kit backups go (default: `./backups`) |
| `TEST512_VANILLA_MAPFILES` | gen_extras.py | Folder holding `campaign_maps/3k_dlc07_main_map/` from the game (default: `./vanilla_mapfiles`) |
| `TEST512_VICTORY_OBJECTIVES` | pack_db.py | A `db/victory_objectives.txt` from a campaign pack (default: `./tmpl/victory_objectives.txt`) |

## Game files you supply (not included)

- `vanilla_mapfiles/campaign_maps/3k_dlc07_main_map/`: extract `campaign_maps/3k_dlc07_main_map/*` from the game's data packs with RPFM. `gen_extras.py` paints the test map onto vanilla's overlay, minimap and lookup images and copies the rest.
- `tmpl/victory_objectives.txt`: extract `db/victory_objectives.txt` from a vanilla campaign pack. The startpos builder needs it, and it holds no faction or region keys.
- The 10-bit map-data builder: run `python patch_builder_10bit.py <copy of tooldatabuilder.modder.x64.dll>` on a **copy** of the DLL in a shadow kit. It checks the size and every original byte, then changes 29 bytes.

## Templates (not included)

`pack_db.py` builds the pack's tables from template rows in `tmpl/db/` (TSV) and `tmpl_bin/db/` (binary tables). These are game/mod data, so they aren't shipped. Extract the tables listed in [TEMPLATE_TABLES.txt](TEMPLATE_TABLES.txt) from your own 3K data with RPFM, keeping the same folder layout. Any campaign pack that has those tables will do, since only the headers and a template row are used.

## Typical runs

```bash
# 511 regions (the CA builder's maximum), full build
TEST512_LAND=448 TEST512_SEA=63 bash build.sh

# 10-bit variant of that map, for an SE with map_region_bits = 10
bash pack10.sh

# 960 regions with 6 enclave regions; needs the patched/shadow map-data builder and the SE
TEST512_LAND=864 TEST512_SEA=96 TEST512_ENCLAVES=6 TEST512_PACK=test1k_10bit.pack \
  MAPDATA_SHADOW=<shadow kit> REGION_BITS=10 bash build.sh gen install caime native pack
bash startpos_direct.sh    # with the SE injected early
```

Run the test pack **on its own with vanilla**. It repoints `3k_main_campaign_map` at the test map. Never enable the 9-bit and 10-bit packs together.

## Not included

- Other generated outputs (the 10-bit and >511 packs, decoded startposes, intermediate files): rebuild them with the scripts.
- CA game files, extracted game data, CAIME, and any patched copy of CA's tools. `patch_builder_10bit.py` patches your own copy instead.
- A prebuilt test pack: build it with `build.sh`.
