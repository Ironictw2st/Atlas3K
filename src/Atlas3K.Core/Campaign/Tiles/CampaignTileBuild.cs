using System.Buffers.Binary;
using System.Xml.Linq;
using Atlas3K.Core.Assets;
using Atlas3K.Core.Battle.Build;
using Atlas3K.Core.Battle.Build.Bmd;
using Atlas3K.Core.Battle.Build.Meshes;
using Atlas3K.Core.Campaign.Props;
using Atlas3K.Formats.Maps;
using Atlas3K.Formats.Packs;

namespace Atlas3K.Core.Campaign.Tiles;

/// <summary>
/// The native campaign tile build: what BOB's TerryTile (TileDatabaseType = campaign) writes for one Terry tile
/// project, without BOB. Checked against BOB on river_crossing_imperial/cross_1 decompiled (2026-10-13):
/// <list type="bullet">
/// <item>blend0.dds, river meshes and wsmodels: the battle steps (byte-identical), blend1.dds only with more than four
/// used channels;</item>
/// <item>normal.dds: the battle normal map without its top mip (byte-identical below it);</item>
/// <item>mesh / outfield_mesh: <see cref="CampaignTileMeshes"/> (identical but for BOB's uninitialised LOD quality
/// bytes);</item>
/// <item>hf_height_map: the mesh LOD 0 rasterised (1 LSB on 28 of 66,049 pixels);</item>
/// <item>bmd_data.bin: <see cref="GlobalPropsBuilder.BuildTileBody"/> (byte-identical);</item>
/// <item>the tile database entry: Terry's saved entry upgraded to TILE v7 / VARIATION v10 with the .terry's size,
/// mask, texture channels and links (BOB's own rewrite also forces requires_infield_lodding and takes the .terry's
/// normal_strength / no_offline_blend; this keeps the saved entry's).</item>
/// </list>
/// Not ported: masked tiles' skirts, link points in the hf influence map, custom meshes, and densities other than 128
/// (density-4 mountain tiles: BOB decimates their mesh LODs instead of the fixed grids).
/// </summary>
public static class CampaignTileBuild
{
    public sealed record Result(string OutTileDir, string DatabaseEntry, IReadOnlyList<string> Files, IReadOnlyList<string> Notes);

