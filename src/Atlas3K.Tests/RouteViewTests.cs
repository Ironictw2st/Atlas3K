using Atlas3K.Core.Campaign.AiPathfinding;
using Atlas3K.Formats.Maps;

namespace Atlas3K.Tests;

/// <summary>route / ghost-roads (RouteFinder, RoadTracer) on the 190E map. Values cross-checked with
/// research/hlp_spd/route_view.py (2026-10-17, Dongping -> Kaiyang finding). Skipped when the data is missing.</summary>
public class RouteViewTests
{
    private const string Backups = @"Z:\Claude\TerryClone\output\backups";
    private static readonly string Ppd = Path.Combine(Backups, @"main190_bugfix_20261015_134630\wc\pathfinding.ppd");
    private const string Hex = @"Z:\Claude\TerryClone\research\main190\hex\map_pre_w1_20261017_134427.hex";
    private const string FixedHex = @"Z:\Claude\TerryClone\output\mapworker\roads_pass\p3.hex";

    private static bool Have(params string[] files) => files.All(File.Exists);

    private static ulong Cost(string from, string to, string hexPath, string? roadsFromHex, bool slotsFromHex)
    {
        var hex = MapHexFile.Read(hexPath);
        var ppd = PathfindingPpd.Read(Ppd);
        if (roadsFromHex is not null) RoadTracer.ApplyRoads(ppd, MapHexFile.Read(roadsFromHex));
        var regions = slotsFromHex ? null : MapDataRegions.Read(Path.Combine(Path.GetDirectoryName(Ppd)!, "map_data.esf"));
        var grid = new CampaignPathGrid(ppd, regions);
        List<int>? slots = null;
        if (slotsFromHex)
        {
            slots = [];
            for (var y = 0; y < hex.Height; y++)
            for (var x = 0; x < hex.Width; x++)
                if (hex.SlotAt(x, y) >= 0) slots.Add(y * hex.Width + x);
        }
        HashSet<int> Main(string key)
        {
            var s = new HashSet<int>();
            for (var y = 0; y < hex.Height; y++)
            for (var x = 0; x < hex.Width; x++)
                if (hex.SlotAt(x, y) == 0 && hex.RegionAt(x, y) == key) s.Add(y * hex.Width + x);
            return s;
        }
        var route = new RouteFinder(grid, slots).Find(Main(from), Main(to));
        Assert.NotNull(route);
        Assert.Equal(route!.Total, (ulong)route.Steps.Sum(s => (long)s.Cost));
        return route.Total;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DongpingKaiyang_LiveEastLoop_FixedSouthRoad(bool slotsFromHex)
    {
        if (!Have(Ppd, Hex, FixedHex)) return;
        // live: the south road is a ghost road (Dongping's main slot (970,756) has no edge to (970,755)) -> east loop
        Assert.Equal(8020UL, Cost("3k_main_dongjun_resource_1", "3k_main_langye_resource_1", Hex, null, slotsFromHex));
        // roads pass (curve_f16 + road_slot_link.py): the south road reaches the ppd
        Assert.Equal(4680UL, Cost("3k_main_dongjun_resource_1", "3k_main_langye_resource_1", Hex, FixedHex, slotsFromHex));
    }

    /// <summary>Same totals as route_view.py (gamepf grid + map.hex slots).</summary>
    [Theory]
    [InlineData("3k_main_luoyang_capital", "3k_main_yingchuan_capital", 5720UL)]
    [InlineData("3k_main_chengdu_capital", "3k_main_baxi_capital", 16960UL)]
    public void MatchesPythonOracle(string from, string to, ulong expected)
    {
        if (!Have(Ppd, Hex)) return;
        Assert.Equal(expected, Cost(from, to, Hex, null, slotsFromHex: true));
    }

    private const string Compare = @"Z:\Claude\TerryClone\output\mapworker\path_compare";

    /// <summary>The tracer reproduces CAIME's ppd roads exactly: road hexes AND edge masks (only the edges routes walk)
    /// of native builds and CA's vanilla ppd vs their input map.hex.</summary>
    [Theory]
    [InlineData(@"main190_bugfix_20261015_133235\hex\map.hex", @"main190_bugfix_20261015_133235\wc\pathfinding.ppd")]
    [InlineData(@"main190_bugfix_20261015_141454\hex\map.hex", @"main190_bugfix_20261015_141454\wc\pathfinding.ppd")]
    [InlineData(Compare + @"\in191\map.hex", Compare + @"\in191\pathfinding.ppd")]      // 17 Oct 19:15 build (pathfix)
    [InlineData(Compare + @"\invan\map.hex", Compare + @"\invan\pathfinding.ppd")]      // CA vanilla dlc07
    public void RoadTracer_MatchesBuiltPpd(string hexFile, string ppdFile)
    {
        string hexPath = Path.Combine(Backups, hexFile), ppdPath = Path.Combine(Backups, ppdFile);
        if (!Have(hexPath, ppdPath)) return;
        var hex = MapHexFile.Read(hexPath);
        var t = RoadTracer.Trace(hex);
        var ppd = PathfindingPpd.Read(ppdPath);
        var inPpd = ppd.Roads.SelectMany(r => r.Hexes).Select(h => h.Y * hex.Width + h.X).ToHashSet();
        var used = Enumerable.Range(0, t.Used.Length).Where(i => t.Used[i]).ToHashSet();
        Assert.True(inPpd.SetEquals(used), $"{hexFile}: ppd {inPpd.Count} road hexes, traced {used.Count}");
        var ppdMask = new byte[t.Used.Length];
        foreach (var (_, hs) in ppd.Roads)
            foreach (var (x, y, m) in hs) ppdMask[y * hex.Width + x] |= m;
        var walked = t.WalkedMasks();
        Assert.Equal(0, Enumerable.Range(0, walked.Length).Count(i => walked[i] != ppdMask[i]));
    }

    /// <summary>A painted cross-link no route walks is not a road: with full map.hex masks the preview made Wudu's
    /// capital -> resource 1 cost 5780; the built ppd (and the walked-edge preview) say 6180.</summary>
    [Fact]
    public void ApplyRoads_UsesWalkedEdges_LikeCaime()
    {
        string hexPath = Compare + @"\in191\map.hex", ppdPath = Compare + @"\in191\pathfinding.ppd";
        if (!Have(hexPath, ppdPath)) return;
        var hex = MapHexFile.Read(hexPath);
        var regions = MapDataRegions.Read(Compare + @"\in191\map_data.esf");
        HashSet<int> Main(string key)
        {
            var s = new HashSet<int>();
            for (var y = 0; y < hex.Height; y++)
            for (var x = 0; x < hex.Width; x++)
                if (hex.SlotAt(x, y) == 0 && hex.RegionAt(x, y) == key) s.Add(y * hex.Width + x);
            return s;
        }
        ulong Total(bool preview)
        {
            var ppd = PathfindingPpd.Read(ppdPath);
            if (preview) RoadTracer.ApplyRoads(ppd, hex);
            return new RouteFinder(new CampaignPathGrid(ppd, regions)).Find(Main("3k_main_wudu_capital"), Main("3k_main_wudu_resource_1"))!.Total;
        }
        Assert.Equal(6180UL, Total(false));
        Assert.Equal(Total(false), Total(true));
    }

    [Fact]
    public void GhostRoads_BeforeAndAfterRoadsPass()
    {
        if (!Have(Hex, FixedHex)) return;
        Assert.Equal(4869, RoadTracer.Trace(MapHexFile.Read(Hex)).GhostCount);
        Assert.Equal(601, RoadTracer.Trace(MapHexFile.Read(FixedHex)).GhostCount);
    }
}
