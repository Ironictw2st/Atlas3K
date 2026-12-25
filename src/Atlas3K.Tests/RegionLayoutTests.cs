using Atlas3K.Core.Campaign.AiPathfinding;
using Atlas3K.Formats.Esf;
using Atlas3K.Formats.Maps;

namespace Atlas3K.Tests;

/// <summary>map_data.esf with more than 511 regions: finding the layout, converting it, and the AI data built from it.</summary>
public class RegionLayoutTests
{
    private static string Vanilla => HlpSpdTests.VanillaMapDirs().FirstOrDefault(d => d.Contains("dlc07")) ?? "";

    [Fact]
    public void StockFilesReadAsNineBits()
    {
        foreach (var dir in HlpSpdTests.VanillaMapDirs())
        {
            var m = MapDataRegions.Read(Path.Combine(dir, "map_data.esf"));
            Assert.Equal((MapDataRegions.StockBits, 0), (m.RegionBits, m.BadHexes));
            Assert.Null(m.Problem);
            Assert.Null(m.ExtendedNote);
        }
    }

    [Fact]
    public void ConvertingThereAndBackGivesTheSameFile()
    {
        foreach (var dir in HlpSpdTests.VanillaMapDirs())
        {
            var stock = File.ReadAllBytes(Path.Combine(dir, "map_data.esf"));
            var wide = MapDataLayout.Convert(stock, 10);
            var a = MapDataRegions.Read(EsfTree.Read(stock));
            var b = MapDataRegions.Read(EsfTree.Read(wide.Bytes));
            Assert.Equal((10, 0), (b.RegionBits, b.BadHexes));
            Assert.NotNull(b.ExtendedNote);
            for (var h = 0; h < a.AreaMap.Length; h++)
                if (a.AreaMap[h] == 0xFFFF) Assert.Equal(0xFFFF, b.AreaMap[h]);
                else if (a.AreaOf(a.AreaMap[h]).HexCount != b.AreaOf(b.AreaMap[h]).HexCount) Assert.Fail($"{dir}: hex {h} changed its area");
            Assert.Equal(stock, MapDataLayout.Convert(wide.Bytes, 9).Bytes);
            Assert.Equal(0, MapDataLayout.Convert(wide.Bytes, 10).Changed);
        }
    }

    /// <summary>The AI routes do not depend on the layout; only the area numbers in hlp_data.esf do.</summary>
    [Fact]
    public void HlpOfBothLayoutsDiffersOnlyInAreaNumbers()
    {
        if (Vanilla == "") return;
        var ppd = PathfindingPpd.Read(Path.Combine(Vanilla, "pathfinding.ppd"));
        var stock = File.ReadAllBytes(Path.Combine(Vanilla, "map_data.esf"));
        HlpData Build(byte[] map) => HlpBuilder.Build(ppd, MapDataRegions.Read(EsfTree.Read(map)), new CampaignPathGrid.Settings(), 1);
        var nine = Build(stock).Nodes.SelectMany(n => n.Areas).ToDictionary(x => (int)x.AreaId);
        var ten = Build(MapDataLayout.Convert(stock, 10).Bytes).Nodes.SelectMany(n => n.Areas).ToDictionary(x => (int)x.AreaId);
        static int Wide(int key) => key & 0x1FF | key >> 9 << 10;
        Assert.Equal(nine.Keys.Select(Wide).Order(), ten.Keys.Order());
        foreach (var (key, a) in nine)
        {
            var b = ten[Wide(key)];
            Assert.Equal((a.CentreX, a.CentreY, a.A, a.B), (b.CentreX, b.CentreY, b.A, b.B));
            Assert.Equal(a.Transitions.Count, b.Transitions.Count);
        }
    }

    /// <summary>The 960-region test map (research/test512). Skipped when it has not been built.</summary>
    [Fact]
    public void AMapPast511RegionsIsRecognisedAndRefusesNineBits()
    {
        var file = Environment.GetEnvironmentVariable("ATLAS3K_TEST1K_MAPDATA");
        if (string.IsNullOrEmpty(file) || !File.Exists(file)) return;
        var bytes = File.ReadAllBytes(file);
        var m = MapDataRegions.Read(EsfTree.Read(bytes));
        Assert.Equal((10, 0), (m.RegionBits, m.BadHexes));
        Assert.True(m.Regions.Count > 511);
        Assert.Throws<InvalidDataException>(() => MapDataLayout.Convert(bytes, 9));
    }
}
