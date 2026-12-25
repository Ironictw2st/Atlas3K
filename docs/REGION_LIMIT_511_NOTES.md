# Breaking the 511-region limit in Total War: THREE KINGDOMS

Research notes, 10-11 October 2026. Test maps only; not yet applied to a released campaign map.

Handoff for picking the work up (state, build steps, file map, traps, next steps): [REGION_LIMIT_HANDOFF.md](REGION_LIMIT_HANDOFF.md).

## 1. Where the limit comes from

- `map_data.esf` stores each area key as a **u16: `region | area << 9`**.
  - This is used for the per-hex `MASKED_REGIONS_DATA` and the `REGION_AREA_DATA` link arrays.
  - It gives **9 bits for the region** (512 slots, land and sea both count, in REGIONS_BLOCK order) and **7 bits for the area** (128 areas per region).
- CA's map-data builder (`tooldatabuilder.modder.x64.dll`; CAIME's MapDataBuilder only wraps it) **builds at most 511 regions**. At 512 it loops into an out-of-memory dialog.
- Neither the builder nor `Three_Kingdoms.exe` has a "too many regions" error, so going past the cap fails silently. Slot 512 would alias region 0 / area + 1; this last point is inferred, not tested.

## 2. Test maps

- A generated flat map that reuses vanilla's 892×702 hex grid and world size, so the same grid can hold ~1024 regions of ~600 hexes each.
- The test pack repoints `3k_main_campaign_map` at the test map. Its startpos tables give Cao Cao one province and 8 AI factions one province each.
- **511** = 448 land (112 provinces of 4) + 63 sea. It builds with CA's tools, and the game loads and plays it.
- **520** = 456 land + 64 sea, plus a **520 land-only** variant.
- **960** = 864 land + 96 sea, with 6 regions holding 3 enclaves each (5 areas).

## 3. The fix: a 10-bit layout

**New key layout:** u16 `region | area << 10`.
- region 0..1022 (1023 = none);
- area 0..62 (63 = none);
- `0xFFFF` = no area.

**Map data, either way:**
- **Patched CA builder:** a 29-byte patch, applied to a COPY of the DLL in a shadow assembly kit, gives authentic 10-bit `map_data.esf`. At 511 regions it is byte-identical to our re-encode.
- **Own writer:** a native Python `map_data` writer (`mapdata.py` + `esf.py`). It matches CA's values except for list order and one float.
- Re-encoding an existing 9-bit `map_data`: only the u16 arrays hold area keys. Don't touch the `REGIONS_DATA` type-0x4f arrays; those are string-table indices, and re-encoding them crashes the load.
- `hlp` is re-encoded the same way. `spd` holds no area keys, so it stays unchanged.

**Game side (Script Extender, branch `map-extended`, cfg `map_region_bits = 10`):**
- It patches every inlined area-key decoder in the exe: 193 sites at first, 219 in the final build.
- A **second hard cap** sits in the AI's region-pair caches. They are `i32[512][512]` and `u8[512][512]`, indexed by area key. An index of 512 or more skips the cache and recomputes recursively, effectively forever. Save/load also uses a 512 stride. SE now gives these a 1024 stride.
- **Root cause of the load crash past 511:** a CAI startpos **save** routine wrote the area index as `key >> 9`, a 9-bit decode. The load rejected it, the CAI load aborted, and the teardown crashed on unresolved AI belief (BDI) IDs.
  - It's fixed in the SE build that saves 10-bit keys (with the BDI guard OFF; the guard itself blocked the startpos save).
  - **Any startpos built under an older DLL must be rebuilt.**

## 4. Building a startpos for more than 511 regions

- Launch the game directly with a `user.script.txt` that runs **only** `process_campaign_startpos`, not through RPFM. With `ai_map_data` in the same process, the trade init crashes, even on 9-bit.
- Inject the SE **early**, as soon as the process appears, not at its first window.
- Build times: **~80 s for 520 regions, ~22 min for 960** (the full region-pair precompute). RPFM's build call gives up after ~4 min and loses the result.
- Use a separate working-data folder when the kit holds a different build of the map.

## 5. Results (11 October 2026)

- **520 (with sea):** loads and plays; the AI ran to turn 5.
- **520 land-only:** loads and plays; the AI ran to turn 5.
- **960:** loads and plays; the AI ran to turn 7. Save, full restart and load work.
- The 9-bit vs 10-bit builds matched byte for byte on spawn locations and adjacency.

## 6. Not done yet

- **A real campaign map** in the 10-bit layout. Only flat test maps have been done.
- **More than one area per region** past slot 511.
- **Shipping:** the `map-extended` SE branch isn't merged into a release. Players need an SE build with `map_region_bits = 10` plus a map and startpos built for it.

## Related: Attila

The same method is being tried on ATTILA's 255-region cap. Its `HEX_MAP_DATA` key is also `region | area << 9`.

## Game side

The game half is the Script Extender branch **`map-extended`** (public). Set `map_region_bits = 10` in its cfg. Without it, the game reads every area key as 9-bit, so a 10-bit map won't load correctly.

## Running research/test512

The scripts, their helpers (`research/test512/lib/`) and a patcher for your own copy of CA's builder DLL (`patch_builder_10bit.py`) are in the repo. Paths come from environment variables, listed in `research/test512/README.md`. CA's files and third-party tools aren't included; [REGION_LIMIT_HANDOFF.md](REGION_LIMIT_HANDOFF.md) section 6 says how to get each one.
