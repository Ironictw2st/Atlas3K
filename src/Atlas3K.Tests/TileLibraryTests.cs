using Atlas3K.Core;
using Atlas3K.Core.Assets;
using Atlas3K.Core.Campaign.Tiles;
using Atlas3K.Core.Campaign.TileMapCheck;
using Atlas3K.Core.Rendering;
using Atlas3K.Formats.Maps;

namespace Atlas3K.Tests;

/// <summary>The campaign tile library: one compiled tile folder read into tile space, and its preview.</summary>
public class TileLibraryTests
{
    private static readonly ProjectPaths Paths = TestKits.VanillaPaths;
    private static readonly Lazy<ModelLibrary?> Library = new(() => Directory.Exists(Paths.GameDataDir) ? ModelLibrary.ForGame(Paths) : null);
    private static readonly Lazy<CampaignTileDatabase?> Db = new(() =>
    {
        try { return TileMapValidator.LoadDatabase(Paths); } catch (Exception) { return null; }
    });

    [Fact]
    public void NormaliseFolder_AcceptsShortAndPackForms()
    {
        Assert.Equal("terrain/tiles/campaign/river/a", TileContent.NormaliseFolder("river/a"));
        Assert.Equal("terrain/tiles/campaign/river/a", TileContent.NormaliseFolder(@"terrain\tiles\campaign\river\a\"));
    }

    [Fact]
    public void Crossing_LoadsGroundPropsAndRiver()
    {
        if (Library.Value is not { } lib || Db.Value is not { } db) return;
        var t = TileContent.Load(lib.Source, "river_crossing_imperial/cross_1", db, 64);
        Assert.NotNull(t.Tile);
        Assert.Equal((2, 2), (t.Width, t.Height));
        Assert.Equal((257, 257), (t.HfWidth, t.HfHeight));
        Assert.InRange(t.Hf!.Min(), -2.01f, -1.99f);  // header lo / hi: −2 … 0.3
        Assert.InRange(t.Hf!.Max(), 0.29f, 0.31f);
        Assert.Equal(["climate", "imperial_road", "arid_1"], t.Layers.Take(3));
        Assert.NotNull(t.Blend0);
        Assert.NotNull(t.RiverMesh);
        Assert.Equal(29, t.Props.Count);
        // bmd props: 32 units per cell, ×4 into tile space: everything on the 256 × 256 tile.
        Assert.All(t.Props, p => Assert.InRange(p.Local.M41, -20, 276));
        Assert.All(t.Props, p => Assert.InRange(p.Local.M43, -20, 276));
        Assert.Contains(t.Props, p => p.Path.Contains("bridge_large"));
        Assert.Empty(t.Problems);
    }

    [Fact]
    public void MaskedTile_GroundOnlyOnValidSubtiles()
    {
        if (Library.Value is not { } lib || Db.Value is not { } db) return;
        var t = TileContent.Load(lib.Source, "blockout_cliff/long_curve1", db, 64);
        Assert.Equal("000011001111111100110000", t.Tile!.Mask);
        Assert.NotNull(t.CustomMesh);
        var ground = TileScene.GroundMesh(t);
        // 12 of 24 sub-tiles are valid: about half the quads of the full grid.
        var full = TileScene.GroundMesh(t, masked: false);
        Assert.InRange(ground.Indices.Length / (double)full.Indices.Length, 0.45, 0.55);
    }

    [Fact]
    public void Preview_RendersSomething()
    {
        if (Library.Value is not { } lib || Db.Value is not { } db) return;
        var t = TileContent.Load(lib.Source, "roads_imperial/junction1_a", db, 128);
        var meshes = TileScene.Build(t, lib, TileScene.LoadArrays(Paths, lib), new TileSceneOptions(GroundTexture: 64));
        Assert.Contains(meshes, m => m.Kind == "ground");
        var rgba = ModelPreview.Render(meshes.Select(m => new ModelPreview.Item(m.Render, m.Texture, m.Colour, m.ClipBelowY)).ToList(),
            new ModelPreview.Options(64));
        var covered = Enumerable.Range(0, 64 * 64).Count(i => rgba[i * 4] != 0x26 || rgba[i * 4 + 1] != 0x26);
        Assert.True(covered > 64 * 64 / 8, $"only {covered} pixels drawn");
    }
}

public class TileDecompilerTests
{
    private static readonly ProjectPaths Paths = TestKits.VanillaPaths;

    /// <summary>A vanilla crossing back to a Terry tile project: maps sized (W+2)·D, the hf in the Height map's
    /// crop, a layer with every prop, links in the cells and the database entry under the new name.</summary>
    [Fact]
    public void Crossing_DecompilesToTerryProject()
    {
        if (!Directory.Exists(Paths.GameDataDir)) return;
        var lib = ModelLibrary.ForGame(Paths);
        CampaignTileDatabase db;
        try { db = TileMapValidator.LoadDatabase(Paths); } catch (Exception) { return; }
        var kit = Directory.CreateTempSubdirectory("a3k_decompile").FullName;
        try
        {
            var r = TileDecompiler.Decompile(lib.Source, "river_crossing_imperial/cross_1", kit, db, "river_crossing_imperial", "copy_1");
            var project = Atlas3K.Core.Battle.Build.Meshes.TerryTileProject.Load(r.TerryFile);
            Assert.Equal((2, 128), (project.TilesWide, project.TriangleDensity));
            var field = project.HeightField(out var fw, out var fh);
            Assert.Equal((257, 257), (fw, fh));
            var original = TileContent.Load(lib.Source, "river_crossing_imperial/cross_1", db, 16);
            // the Height map holds hf / influence (BOB multiplies it back in)
            for (var i = 0; i < field.Length; i += 997)
            {
                var inf = Atlas3K.Core.Battle.Build.Bmd.HfInfluenceMap.Value(i % fw + 1, i / fw + 1, 128, 2, 2);
                if (inf > 0.05f) Assert.Equal(original.Hf![i], field[i] * inf, 3);
            }
            var layer = File.ReadAllText(Directory.GetFiles(r.ProjectDir, "*.layer").Single());
            Assert.Equal(29, System.Text.RegularExpressions.Regex.Matches(layer, "<ECPropMesh/>").Count);
            var terry = File.ReadAllText(r.TerryFile);
            Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(terry, "<link ").Count);
            Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(terry, "<link_target ").Count);
            var entry = CampaignTileRecord.Read(File.ReadAllBytes(r.DatabaseEntry));
            Assert.Equal(("copy_1", "river_crossing_imperial"), (entry.Name, entry.TileSet));
            Assert.Equal(@"terrain\tiles\campaign\river_crossing_imperial\copy_1\", entry.Variations[0].Location);
            Assert.Equal(4, entry.Links.Count);
        }
        finally { Directory.Delete(kit, true); }
    }
}

public class CampaignTileBuildTests
{
    private static readonly ProjectPaths Paths = TestKits.VanillaPaths;
    private const string SteamKit = @"C:\Program Files (x86)\Steam\steamapps\common\Total War THREE KINGDOMS\assembly_kit";

