# Region limit past 511: handoff

This is for whoever picks up the "more than 511 regions" work in Total War: THREE KINGDOMS (3K). It assumes no access to the original PC, chats or notes. The research write-up is [REGION_LIMIT_511_NOTES.md](REGION_LIMIT_511_NOTES.md). This file covers how to carry the work on.

## 1. Current state

**Proven in the game (flat test maps 10-11 October 2026, the real map 25 December 2026):**

| Map | Regions | Layout | Result |
|---|---|---|---|
| test511 | 448 land + 63 sea | 9-bit (stock) | builds with CA's tools; loads and plays |
| test511_10bit | the same, re-encoded | 10-bit | loads and plays with SE `map_region_bits=10`; the 9-bit and 10-bit runs matched on spawn locations and adjacency |
| test520 | 456 land + 64 sea | 10-bit | loads; the AI ran to turn 5 |
| test520 land-only | 520 land | 10-bit | loads; the AI ran to turn 5 |
| test1k | 864 land + 96 sea, 6 regions with 3 enclaves each | 10-bit | loads; the AI ran to turn 7; save, full restart and reload all worked |
| regions1024 (real map) | the 190E map split into 896 land + 119 sea | 10-bit | 23 turns in two campaigns, sieges, save and load in one session; see [the recipe and results](../research/regions1024/README.md) |

- **How they were tested.** Each test pack repoints the vanilla grand campaign (`3k_main_campaign_map`) at a generated flat map called `3k_test512_map`. It uses vanilla's 892×702 hex grid and world size. Cao Cao (the player) has one province and 8 AI factions have one each. The game was run with the Script Extender (SE) `map-extended` build injected, and turns were ended with the AI playing.
- **Atlas3K pieces in this repo:**
  - `Atlas3K.Cli map-data-reencode`;
  - `Atlas3K.Cli hlp-spd` and the build step `hlp_spd`, which find the layout from `map_data.esf`;
  - `MapDataRegions.RegionBits`: read from the file (each area records its hex count, and only the right layout gives those counts back);
  - `EsfTree` arrays keep their file offset.
- **Default behaviour is unchanged.** With the default of 9 bits, hlp/spd and the native campaign build are byte-identical to master's; the only exception is the ESF timestamp.

## 2. What is not done

- **A real campaign map designed for more than 511 regions.** The split 190E map shows that the game plays one, but its new regions have no towns. A finished map needs all of these:
  - **map_data:** the patched CA builder (section 5) or `research/test512/mapdata.py`. That native writer matches CA's values except for list order and one float, and has only been used on the flat maps.
  - **startpos:** built with the SE injected (section 3). A startpos built under an older SE or DLL must be rebuilt.
  - **Region and province DB:** `regions`, `provinces`, the `start_pos_*` tables, and the region slots in the kit DB. `kit_db.py` and `pack_db.py` show the shape for the test map only.
  - **spd / hlp:** hlp holds area keys, so rebuild it from the 10-bit `map_data.esf` (the layout is found by itself). spd holds none.
  - **AI caches:** the SE gives the region-pair caches a 1024 stride. Tested on the split 190E map with over 100 factions.
  - **Multiplayer:** not tested. `map_region_bits` is part of the SE's multiplayer version lock, so both players need the same value.
- **More than one area per region past slot 511** has only been tested through the 6 enclave regions on test1k.
- **The CA builder patch** has only been tested with these flat maps.
- **Shipping:** the SE `map-extended` branch isn't merged into an SE release.

## 3. Build and run from a clean clone

