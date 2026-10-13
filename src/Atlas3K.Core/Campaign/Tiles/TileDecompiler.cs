using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Atlas3K.Formats.Dds;
using Atlas3K.Formats.Maps;
using Atlas3K.Formats.Packs;
using Atlas3K.Formats.Props;
using Atlas3K.Formats.Terry;

namespace Atlas3K.Core.Campaign.Tiles;

/// <summary>What <see cref="TileDecompiler.Decompile"/> wrote and what it could not carry over.</summary>
public sealed record TileDecompileResult(string ProjectDir, string TerryFile, string DatabaseEntry, IReadOnlyList<string> Files,
                                         IReadOnlyList<string> Notes);

/// <summary>
/// Turns a compiled campaign tile folder back into the source a BOB "TerryTile" build (TileDatabaseType = campaign)
/// compiles: a Terry tile project (QTU::ProjectTileWithVista, database="campaign") under
/// raw_data/terrain/tiles/campaign/&lt;set&gt;/&lt;tile&gt;/ plus the tile database entry Terry would save next to it
/// (working_data/terrain/tiles/campaign/_tile_database/tiles/&lt;set&gt;_&lt;tile&gt;.bin).
/// <para>
/// Maps (the battle build's inverse, docs: native_battle_build): every Terry map is (W+2)·D square-ish pixels with a
/// one-cell border, D = the variation's raw_data_tri_density (128 on detailed tiles, 4 on mountains). Height: hf
/// sample (r, c) = TIF[r + D + 1, c + D + 1], the border clamped; row 0 = the tile's south edge in both. Blend8:
/// blend0.dds R, G, B, A → channels 0–3 (resampled to the map size if needed), channel 0 absorbing what the others
/// leave, so the weights sum to 255. Layer: bmd_data.bin's props, VFX, lights... through <see cref="LayerWriter"/> in
/// bmd units (32 per cell).
/// </para>
/// Not carried over (reported in <see cref="TileDecompileResult.Notes"/>): river splines (the compiled river mesh has
/// none), custom meshes (blockout cliffs), hf_height_map.data tiles.
/// </summary>
public static class TileDecompiler
{
    public const string RawRoot = "raw_data/terrain/tiles/campaign";
    public const string DatabaseRoot = "working_data/terrain/tiles/campaign/_tile_database/tiles";