    /// <summary>Decompile a vanilla crossing and build it natively: the campaign mesh layout (3 LODs of 9×9 / 5×5 / 3×3
    /// grids + skirts, as vanilla), every prop in bmd_data.bin and the links in a TILE v7 entry.</summary>
    [Fact]
    public void DecompiledCrossing_BuildsNatively()
    {
        if (!Directory.Exists(Paths.GameDataDir) || !File.Exists(Path.Combine(SteamKit, "binaries", "AMDCompress_MT_DLL.dll"))) return;
        var lib = ModelLibrary.ForGame(Paths);
        CampaignTileDatabase db;
        try { db = TileMapValidator.LoadDatabase(Paths); } catch (Exception) { return; }
        var kit = Directory.CreateTempSubdirectory("a3k_native_kit").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(kit, "binaries"));
            File.Copy(Path.Combine(SteamKit, "binaries", "AMDCompress_MT_DLL.dll"), Path.Combine(kit, "binaries", "AMDCompress_MT_DLL.dll"));
            Directory.CreateDirectory(Path.Combine(kit, "raw_data", "db"));
            foreach (var t in new[] { "bmd_layer_groups.xml", "bmd_export_types.xml" })
                File.Copy(Path.Combine(SteamKit, "raw_data", "db", t), Path.Combine(kit, "raw_data", "db", t));
            TileDecompiler.Decompile(lib.Source, "river_crossing_imperial/cross_1", kit, db, "river_crossing_imperial", "native_1");
            var outRoot = Path.Combine(kit, "out");
            var r = CampaignTileBuild.Build(kit, "river_crossing_imperial", "native_1", outRoot, Paths.GameDataDir, lib);
            var mesh = Atlas3K.Formats.Models.RigidModel.Read(File.ReadAllBytes(Path.Combine(r.OutTileDir, "mesh.rigid_model_v2")));
            Assert.Equal([117, 45, 21], mesh.Lods.Select(l => l.Meshes[0].VertexCount));
            var vanilla = Atlas3K.Formats.Models.RigidModel.Read(lib.Source.Read("terrain/tiles/campaign/river_crossing_imperial/cross_1/mesh.rigid_model_v2"));
            Assert.Equal(vanilla.Lods.Select(l => l.Meshes[0].Indices.Length), mesh.Lods.Select(l => l.Meshes[0].Indices.Length));
            var bmd = Atlas3K.Formats.Props.GlobalProps.ReadBody(File.ReadAllBytes(Path.Combine(r.OutTileDir, "bmd_data.bin")));
            Assert.Equal(29, bmd.Props.Count);
            Assert.All(bmd.Props, p => Assert.Equal("BHM_ABSOLUTE", p.HeightMode));
            var entry = CampaignTileRecord.Read(File.ReadAllBytes(r.DatabaseEntry));
            Assert.Equal((7, 10, 4, 4), (entry.Version, (int)entry.Variations[0].Version, entry.Links.Count, entry.LinkTargets.Count));
            Assert.All(entry.Links, l => Assert.Equal(0, l.NoOfflineBlend));
            Assert.True(File.Exists(Path.Combine(r.OutTileDir, "normal.dds")));
            Assert.False(File.Exists(Path.Combine(r.OutTileDir, "blend1.dds")));
        }
        finally
        {
            try { Directory.Delete(kit, true); } catch (UnauthorizedAccessException) { /* the AMD compressor DLL stays loaded */ }
        }
    }
}