    /// <param name="kitRoot">kit holding raw_data/terrain/tiles/campaign/&lt;set&gt;/&lt;name&gt; and the saved entry in
    /// working_data/.../_tile_database/tiles (as the decompiler writes them)</param>
    /// <param name="outRoot">output root mirroring working_data (terrain/tiles/campaign/&lt;set&gt;/&lt;name&gt;, and the
    /// entry under terrain/tiles/campaign/_tile_database/tiles)</param>
    public static Result Build(string kitRoot, string set, string name, string outRoot, string gameDataDir, ModelLibrary? models = null)
    {
        var rel = $"terrain/tiles/campaign/{set}/{name}";
        var source = Path.Combine(kitRoot, "raw_data", rel);
        var outTile = Path.Combine(outRoot, rel);
        Directory.CreateDirectory(outTile);
        var notes = new List<string>();
        var files = new List<string>();
        var ctx = new BattleBuildContext(kitRoot, name, outRoot)
        {
            SourceTileDir = source, OutTileDir = outTile, TileGeometryDir = rel, GameDataDir = gameDataDir,
        };
        var project = TerryTileProject.Load(ctx.TerryFile);
        if (project.Masked) notes.Add("masked tile: the per-cell skirts of masked tiles are not ported (outer skirts only)");
        if (project.TriangleDensity != 128) notes.Add($"triangle_density {project.TriangleDensity}: only 128 is checked against BOB");
        void Log(string s) { }

        new BattleBlendStep().Run(ctx, Log);
        var used = BattleTileDbStep.UsedBlendChannels(source);
        if (used.Count(u => u) <= 4 && File.Exists(Path.Combine(outTile, "blend1.dds"))) File.Delete(Path.Combine(outTile, "blend1.dds"));
        new BattleTileNormalStep().Run(ctx, Log);
        var normal = Path.Combine(outTile, "normal.dds");
        if (File.Exists(normal)) File.WriteAllBytes(normal, DropTopMip(File.ReadAllBytes(normal)));
        new BattleRiverMeshStep().Run(ctx, Log);

        File.WriteAllBytes(Path.Combine(outTile, "outfield_mesh.rigid_model_v2"), CampaignTileMeshes.Build(project, BattleTileMeshBuilder.Mode.Outfield));
        File.WriteAllBytes(Path.Combine(outTile, "mesh.rigid_model_v2"), CampaignTileMeshes.Build(project, BattleTileMeshBuilder.Mode.Mesh));
        File.WriteAllBytes(Path.Combine(outTile, "hf_height_map.compressed_map"), CampaignTileMeshes.HfMap(project, BattleTileMeshBuilder.Mode.Mesh, 0));

        // bmd_data.bin from the project's layers (the .terry's ECLayerFile entities)
        var packs = PackSet.OpenVanilla(gameDataDir);
        models ??= new ModelLibrary(AssetSource.ForGame(gameDataDir));
        var builder = new GlobalPropsBuilder(packs, project.TilesWide * 128, project.TilesHigh * 128);
        var catalog = BmdMetaCatalog.FromKit(Path.Combine(kitRoot, "raw_data"), campaign: true);
        var layers = Directory.GetFiles(source, "*.layer");
        if (layers.Length > 1) notes.Add($"{layers.Length} layers: only {Path.GetFileName(layers[0])} is exported");
        if (layers.Length > 0)
        {
            var lib = models;
            var bmd = builder.BuildTileBody(name, layers[0], catalog.Types, catalog.Checksum,
                path => lib.Load(path)?.Lods.SelectMany(l => l).Any(m => m.TerrainOffset > 0) == true ? "BHM_CUSTOM_VERTEX_OFFSETTING" : null);
            // BOB writes no bmd_data.bin for a tile without objects (vanilla mountains_temperate/4x3 has none)
            if (Atlas3K.Formats.Props.BmdBody.Parse(bmd) is var parsed && parsed.Props.Count + parsed.Vfx.Count + parsed.PointLights.Count
                + parsed.CompositeScenes.Count + parsed.Sounds.Count + parsed.LightProbes.Count + parsed.PolyMeshes.Count > 0)
                File.WriteAllBytes(Path.Combine(outTile, "bmd_data.bin"), bmd);
            else if (File.Exists(Path.Combine(outTile, "bmd_data.bin"))) File.Delete(Path.Combine(outTile, "bmd_data.bin"));
        }
        notes.AddRange(builder.Notes);

        // the database entry
        var savedPath = Path.Combine(kitRoot, TileDecompiler.DatabaseRoot, $"{set}_{name}.bin");
        var original = Path.Combine(source, name + TileDecompiler.OriginalEntrySuffix);
        var basis = File.Exists(original) ? original : savedPath;
        if (!File.Exists(basis)) throw new FileNotFoundException($"no saved tile database entry for {set}/{name} ({savedPath})");
        var entry = CampaignTileRecord.Read(File.ReadAllBytes(basis));
        ApplyTerry(entry, ctx.TerryFile, set, name);
        var entryPath = Path.Combine(outRoot, "terrain", "tiles", "campaign", "_tile_database", "tiles", entry.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(entryPath)!);
        File.WriteAllBytes(entryPath, entry.ToBytes());
        files.AddRange(Directory.GetFiles(outTile).Select(Path.GetFileName)!);
        return new Result(outTile, entryPath, files, notes);
    }

