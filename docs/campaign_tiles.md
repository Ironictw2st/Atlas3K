# Campaign tiles: view, decompile, build (BOB and native)

Code: `src/Atlas3K.Core/Campaign/Tiles/` (TileContent, TileScene, TileLibrary, TileDecompiler, BobTileBuild,
CampaignTileMeshes, CampaignTileBuild), `src/Atlas3K.Formats/Maps/CampaignTileRecord.cs`, app `TileLibraryWindow`,
CLI `tile-*` (TileLibraryCommands.cs), MCP `list_tiles / inspect_tile / preview_tile / decompile_tile / build_tile`.

## Workflow

1. **View** (Start > Tile library, or Ctrl+T on a placed tile in the scene editor): any tile of the game's database
   plus the kit's own entries, in 3D (ground mixed by blend0 per texture-set slot, bmd props, custom mesh, river
   water, mask, cell grid) with its database record.
2. **Copy to kit as new tile…** (`tile-decompile <set/tile> --kit <kit> --as <set>/<name>`): the compiled folder
   back to a Terry tile project in `raw_data/terrain/tiles/campaign/<set>/<name>/` + the tile database entry in
   `working_data/terrain/tiles/campaign/_tile_database/tiles/<set>_<name>.bin` (and `_settings.bin` if missing).
3. Edit the project (Terry or Atlas3K).
4. **Build (native)** (`tile-build-native`) or **Build with BOB** (`tile-build`, then the decompiled DB flags are
   restored, `tile-finish`).

## Source form (decompiler)

| Source | From | Notes |
|---|---|---|
| `.terry` | DB record | `QTU::ProjectTileWithVista`, `database="campaign"`, size, `triangle_density` = variation raw_data_tri_density (128 detailed, 4 mountains), texture_channel_N = texture set, tile_database flags, `<cells>` mask/nogo + links |
| links | DB links/targets | `<link point="x,y" test="Equals" tile_set base_point_x base_point_y entry blend_size no_offline_blend/>`, `<link_target point tile_set_1 tile_set_2/>` (qttoolutility TileCellData/TileLink serialisers; attribute = normalize_property_name(display name)); points = DB points |
| Height TIF | hf_height_map | float32 LZW, (W+2)·D square-ish, hf (r, c) = TIF[r + D + 1, c + D + 1], border clamped, row 0 south; **divided by the hf influence map** (BOB multiplies it back) |
| Blend TIF | blend0/blend1.dds | 8 × u8 LZW, channel 0 = 255 − others |
| `.layer` | bmd_data.bin | LayerWriter, bmd units (32 per cell) = layer units (verified with BOB) |
| normal_strength | fitted | today's BOB bakes normals with z = 1/normal_strength (1000 on vanilla) → far steeper than vanilla; fitted to the vanilla normal.dds for the .terry, the DB keeps its value |
| no_offline_blend | `true` in the .terry | BOB's offline blend hangs without the neighbouring tiles; blend0 already holds the baked blend |

Not carried over: river splines (rivers are lost), custom meshes (cliffs; kept as compiled assets), CHMF
`hf_height_map.data` tiles (flat).

## BOB (TerryTile) facts

- Processor `TerryTile`, 4 actions (Load / Process excluding heightmap / Process heightmap / Get rid of).
- Needs the tile's DB entry and `_settings.bin` in the kit's working_data, else "Tile is not in the tile database".
- **Hangs silently** (no log, no window) when a configured scan directory does not exist, or when a link has
  `no_offline_blend=false`. `BobTileBuild` avoids both; `research/tiles/bob_tile_build.py` is the script form.
- Rewrites the DB entry as TILE v7 / VARIATION v10 from the .terry: forces requires_infield_lodding = 1, takes the
  .terry's normal_strength / no_offline_blend.
- Campaign heights = Height crop × `HfInfluenceMap.Value(c + 1, r + 1)` (warscape build_hf_influence_map via
  FUN_18039de80: 1 inside, fading to 0 over the outer cells; link points can keep edges, not ported).

## Native build parity (vs BOB on decompiled vanilla tiles, 2026-10-13)

| File | river_crossing_imperial/cross_1 | roads_imperial/junction1_a | Rule |
|---|---|---|---|
| blend0.dds | identical | identical | battle BattleBlendStep; blend1 only with > 4 used channels |
| normal.dds | identical | identical | battle normal map with the top mip dropped |
| mesh.rigid_model_v2 | 9 B (BOB's uninitialised LOD quality bytes) | 9 B | fixed grid step 32/64/128 + skirts, no merging, 3 LODs (70, 170, 1e6), `TerrainBase<lod>`, every LOD with LOD 0's bounds |
| outfield_mesh | identical | identical | step 16/32/64 |
| hf_height_map | 1 LSB on 28 px | 1 LSB on 78 px | mesh LOD 0 rasterised (float order) |
| bmd_data.bin | identical | identical | one body; full campaign enum catalog + 5 seasons in the preamble, checksum over the catalog in DB record order; BHM_ABSOLUTE (CUSTOM_VERTEX_OFFSETTING for LF-offset rocks); none when empty |
| river meshes / wsmodels | identical | identical | battle river step with the campaign geometry path |
| DB entry | identical (to BOB + finish) | identical | saved entry → v7/v10 + .terry size, mask, used channels, links |

Masked tiles (river/junction2_a at density 128, mountains_temperate/4x3 at density 4, both masked): meshes identical
to BOB but for the uninitialised bytes, hf within 1 LSB (the 4x3 hf and every file of it identical). Rules:
- steps: mesh log2(D) − 2 + lod, outfield (D == 128 ? 1 : 0) + 3 + lod, both capped at log2(D);
- grid quads kept when any corner's cell (x / 128, (H·128 − z) / 128 as a north-first mask row) is valid;
- skirts: per valid sub-tile in mask order (north first), per invalid neighbour (x−1, x+1, north, south) a (top copy,
  10-lower copy) pair per field pixel of the edge (north-based pixel order), two triangles per step
  min(2^shift, D) with BOB's per-edge winding (CampaignTileMeshes.MaskedGrid);
- influence map: neighbour flags from the mask, invalid cells 0, only the last four corner rules apply;
- uncovered hf pixels are 0; the material block holds the field extent in pixels (w − 1, h − 1);
- no blend0: an unpainted Blend8, so no blend0 / normal.

Open: link points in the influence map (vanilla keeps river-bed depth at link edges), river splines from compiled
meshes, custom meshes, CHMF hf maps, densities other than 128 and 4.
