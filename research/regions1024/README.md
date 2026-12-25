# A real map with 1,000 regions

Scripts that take a finished campaign map and split its land into many more regions, to test the 1023-region layout on real
terrain, with real towns, seas and factions. The background is in [REGION_LIMIT_HANDOFF.md](../../docs/REGION_LIMIT_HANDOFF.md).

The new regions have no town. With `first` their names sort before every real one, so the map's own towns and seas move up to
high region numbers: on a 505-region map, 510 new regions put 255 towns and every sea region past 511.

Work on a **copy** of the assembly kit. A small one is enough: `binaries`, `raw_data/db`, the `.xml` files of
`raw_data/EmpireDesignData` and the map's `map.hex` (about 1.3 GB).

1. `python split_regions.py <map.hex> <new map.hex> 510 first`. It also splits the non-playable region, because the layout holds
   63 separate pieces per region.
2. `python kit_regions.py <new map.hex.json> <kit copy> <map>` adds the region rows. Copy the new `map.hex` into the kit copy.
3. Patch the kit copy's builder with `../test512/patch_builder_10bit.py`, then run
   `MapDataBuilder.x64.exe game=three_kingdoms akit_path=<kit copy> campaign_map=<map> process=map_data` (about 8 s).
4. `hexproc <kit copy> <new map.hex> <out>` writes `pathfinding.ppd` and `trade_routes.ptd` with CAIME's exporters. It sets the kit
   path in memory, so CAIME's own settings keep their values. Build it with
   `dotnet build hexproc -p:CAIME_BIN=<CAIME's bin folder>` and copy CAIME's DLLs next to it.
5. `Atlas3K.Cli hlp-spd --in <out> --out <out> --only hlp` finds the layout by itself. The split does not change movement, so the
   map's own `spd_data.esf` stays valid.
6. Pack those files with `regions`, `campaign_map_regions` and name rows for the new regions, and load the pack above the map's own.
7. Build the startpos with the Script Extender injected as soon as the process appears (`map_region_bits=10`).

Step 4 on an unchanged 190E map gives the same `pathfinding.ppd` and `trade_routes.ptd` as the ones in the released pack, byte for byte.

State: steps 1 to 6 are done on a 1015-region copy of the 190E map. Step 7 and play in the game are still to be tested.
