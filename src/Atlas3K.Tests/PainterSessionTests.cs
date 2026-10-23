using Atlas3K.Core;
using Atlas3K.Core.Editing;
using Atlas3K.Core.Exporters;
using Atlas3K.Core.Operations;
using Atlas3K.Formats.Maps;
using Atlas3K.Formats.Trees;

namespace Atlas3K.Tests;

/// <summary>Terrain painter: session save/open, the sea-height brush on the half-resolution sea raster, and the kit round trip.</summary>
public class PainterSessionTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "a3k_painter_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>64x48 lf terrain with a 32x24 sea raster (half resolution, like the game's).</summary>
    private static TerrainData Terrain()
    {
        var land = new Raster<ushort>(64, 48);
        var sea = new Raster<ushort>(32, 24);
        var group = new Raster<byte>(64, 48);
        var extra = new Raster<byte>(64, 48);
        for (var y = 0; y < 48; y++)
            for (var x = 0; x < 64; x++)
            {
                land[x, y] = (ushort)(12000 + x * 50 + y * 7);
                group[x, y] = (byte)((x / 8 + y / 8) % 5);
                extra[x, y] = (byte)((x + y) % 4);
            }
        Array.Fill(sea.Data, (ushort)14000);
        return new TerrainData(land, sea, group, extra, TextureArrays.Empty, new WorldCoords(10.5f, 7.25f));
    }

    private static CampaignTreeList Trees()
    {
        var list = new CampaignTreeList { WorldWidth = 10.5f, WorldHeight = 7.25f };
        var type = new TreeType { Name = "temperate_tree_katsura_medium_1" };
        type.Instances.Add(new TreeInstance { X = 1.5f, Y = 0.25f, Z = 2.5f, Variant = 3, Seasons = [0, 1] });
        type.Instances.Add(new TreeInstance { X = 4f, Y = 0.5f, Z = 6f, Flag = 1, Seasons = [CampaignTreeList.NoSeason] });
        list.Types.Add(type);
        return list;
    }

    [Fact]
    public void Session_SaveOpen_RoundTripsEverything_AndKeepsABackup()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "m" + PainterSession.Extension);
        var t = Terrain();
        var trees = Trees();
        var log = new TreeEditLog();
        log.Add(1.5f, 2.5f);
        log.Add(4f, 6f);
        var pending = new PendingExpansion();
        pending.Restore(new HexPadding(2, 0, 3, 1), 1.25, 0.5, 11.75f, 7.5f);

        PainterSession.Save(path, "testmap", t, trees, log, pending);
        Assert.False(File.Exists(PainterSession.BackupPath(path)));
        var first = File.ReadAllBytes(path);

        var loaded = PainterSession.Load(path, TextureArrays.Empty);
        Assert.Equal("testmap", loaded.Header.MapName);
        Assert.Equal(t.Height.Data, loaded.Terrain.Height.Data);
        Assert.Equal((32, 24), (loaded.Terrain.SeaHeight.Width, loaded.Terrain.SeaHeight.Height));
        Assert.Equal(t.SeaHeight.Data, loaded.Terrain.SeaHeight.Data);
        Assert.Equal(t.BlendGroup.Data, loaded.Terrain.BlendGroup.Data);
        Assert.Equal(t.BlendExtra.Data, loaded.Terrain.BlendExtra.Data);
        Assert.Equal(t.Coords, loaded.Terrain.Coords);
        Assert.Equal(trees.ToBytes(), loaded.Trees!.ToBytes());

        var log2 = new TreeEditLog();
        log2.Add(9, 9);
        var pending2 = new PendingExpansion();
        PainterSession.Restore(loaded.Header, log2, pending2);
        Assert.Equal(log.Points, log2.Points);
        Assert.Equal(pending.Padding, pending2.Padding);
        Assert.Equal((1.25, 0.5, 11.75f, 7.5f), (pending2.ShiftX, pending2.ShiftZ, pending2.NewWorldWidth, pending2.NewWorldHeight));

        // a second save replaces the file and keeps the first one as the .bak
        t.SeaHeight[3, 4] = 15000;
        PainterSession.Save(path, "testmap", t, null, new TreeEditLog(), new PendingExpansion());
        Assert.Equal(first, File.ReadAllBytes(PainterSession.BackupPath(path)));
        var again = PainterSession.Load(path, TextureArrays.Empty);
        Assert.Equal(15000, again.Terrain.SeaHeight[3, 4]);
        Assert.Null(again.Trees);
        Assert.Empty(again.Header.TreeLog);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Session_Open_RejectsAFileThatIsNotASession()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "bad" + PainterSession.Extension);
        using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create)) zip.CreateEntry("x.txt");
        Assert.Throws<InvalidDataException>(() => PainterSession.Load(path, TextureArrays.Empty));
    }

    [Fact]
    public void SeaBrush_SetValue_EditsOnlyTheHalfResSeaRaster_AndUndoes()
    {
        var t = Terrain();
        var land = (ushort[])t.Height.Data.Clone();
        var brush = new RasterHeightBrush { Target = PainterHeightTarget.Sea, Mode = KitHeightMode.SetValue, Value = KitTerrainEditSession.SeaLevel,
                                            Radius = 8, Strength = 1, Softness = 0 };
        brush.Begin(t, 32, 24);
        var rect = brush.Dab(32, 24);
        var undo = brush.End();

        Assert.Equal(KitTerrainEditSession.SeaLevel, t.SeaHeight[16, 12]);
        Assert.Equal(KitTerrainEditSession.SeaLevel, t.SeaAt(32, 24));
        // radius 8 lf px = 4 sea px: a sea pixel 6 away is untouched
        Assert.Equal(14000, t.SeaHeight[22, 12]);
        Assert.Equal(land, t.Height.Data);
        // the reported rectangle is in lf pixels and covers the changed sea pixels
        Assert.True(rect.X0 <= 24 && rect.X1 >= 40 && rect.Y0 <= 16 && rect.Y1 >= 32 && rect.X1 < 64 && rect.Y1 < 48, rect.ToString());

        undo!.Undo();
        Assert.All(t.SeaHeight.Data, v => Assert.Equal(14000, v));
        undo.Redo();
        Assert.Equal(KitTerrainEditSession.SeaLevel, t.SeaHeight[16, 12]);
    }

    [Theory]
    [InlineData(KitHeightMode.Raise)]
    [InlineData(KitHeightMode.Lower)]
    public void SeaBrush_RaiseLower_MovesTheWaterSurface(KitHeightMode mode)
    {
        var t = Terrain();
        var brush = new RasterHeightBrush { Target = PainterHeightTarget.Sea, Mode = mode, Radius = 10, Strength = 1 };
        brush.Begin(t, 20, 20);
        brush.Dab(20, 20);
        Assert.NotNull(brush.End());
        Assert.Equal(mode == KitHeightMode.Raise, t.SeaHeight[10, 10] > 14000);
        Assert.NotEqual(14000, t.SeaHeight[10, 10]);
    }

    [Fact]
    public void LandTarget_SetValue_EditsLandOnly()
    {
        var t = Terrain();
        var brush = new RasterHeightBrush { Target = PainterHeightTarget.Land, Mode = KitHeightMode.SetValue, Value = 20000, Radius = 5, Strength = 1 };
        brush.Begin(t, 10, 10);
        brush.Dab(10, 10);
        brush.End();
        Assert.Equal(20000, t.Height[10, 10]);
        Assert.All(t.SeaHeight.Data, v => Assert.Equal(14000, v));
    }

    /// <summary>A minimal campaign kit folder: .terry with the three terrain maps and their TIFs.</summary>
    private static ProjectPaths Kit(string root, TerrainData t)
    {
        var paths = new ProjectPaths { AssemblyKitRoot = root, MapName = "tmap", OutputRoot = Path.Combine(root, "out") };
        var dir = paths.AkTerrainDir;
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "tmap.terry"),
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <project>
              <pc type="QTU::TerrainMap"><data type="LowFrequencyHeight" size="64x48"/><pc type="QTU::TerrainMapLayer"><data id="101"/></pc></pc>
              <pc type="QTU::TerrainMap"><data type="LowFrequencyHeightSea" size="32x24"/><pc type="QTU::TerrainMapLayer"><data id="102"/></pc></pc>
              <pc type="QTU::TerrainMap"><data type="BlendCampaign" size="64x48"/><pc type="QTU::TerrainMapLayer"><data id="103"/></pc></pc>
            </project>
            """);
        TiffMap.WriteGray16(Path.Combine(dir, "tmap.height.101.tif"), new Raster<ushort>(64, 48));
        TiffMap.WriteGray16(Path.Combine(dir, "tmap.sea_height.102.tif"), new Raster<ushort>(32, 24));
        var palette = new TiffMap.Palette(new ushort[256], new ushort[256], new ushort[256]);
        for (var i = 0; i < 256; i++) palette.R[i] = (ushort)(i * 257);
        TiffMap.WritePalette8(Path.Combine(dir, "tmap.blend.103.tif"), new Raster<byte>(64, 48), palette, lzw: true);
        return paths;
    }

    [Fact]
    public void AkExport_WritesTheEditedSea_AndOpensBack()
    {
        var root = TempDir();
        var t = Terrain();
        var paths = Kit(root, t);
        var brush = new RasterHeightBrush { Target = PainterHeightTarget.Sea, Mode = KitHeightMode.SetValue, Value = 16000, Radius = 12, Strength = 1 };
        brush.Begin(t, 40, 20);
        brush.Dab(40, 20);
        brush.End();

        var target = Path.Combine(root, "export");
        new AkExporter(paths).Export(t, new PendingExpansion(), target);
        var (height, sea, group) = PainterSession.ReadAkTerrain(target, "tmap");
        Assert.Equal(t.SeaHeight.Data, sea.Data);
        Assert.Equal(16000, sea[20, 10]);
        Assert.Equal(t.Height.Data, height.Data);
        Assert.Equal(t.BlendGroup.Data, group.Data);
        // the kit itself was only read
        Assert.All(TiffMap.ReadGray16(Path.Combine(paths.AkTerrainDir, "tmap.sea_height.102.tif")).Data, v => Assert.Equal(0, v));
    }
}