**Tools you need:**
1. **Total War: THREE KINGDOMS** and its **Assembly Kit** (Steam).
2. **.NET 9 SDK.** Build Atlas3K with `dotnet build Atlas3K.slnx -c Release`; the CLI is `src/Atlas3K.Cli/bin/Release/net9.0/Atlas3K.Cli.exe`.
3. **CAIME** (Campaign Map Toolkit). It runs CA's map-data, pathfinding, trade-route and lookup builders. Point its Three Kingdoms kit path at your kit. For more than 511 regions, see the next item.
4. **A shadow Assembly Kit:** a copy of the kit, or a folder that links to it, where `binaries/tooldatabuilder.modder.x64.dll` (7,304,704 bytes) is a **copy** patched with `python research/test512/patch_builder_10bit.py <copy>`. The script checks the size and every original byte, then changes 29 bytes; the table is in section 5. Never patch the real kit. Run `MapDataBuilder.x64.exe game=three_kingdoms akit_path=<shadow kit> campaign_map=<map> process=map_data` against it.
5. **The Script Extender**, branch `map-extended`, from https://github.com/Ironictw2st/TK-ScriptExtender:
   - Build it with `cargo build --release`. That gives `script_extender.dll` and `injector.exe`.
   - Put `map_region_bits=10` in `script_extender.cfg` next to the DLL.
   - Inject with `injector.exe <dll> Three_Kingdoms.exe` **before a campaign loads**.
   - For startpos builds, inject **as soon as the process appears**, not at the main menu.
6. **A pack tool** (RPFM or similar) to put the files into a `.pack`.
7. **Python 3** with numpy, scipy and Pillow, and Git Bash for the `.sh` scripts. Set the environment variables listed in `research/test512/README.md`: `TK_GAME_DIR`, `RPFM_CLI`, `CAIME_BIN`, `ATLAS3K_CLI` and so on.