    /// <param name="kitRoot">assembly kit root; the project goes to raw_data/terrain/tiles/campaign/&lt;set&gt;/&lt;name&gt;</param>
    /// <param name="newSet">tile set of the copy (must exist in _settings.bin); default the original's</param>
    /// <param name="newName">tile name of the copy; default the original's</param>
    public static TileDecompileResult Decompile(AssetSource source, string folder, string kitRoot, CampaignTileDatabase db,
                                                string? newSet = null, string? newName = null, bool overwrite = false)
    {
        var f = TileContent.NormaliseFolder(folder);
        var (tile, variation) = TileContent.Find(db, f);
        if (tile is null || variation is null) throw new InvalidDataException($"{f} is not in the campaign tile database");
        var recordBytes = ReadRecord(source, tile.File) ?? throw new FileNotFoundException($"tile database entry {tile.File} not found");
        var record = CampaignTileRecord.Read(recordBytes);
        var set = newSet ?? tile.TileSet;
        var name = newName ?? tile.Name;
        if (db.TileSet(set) is null) throw new ArgumentException($"tile set {set} is not in _settings.bin (new tile sets need a _settings.bin entry)");

        var projectDir = Path.Combine(kitRoot, RawRoot, set, name);
        if (Directory.Exists(projectDir) && Directory.EnumerateFileSystemEntries(projectDir).Any() && !overwrite)
            throw new IOException($"{projectDir} is not empty (pass overwrite to replace it)");
        Directory.CreateDirectory(projectDir);
        var notes = new List<string>();
        var files = new List<string>();
        var content = TileContent.Load(source, f, db, int.MaxValue);
        var v = record.Variations[0];
        var d = (int)Math.Max(1, v.RawDataTriDensity);
        int w = record.Width, h = record.Height;
        int mapW = (w + 2) * d, mapH = (h + 2) * d;
        var ids = new Ids(set + "/" + name);
        string projectId = ids.Next(), layerId = ids.Next(), blendMap = ids.Next(), blendLayer = ids.Next(),
            heightMap = ids.Next(), heightLayer = ids.Next();
        var stem = name;

        // Height: hf → map with a clamped one-cell border.
        var height = new float[mapW * mapH];
        if (content.Hf is { } hf)
        {
            int hw = content.HfWidth, hh = content.HfHeight;
            if (hw != w * d + 1 || hh != h * d + 1)
                notes.Add($"hf map is {hw}×{hh}, expected {w * d + 1}×{h * d + 1} for density {d}: resampled");
            var mask = record.Mask;
            Func<int, int, bool>? valid = mask.Length != w * h ? null
                : (cx, cy) => cx >= 0 && cy >= 0 && cx < w && cy < h && mask[(h - 1 - cy) * w + cx] == '1';
            for (var r = 0; r < mapH; r++)
                for (var c = 0; c < mapW; c++)
                {
                    // field index of this map pixel, clamped into the hf
                    double fr = Math.Clamp(r - (d + 1), 0, h * d), fc = Math.Clamp(c - (d + 1), 0, w * d);
                    var value = Sample(hf, hw, hh, fc / (w * d) * (hw - 1), fr / (h * d) * (hh - 1));
                    // BOB multiplies the Height map by the hf influence map (warscape build_hf_influence_map: 1 inside,
                    // fading to 0 over the outer cells; field (r, c) uses Value(c + 1, r + 1)), and the compiled hf
                    // already holds that product: divide it back out where the fade leaves something to divide.
                    var influence = Atlas3K.Core.Battle.Build.Bmd.HfInfluenceMap.Value((int)fc + 1, (int)fr + 1, d, w, h, valid);
                    height[r * mapW + c] = influence > 0.05f ? value / influence : value;
                }
        }
        else if (content.Files.Any(x => x.Name == "hf_height_map.data" && x.Bytes > 0))
            notes.Add("hf_height_map.data (CHMF) is not decoded yet: the Height map is flat");
        // Today's BOB bakes normal.dds from the Height map with z = 1 / normal_strength (1000 on vanilla tiles), far
        // steeper than the vanilla normal maps (baked by an older pipeline): fit the strength that gives the vanilla
        // map's slopes, for the .terry; FinishBobBuild puts the database's own value back.
        var normalStrength = v.NormalStrength;
        if (content.Normal is { } vanillaNormal && FitNormalStrength(height, mapW, mapH, vanillaNormal) is { } fitted)
        {
            normalStrength = fitted;
            notes.Add($"normal_strength {v.NormalStrength:0.##} -> {fitted:0.##} in the .terry (fitted to the vanilla normal.dds; the database keeps {v.NormalStrength:0.##})");
        }
        var heightTif = $"{stem}.height.{heightLayer}.tif";
        TiffMap.WriteFloat32(Path.Combine(projectDir, heightTif), mapW, mapH, height);
        files.Add(heightTif);

        // Blend8 from blend0 (R, G, B, A = texture-set slots red0..alpha0) and blend1 (slots 4–7) when present.
        var blend = new byte[mapW * mapH * 8];
        var b0 = content.Blend0;
        var b1 = Read(source, f + "/blend1.dds") is { } b1Bytes ? DdsTexture.Decode(b1Bytes) : null;
        if (b0 is not null && (b0.Width != mapW || b0.Height != mapH))
            notes.Add($"blend0.dds is {b0.Width}×{b0.Height}, the maps {mapW}×{mapH}: resampled");
        Span<int> wts = stackalloc int[8];
        for (var y = 0; y < mapH; y++)
            for (var x = 0; x < mapW; x++)
            {
                var o = (y * mapW + x) * 8;
                if (b0 is null) continue; // no blend0: an unpainted Blend8 (all 0), so BOB writes no blend0 / normal either
                wts.Clear();
                Pixel(b0, x, y, mapW, mapH, wts[..4]);
                if (b1 is not null) Pixel(b1, x, y, mapW, mapH, wts[4..]);
                var rest = 0;
                for (var k = 1; k < 8; k++) rest += wts[k];
                if (rest > 255)
                {
                    // scale the others down so channel 0 is 0 and the sum is 255
                    var s = 255.0 / rest;
                    rest = 0;
                    for (var k = 1; k < 8; k++) { wts[k] = (int)Math.Round(wts[k] * s); rest += wts[k]; }
                }
                wts[0] = Math.Max(0, 255 - rest);
                for (var k = 0; k < 8; k++) blend[o + k] = (byte)Math.Clamp(wts[k], 0, 255);
            }
        var blendTif = $"{stem}.blend.{blendLayer}.tif";
        TiffMap.WriteChannels8(Path.Combine(projectDir, blendTif), mapW, mapH, 8, blend);
        files.Add(blendTif);

        // The layer: everything in bmd_data.bin.
        var layerFile = $"{stem}.{layerId}.layer";
        RegionObjects objects;
        if (Read(source, f + "/bmd_data.bin") is { } bmd)
        {
            try { objects = GlobalProps.ReadBody(bmd); }
            catch (Exception e) { notes.Add($"bmd_data.bin did not read ({e.Message}): empty layer"); objects = new RegionObjects(name); }
        }
        else objects = new RegionObjects(name);
        File.WriteAllText(Path.Combine(projectDir, layerFile), LayerWriter.Write(objects), new UTF8Encoding(false));
        files.Add(layerFile);
        if (content.RiverMesh is not null) notes.Add("river water: the compiled river mesh has no spline to rebuild it from (not in the layer)");
        if (content.CustomMesh is not null) notes.Add($"custom mesh {Path.GetFileName(content.CustomMesh)} is not part of the project (kept as the compiled asset)");

        // The .terry.
        var terryFile = $"{stem}.terry";
        File.WriteAllText(Path.Combine(projectDir, terryFile),
            TerryXml(projectId, record, v, d, mapW, mapH, layerId, blendMap, blendLayer, heightMap, heightLayer, normalStrength), new UTF8Encoding(false));
        files.Add(terryFile);

        // The tile database entry Terry saves with the project.
        record.Name = name;
        record.TileSet = set;
        v.Name = name;
        v.Location = $"terrain\\tiles\\campaign\\{set}\\{name}\\";
        var entryPath = Path.Combine(kitRoot, DatabaseRoot, record.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(entryPath)!);
        File.WriteAllBytes(entryPath, record.ToBytes());
        // The entry as decompiled, for FinishBobBuild (BOB rewrites the entry from the .terry).
        File.WriteAllBytes(Path.Combine(projectDir, stem + OriginalEntrySuffix), record.ToBytes());
        if (record.Links.Count > 0)
            notes.Add("links: no_offline_blend=true in the .terry (blend0 already holds the baked blend; BOB's offline blend needs the neighbouring tiles); FinishBobBuild restores the database flags");
        return new TileDecompileResult(projectDir, Path.Combine(projectDir, terryFile), entryPath, files, notes);
    }