    /// <summary>A DDS without its largest mip: header width/height halved, mip count − 1, linear size / 4.</summary>
    public static byte[] DropTopMip(byte[] dds)
    {
        var h = BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(12));
        var w = BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(16));
        var linear = BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(20));
        var mips = BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(28));
        if (mips <= 1) return dds;
        var top = Math.Max(1, (w + 3) / 4) * Math.Max(1, (h + 3) / 4) * 16;
        var result = new byte[dds.Length - top];
        dds.AsSpan(0, 128).CopyTo(result);
        dds.AsSpan(128 + top).CopyTo(result.AsSpan(128));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(12), Math.Max(1, h / 2));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(16), Math.Max(1, w / 2));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(20), linear / 4);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(28), mips - 1);
        return result;
    }

    /// <summary>The .terry's tile fields into the entry, as BOB's TerryTile rewrite: TILE v7 / VARIATION v10 (u8 colours),
    /// size, mask, the used texture channels compacted in order, links and link targets from &lt;cells&gt;.</summary>
    public static void ApplyTerry(CampaignTileRecord entry, string terryFile, string set, string name)
    {
        var doc = XDocument.Load(terryFile);
        var data = doc.Descendants("pc").First(e => (string?)e.Attribute("type") == "QTU::ProjectTileWithVista").Element("data")!;
        var inner = data.Element("data")!;
        var size = ((string?)data.Attribute("size") ?? "1x1").Split('x');
        entry.Version = 7;
        entry.Name = name;
        entry.TileSet = set;
        entry.Width = int.Parse(size[0]);
        entry.Height = int.Parse(size[1]);
        var cells = data.Element("cells");
        entry.Mask = cells?.Element("mask")?.Value.Trim() ?? "";
        entry.Nogo = cells?.Element("nogo")?.Value.Trim() ?? "";
        var v = entry.Variations[0];
        v.Version = 10;
        v.Name = name;
        v.Location = $"terrain\\tiles\\campaign\\{set}\\{name}\\";
        var used = BattleTileDbStep.UsedBlendChannels(Path.GetDirectoryName(terryFile)!);
        var channels = Enumerable.Range(0, 8).Where(c => used[c]).Select(c => (string?)inner.Attribute($"texture_channel_{c}") ?? "").ToList();
        v.TextureSet = Enumerable.Range(0, 8).Select(k => k < channels.Count ? channels[k] : "").ToArray();
        if (cells is not null)
        {
            static (int, int) P(XElement e) => (int.Parse(((string?)e.Attribute("point") ?? "0,0").Split(',')[0]), int.Parse(((string?)e.Attribute("point") ?? "0,0").Split(',')[1]));
            static byte B(XElement e, string a) => (string?)e.Attribute(a) == "true" ? (byte)1 : (byte)0;
            var oldLinks = entry.Links.ToList();
            entry.Links.Clear();
            foreach (var l in cells.Elements("link"))
            {
                var (x, y) = P(l);
                var set2 = (string?)l.Attribute("tile_set") ?? "";
                var old = oldLinks.FirstOrDefault(o => (o.X, o.Y, o.LinkSet) == (x, y, set2));
                entry.Links.Add(new CampaignTileRecord.Link(set2, x, y, int.Parse((string?)l.Attribute("base_point_x") ?? "0"),
                    int.Parse((string?)l.Attribute("base_point_y") ?? "0"), B(l, "entry"), [],
                    uint.Parse((string?)l.Attribute("blend_size") ?? "1"),
                    old?.NoOfflineBlend ?? B(l, "no_offline_blend"),       // the saved entry's flag (the decompiler turns it on in the .terry)
                    (string?)l.Attribute("test") == "NotEquals" ? "TLT_NOT_EQUALS" : "TLT_EQUALS"));
            }
            entry.LinkTargets.Clear();
            foreach (var t in cells.Elements("link_target"))
            {
                var (x, y) = P(t);
                entry.LinkTargets.Add(new CampaignTileRecord.LinkTarget((string?)t.Attribute("tile_set_1") ?? "", x, y));
            }
        }
    }
}
