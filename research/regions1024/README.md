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

## Result in the game (25 December 2026)

A copy of the 190E map (1960x1211 hexes) split into 1015 regions, `first`, so nearly every real town was past slot 511. Script Extender
0.50.0-beta.3 plus the 10-bit patch, `map_region_bits=10`, with the mod's normal mod list.

| Check | Result |
|---|---|
| Startpos | built on the first try in 23 minutes |
| New campaign | loads in 72 s |
| Turns | Cao Cao for 17 turns, Yuan Shao for 6: no crash, no hang |
| Time from end turn to next turn | 44 to 71 s (not compared with the same map at 505 regions) |
| Region of every character | right for all of them on turns 1, 12 and 16 (681, 934 and 945 characters; the rest were at sea or in a region with no town) |
| Neighbours | all 1088 pairs the game lists touch on the map |
| AI | 189 towns had changed owner by turn 12, 188 of them past slot 511 |
| Player siege | a town at slot 820: siege battle loads, won, town occupied; the AI took it back later |
| Save and load | works within one session and after a full restart of the game: a turn 17 save came back with every region position and neighbour unchanged, all 950 characters in the right region, and the AI turn ran on |
| Trade | 38 factions had trade routes with income on turn 17, among them capitals at slots 548 to 886 |

`verify_positions.py` does the position and neighbour checks.

**Still open:** multiplayer, and turn times next to the normal 505-region map. The region
lookup texture was not rebuilt, so hovering over a new region shows the name of the region it was cut from.

**A region without a town is missing from the script's region list,** and a character standing in one has no region
(`has_region()` is false). That is how the game works, whatever the number of regions, but a mod's scripts have to allow for it.