**Steps for a 10-bit map, following the test pipeline:**
1. **Make the map.** You need `map.hex`, the terrain project and the DB rows. The generators for the flat test map are `research/test512/gen_hex.py`, `gen_terrain.py`, `kit_db.py`, `pack_db.py` and `gen_extras.py`.
2. **map_data.** Up to 511 regions, CAIME `--map-data` works, followed by `Atlas3K.Cli map-data-reencode <in map_data.esf> <out> --bits 10`. For more than 511 regions, use the shadow-kit builder (step 4 of the tools list), which writes 10-bit directly.
3. **Pathfinding, trade routes and lookup:** CAIME (`--pathfinding --trade-routes --lookup`).
4. **Terrain:** `Atlas3K.Cli build-campaign --ak <kit> --map <map> --out <kit>/working_data`.
5. **hlp and spd:** `Atlas3K.Cli --ak <kit> --map <map> hlp-spd --in <map dir> --out <map dir>`. The `hlp_spd` step of `build-campaign` does the same. `--region-bits 10` only makes the command stop if the file is in the other layout.
6. **Pack** `campaign_maps/<map>/…`, `terrain/campaigns/<map>/…`, the db tables and the text.
7. **startpos** (see `research/test512/startpos_direct.sh`):
   - Write `user.script.txt` in `%APPDATA%/The Creative Assembly/ThreeKingdoms/scripts`:
     - `mod <pack>;`
     - `process_campaign_startpos 3k_main_campaign_map romance;`
     - `quit_after_campaign_processing;`
   - Run `process_campaign_ai_map_data;` in a **separate** game run.
   - Start `Three_Kingdoms.exe` directly, inject the SE at once, and wait. There's no time limit: 960 regions took ~22 min.
   - Collect the `.esf` outputs.
   - Move any loose outputs out of `data\`. **Delete `user.script.txt` afterwards**, or every launch rebuilds a startpos.
8. **Play:** enable the pack, launch, inject the SE with `map_region_bits=10`, and start a new campaign.

## 4. File map

| File | What it does |
|---|---|
| `src/Atlas3K.Cli/AiPathfindingCommands.cs` | `hlp-spd` and `map-data-reencode` (`<file>` alone shows the layout; `--bits`, `--list`, `--dump`) |
| `src/Atlas3K.Core/Campaign/AiPathfinding/MapDataRegions.cs` | reads map_data, finds the layout (`RegionBits`) and reports a file that cannot work (`Problem`) |
| `src/Atlas3K.Core/Campaign/AiPathfinding/MapDataLayout.cs` | converts a map_data between the 9- and 10-bit layouts |
| `src/Atlas3K.Tests/RegionLayoutTests.cs` | detection, conversion there and back, hlp of both layouts; `ATLAS3K_TEST1K_MAPDATA` = a map_data past 511 regions |
| `src/Atlas3K.Core/Campaign/AiPathfinding/HlpBuilder.cs` | hlp area ids use `RegionBits` |
| `src/Atlas3K.Formats/Esf/EsfTree.cs` | ESF reader; arrays keep their file offset for same-size in-place patches |
| `src/Atlas3K.Core/Campaign/Rivers/RiversStep.cs` | a map with no rivers is valid (the flat test maps have none) |
| `research/test512/config.py` | region counts (`TEST512_LAND`, `TEST512_SEA`, `TEST512_ENCLAVES` env vars), grid, paths |
| `research/test512/gen_hex.py` | the flat test `map.hex` (regions, provinces, sea ring, enclaves) |
| `research/test512/gen_terrain.py` | flat terrain rasters and project |
| `research/test512/kit_db.py` / `pack_db.py` | Assembly Kit DB rows / pack DB tables and startpos tables for the test map |
| `research/test512/gen_extras.py` | per-map images and files (lookup, minimap and so on) |
| `research/test512/esf.py` | CAAB ESF reader/writer in Python, including compressed startpos |
| `research/test512/mapdata.py` | native map_data writer, the fallback for CA's builder |
| `research/test512/compare_mapdata.py` | compares two map_data files |
| `research/test512/build.sh` | stages gen → install → caime → native → pack → startpos (`MAPDATA_SHADOW=`) |
| `research/test512/probe.sh` | finds the largest region count CA's builder accepts (OK / OOM) |
| `research/test512/pack.sh`, `pack10.sh` | test pack; the 10-bit re-encode of the 511 pack |
| `research/test512/patch_builder_10bit.py` | patches your own copy of CA's map-data builder DLL for 10-bit keys (checks first) |
| `research/test512/lib/` | helpers: hex grid maths (`hexgrid`, `tilemap_hex`), `map.hex` read/write/scale (`hexmap`, `rebuild_hex`, `crop_scale_map_hex`, `scale_map_hex`), 16-bit TIFF and DDS writers (`tiff16`, `build_map_extras`), RPFM MCP client (`rpfm_mcp`) |
| `research/test512/README.md` | environment variables, game files to supply, typical runs |
| `research/test512/startpos.sh`, `startpos_direct.sh`, `sp_build.py` | startpos through RPFM, or directly without it (the direct route is needed past ~4 min of build time) |

## 5. Known traps

- **512 aliasing.** In the 9-bit layout, region slot 512 becomes region 0 with the area number one higher. Nothing reports an error: CA's builder loops into out-of-memory at 512, and the game doesn't check.
- **AI region-pair caches.** These are `i32[512][512]` and `u8[512][512]`, indexed by area key. An index of 512 or more skips the cache and recomputes recursively, which effectively hangs the AI turn. The SE gives them a 1024 stride. Any new exe code path that indexes them needs the same treatment.
- **Save stride.** Save and load also use a 512 stride for these caches. The SE fixes this; check save → restart → load on every new map.
- **The startpos save decode.** A CAI startpos save routine wrote `key >> 9`. The load then rejected it, aborted the CAI load, and crashed on teardown with unresolved AI belief (BDI) IDs.
  - The fix is in the SE (commit "map regions: drop the BDI guard").
  - A startpos built with an older SE must be rebuilt.
- **The 0x4f arrays.** `REGIONS_DATA`'s type-0x4f arrays look like area keys (513, 514, …), but they are string-table indices (climate, ground type, attrition, AOI names). Never re-encode them; doing so crashes the load. `map-data-reencode` patches only the `MASKED_REGIONS_DATA` run values and the `REGION_AREA_DATA` link arrays.
- **Key limits.** At 10 bits an area is 0..62 (63 = none), and `0xFFFF` = no area. A region with more than 63 areas can't be stored. **Real maps hit this:** the 190E map's non-playable region has 86 separate pieces (vanilla dlc07's largest has 22), so it has to be split in two regions first. `map-data-reencode` refuses such a map and names the region.
- **Startpos build in one process.** `process_campaign_ai_map_data` in the same process as the startpos step crashes in the trade init, even on 9-bit. Run them separately.
- **RPFM's build call** gives up after ~4 min and loses the result. Launch the game directly for big maps.
- **The kit's working_data** may hold another build of the same map name. Use a separate working-data folder, or a pack-only run without `add_working_directory`.
- **Match the layout to the SE setting.** A 9-bit map with `map_region_bits=10` (or the other way round) decodes wrong. Never enable a 9-bit and a 10-bit pack of the same map together.

### The CA builder patch (`tooldatabuilder.modder.x64.dll`, 7,304,704 bytes, 29 bytes changed)

It changes masks `0x1ff` → `0x3ff`, `0xfe00` → `0xfc00`, and shifts 9 → 10. Columns: file offset, old byte, new byte.

```
0x006d886 fe fc   0x006de8a 01 03   0x006de90 fe fc   0x006e03b 01 03   0x006e055 fe fc
0x006e42d 01 03   0x006e471 fe fc   0x006e671 01 03   0x006e6c7 09 0a   0x006e77d 01 03
0x006e821 01 03   0x006e8cc 09 0a   0x006e8cf 01 03   0x006e95d 09 0a   0x006e960 01 03
0x006ede7 01 03   0x006eeef 01 03   0x006fb7c 01 03   0x006fc83 01 03   0x006ff08 01 03
0x00701e7 01 03   0x00706a0 01 03   0x0070b75 01 03   0x0070b95 fe fc   0x0070d09 01 03
0x0070d8d 09 0a   0x007100e 01 03   0x0071014 fe fc   0x007153a fe fc
```

- Check each old byte before writing.
- A different DLL size means a different kit build, so the offsets won't match.
- At 511 regions the patched builder's output is byte-identical to `map-data-reencode` of the stock output.

## 6. What you supply yourself

The scripts and helpers are all in the repo. These aren't, because they're CA's files or third-party tools:

| Not in the repo | Used by | How to get it |
|---|---|---|
| `research/test512/vanilla_mapfiles/campaign_maps/3k_dlc07_main_map/` (or set `TEST512_VANILLA_MAPFILES`) | `gen_extras.py` | extract `campaign_maps/3k_dlc07_main_map/*` from the game's data packs with RPFM |
| `research/test512/tmpl/victory_objectives.txt` (or set `TEST512_VICTORY_OBJECTIVES`) | `pack_db.py` | extract `db/victory_objectives.txt` from a vanilla campaign pack |
| `research/test512/tmpl/db/`, `tmpl_bin/db/` | `pack_db.py` | extract the tables listed in `TEMPLATE_TABLES.txt` from your own game data with RPFM (only headers and one template row are used) |
| CAIME | `build.sh`, `probe.sh` | install the Campaign Map Toolkit; set `CAIME_BIN`, `CAIME_MAPDATABUILDER` and `CAIME_SRC` (`CAIME_SRC` is only for the borders export) |
| the 10-bit builder DLL | `build.sh` with `MAPDATA_SHADOW` | `patch_builder_10bit.py` on your own copy (section 3, tools item 4) |
| RPFM (`rpfm_cli`, `rpfm_server`) | `pack.sh`, `pack10.sh`, `startpos.sh` | https://github.com/Frodo45127/rpfm; set `RPFM_CLI` / `RPFM_SERVER` |

## 7. Next steps, in priority order

1. **Finish the real-map test** (`research/regions1024`). Done: startpos, new campaign, 17 AI turns, sieges, save and load in one session.
   - *Acceptance:* save → full restart → load works; trade between factions past slot 511 works.
2. **Run a 9-bit control on the same real map at ≤511 regions.**
   - *Acceptance:* with the 10-bit re-encode and `map_region_bits=10`, spawn locations, adjacency and turn-1 AI moves match the 9-bit run.
3. **Test multiplayer.**
   - *Acceptance:* two clients with `map_region_bits=10` join and play 5 turns. A client at 9 bits is refused by the version lock.
4. **Regions with many areas past slot 511** (islands, enclaves).
   - *Acceptance:* a region with more than 10 areas at a slot of 600 or above can be owned, besieged and traded, and is pathed by the AI.
5. **Release the SE `map-extended` branch** and document the cfg for players.
   - *Acceptance:* a public SE release, and a player can load the map with only the released DLL and cfg.
6. **Run test512 end to end on a fresh machine.** The helpers are in the repo and the paths are environment variables, but this has only been run on the original PC.
   - *Acceptance:* `build.sh gen install caime native pack` runs with only the tools in section 3 and the files in section 6.