    /// <summary>Saved next to the .terry: the decompiled database entry.</summary>
    public const string OriginalEntrySuffix = ".atlas_tile_database.bin";

    /// <summary>
    /// After BOB compiled a decompiled project: BOB rewrites the tile database entry from the .terry (TILE v7 /
    /// VARIATION v10, links with the .terry's no_offline_blend, requires_infield_lodding forced on, the .terry's
    /// fitted normal_strength). This puts back the decompiled entry's requires_infield_lodding, normal_strength and
    /// per-link no_offline_blend, keeping everything BOB derived (min_height, scale, versions). Returns what changed.
    /// </summary>
    public static IReadOnlyList<string> FinishBobBuild(string kitRoot, string set, string name)
    {
        var saved = Path.Combine(kitRoot, RawRoot, set, name, name + OriginalEntrySuffix);
        var entryPath = Path.Combine(kitRoot, DatabaseRoot, $"{set}_{name}.bin");
        if (!File.Exists(saved)) throw new FileNotFoundException($"no decompiled entry {saved}");
        var original = CampaignTileRecord.Read(File.ReadAllBytes(saved));
        var built = CampaignTileRecord.Read(File.ReadAllBytes(entryPath));
        var changed = new List<string>();
        if (built.RequiresInfieldLodding != original.RequiresInfieldLodding)
        {
            changed.Add($"requires_infield_lodding {built.RequiresInfieldLodding} -> {original.RequiresInfieldLodding}");
            built.RequiresInfieldLodding = original.RequiresInfieldLodding;
        }
        if (built.Variations.Count > 0 && original.Variations.Count > 0 && built.Variations[0].NormalStrength != original.Variations[0].NormalStrength)
        {
            changed.Add($"normal_strength {built.Variations[0].NormalStrength} -> {original.Variations[0].NormalStrength}");
            built.Variations[0].NormalStrength = original.Variations[0].NormalStrength;
        }
        for (var i = 0; i < built.Links.Count; i++)
        {
            var b = built.Links[i];
            var o = original.Links.FirstOrDefault(l => (l.X, l.Y, l.LinkSet) == (b.X, b.Y, b.LinkSet));
            if (o is null || o.NoOfflineBlend == b.NoOfflineBlend) continue;
            built.Links[i] = b with { NoOfflineBlend = o.NoOfflineBlend };
            changed.Add($"link ({b.X},{b.Y}) {b.LinkSet}: no_offline_blend {b.NoOfflineBlend} -> {o.NoOfflineBlend}");
        }
        if (changed.Count > 0) File.WriteAllBytes(entryPath, built.ToBytes());
        return changed;
    }

