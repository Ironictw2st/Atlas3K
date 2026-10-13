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