    /// <summary>
    /// The normal_strength whose BOB normal map (Sobel of the Height map / 8, z = 1 / strength) has the same mean
    /// slope as <paramref name="normal"/> (DXT5nm: x in A, y in G). Null when either is flat.
    /// </summary>
    private static float? FitNormalStrength(float[] height, int w, int h, DdsTexture.Image normal)
    {
        double target = 0;
        for (var i = 0; i < normal.Width * normal.Height; i++)
            target += Math.Abs(normal.Rgba[i * 4 + 3] / 127.5 - 1) + Math.Abs(normal.Rgba[i * 4 + 1] / 127.5 - 1);
        target /= normal.Width * normal.Height;
        if (target < 0.01) return null;
        var gx = new float[w * h];
        var gy = new float[w * h];
        float H(int x, int y) => height[Math.Clamp(y, 0, h - 1) * w + Math.Clamp(x, 0, w - 1)];
        var any = false;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                gx[i] = (H(x - 1, y - 1) - H(x + 1, y - 1) + 2f * (H(x - 1, y) - H(x + 1, y)) + (H(x - 1, y + 1) - H(x + 1, y + 1))) / 8f;
                gy[i] = (H(x - 1, y - 1) - H(x - 1, y + 1) + 2f * (H(x, y - 1) - H(x, y + 1)) + (H(x + 1, y - 1) - H(x + 1, y + 1))) / 8f;
                any |= gx[i] != 0 || gy[i] != 0;
            }
        if (!any) return null;
        var step = Math.Max(1, w / Math.Max(1, normal.Width));
        double Slope(double strength)
        {
            var z = 1 / strength;
            double sum = 0;
            var n = 0;
            for (var y = 0; y < h; y += step)
                for (var x = 0; x < w; x += step)
                {
                    var i = y * w + x;
                    var inv = 1 / Math.Sqrt(gx[i] * gx[i] + gy[i] * gy[i] + z * z);
                    sum += Math.Abs(gx[i] * inv) + Math.Abs(gy[i] * inv);
                    n++;
                }
            return sum / n;
        }
        double lo = Math.Log(0.01), hi = Math.Log(10000);
        if (Slope(Math.Exp(hi)) < target) return (float)Math.Exp(hi);
        for (var it = 0; it < 40; it++)
        {
            var mid = (lo + hi) / 2;
            if (Slope(Math.Exp(mid)) < target) lo = mid; else hi = mid;
        }
        return (float)Math.Round(Math.Exp((lo + hi) / 2), 3);
    }

    private static byte[]? ReadRecord(AssetSource source, string file) =>
        Read(source, "terrain/tiles/campaign/_tile_database/tiles/" + file);

    private static byte[]? Read(AssetSource source, string path)
    {
        try { return source.TryRead(path); } catch (Exception) { return null; }
    }

    private static float Sample(float[] m, int w, int h, double x, double y)
    {
        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        x0 = Math.Clamp(x0, 0, w - 1); y0 = Math.Clamp(y0, 0, h - 1);
        double tx = x - x0, ty = y - y0;
        var top = m[y0 * w + x0] + (m[y0 * w + x1] - m[y0 * w + x0]) * tx;
        var bot = m[y1 * w + x0] + (m[y1 * w + x1] - m[y1 * w + x0]) * tx;
        return (float)(top + (bot - top) * ty);
    }

    private static void Pixel(DdsTexture.Image img, int x, int y, int mapW, int mapH, Span<int> into)
    {
        var ix = img.Width == mapW ? x : Math.Min(img.Width - 1, (int)((x + 0.5) * img.Width / mapW));
        var iy = img.Height == mapH ? y : Math.Min(img.Height - 1, (int)((y + 0.5) * img.Height / mapH));
        var i = (iy * img.Width + ix) * 4;
        for (var k = 0; k < 4; k++) into[k] = img.Rgba[i + k];
    }

    private static string B(byte v) => v != 0 ? "true" : "false";

    private static string X(string s) => System.Security.SecurityElement.Escape(s);

    private static string TerryXml(string projectId, CampaignTileRecord t, CampaignTileRecord.Variation v, int density, int mapW, int mapH,
                                   string layerId, string blendMap, string blendLayer, string heightMap, string heightLayer, float normalStrength)
    {
        var inv = CultureInfo.InvariantCulture;
        var channels = string.Concat(Enumerable.Range(0, 8).Select(k => $" texture_channel_{k}=\"{X(k < v.TextureSet.Length ? v.TextureSet[k] : "")}\""));
        var colour = string.Join(" ", t.Colour.Select(c => ((int)Math.Clamp(MathF.Round(c), 0, 255)).ToString(inv))) + " 255";
        var size = $"{mapW}x{mapH}";
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <project version="20" id="{projectId}">
              <pc type="QTU::ProjectTileWithVista">
                <data vista="terrain/vistas/arid_1" env="weather/blue_01.environment" database="campaign" size="{t.Width}x{t.Height}" triangle_density="{density}">
                  <data v="2"{channels} fog_mask_texture="{X(v.FogMask)}" river_material="materials/campaign_water_plane_default.xml.material" climate_mask="">
                    <tile_database colour="{colour}" custom_alpha_blend_texture="{X(t.CustomAlphaBlendTexture)}" normal_common="{X(v.NormalCommon)}" is_random_rotatable="{B(t.RandomRotatable)}" infield_tile="{B(t.RequiresInfieldLodding)}" requires_sea_in_infield="{B(v.RequiresSeaInInfield)}" sea_water_plane="{B(v.EnableSeaWaterPlane)}" is_subterranean="{B(v.IsSubterranean)}" is_encampable="{B(t.Encampable)}" use_alternative_lf="{B(t.UseAltLf)}" normal_strength="{normalStrength.ToString(inv)}" shadow_camera_depth="{v.ShadowCameraDepth.ToString(inv)}"/>
                    <procedural vegetation_seed="0" grass_seed="0"/>
                  </data>
                  <cells version="1">
                    <mask>{X(t.Mask)}</mask>
                    <nogo>{X(t.Nogo)}</nogo>{Links(t)}
                  </cells>
                </data>
              </pc>
              <pc type="QTU::Scene">
                <data version="35">
                  <entity id="{layerId}" name="Default">
                    <ECLayerFile/>
                    <ECLayer/>
                    <ECLayerExport export="true" export_as_separate_file_if_not_meta_tagged="false" buildings_have_linked_destruction="false"/>
                  </entity>
                </data>
              </pc>
              <pc type="QTU::Terrain">
                <pc type="QTU::TerrainMap">
                  <data type="Blend8" size="{size}" id="{blendMap}"/>
                  <pc type="QTU::TerrainMapLayer">
                    <data id="{blendLayer}" name="base" visible="1" serializable="1" opacity="1"/>
                  </pc>
                </pc>
                <pc type="QTU::TerrainMap">
                  <data type="Height" size="{size}" id="{heightMap}"/>
                  <pc type="QTU::TerrainMapLayer">
                    <data id="{heightLayer}" name="base" visible="1" serializable="1" opacity="1"/>
                  </pc>
                </pc>
              </pc>
              <pc type="QTU::ProjectConfigurationSet">
                <data version="1"/>
              </pc>
            </project>

            """.Replace("\r\n", "\n");
    }

    /// <summary>
    /// The tile's links and link targets as Terry keeps them in &lt;cells&gt; (QTU::TileCellData::serialize): one
    /// &lt;link point="x,y"&gt; per link with its property set (QTU::TileLink: test, tile_set, base_point_x/y, entry,
    /// blend_size, no_offline_blend; names through normalize_property_name) and one &lt;link_target point="x,y"
    /// tile_set_1=".." tile_set_2=".."/&gt; per target. Points are the database's (y = 0 the north row).
    /// </summary>
    private static string Links(CampaignTileRecord t)
    {
        var sb = new StringBuilder();
        foreach (var l in t.Links)
            sb.Append($"\n        <link point=\"{l.X},{l.Y}\" test=\"{(l.Test == "TLT_NOT_EQUALS" ? "NotEquals" : "Equals")}\" tile_set=\"{X(l.LinkSet)}\" " +
                      $"base_point_x=\"{l.BaseX}\" base_point_y=\"{l.BaseY}\" entry=\"{B(l.IsEntry)}\" blend_size=\"{l.BlendSize}\" no_offline_blend=\"true\"/>");
        foreach (var target in t.LinkTargets)
            sb.Append($"\n        <link_target point=\"{target.X},{target.Y}\" tile_set_1=\"{X(target.TileSet)}\" tile_set_2=\"\"/>");
        return sb.ToString();
    }

    /// <summary>Terry-style 16-hex-digit ids, deterministic per tile (re-running gives the same file names).</summary>
    private sealed class Ids(string seed)
    {
        private ulong _next = BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(seed))) & 0x0FFF_FFFF_FFFF_0000UL | 0x1000_0000_0000_0000UL;
        public string Next() => (_next++).ToString("x16", CultureInfo.InvariantCulture);
    }
}
