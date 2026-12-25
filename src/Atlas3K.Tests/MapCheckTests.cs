using System.Text;
using Atlas3K.Core;
using Atlas3K.Core.Audit;
using Atlas3K.Core.Campaign.TileMapCheck;

namespace Atlas3K.Tests;

/// <summary>The map.hex check and repairs, and the comparison with the tile map, on a small map made in memory.</summary>
public class MapCheckTests
{
    private const int W = 12, H = 12, Plain = 0, Water = 1;

    /// <summary>A map.hex of land region b (columns 0-7) and sea region s (columns 9-11), with a cliff column between them.</summary>
    private static LogicMap Coast(params string[] landRegions)
    {
        if (landRegions.Length == 0) landRegions = ["b"];
        var m = new MemoryStream();
        void Int(int v) => m.Write(BitConverter.GetBytes(v));
        void Text(string s) { Int(Encoding.UTF8.GetByteCount(s)); m.Write(Encoding.UTF8.GetBytes(s)); }
        void Texts(params string[] l) { Int(l.Length); foreach (var s in l) Text(s); }
        m.Write(new byte[16]);
        Text("CAIME");
        Text("test_map");
        Texts(landRegions);
        Texts("s");
        Texts("plain");
        Texts("water");
        Texts("temperate");
        Texts();
        Texts();
        Int(landRegions.Length);
        for (var i = 0; i < landRegions.Length; i++) Int(100 + i);
        Int(1);
        Int(200);
        Int(W);
        Int(H);
        m.Write(new byte[W * H * 16 + 4]);
        var map = new LogicMap(m.ToArray());
        for (var i = 0; i < map.N; i++)
        {
            var c = i % W;
            map.Terr[i] = c < 8 ? LogicMap.Land : c == 8 ? LogicMap.Cliff : LogicMap.Sea;
            map.Region[i] = c <= 8 ? 0 : landRegions.Length;
            map.Slot[i] = -1;
            map.Ground[i] = c <= 8 ? Plain : Water;
            map.Climate[i] = 0;
        }
        return new LogicMap(map.ToBytes());
    }

    private static int At(int c, int r) => r * W + c;
    private static int Count(LogicMap m, string code) => new MapCheck(m).Check().Single(f => f.Code == code).Count;

    /// <summary>Joins hexes of one column, south to north.</summary>
    private static void Column(int[] edges, int c, int from, int to)
    {
        for (var r = from; r < to; r++) { edges[At(c, r)] |= 1; edges[At(c, r + 1)] |= 1 << 3; }
    }

    [Fact]
    public void SavingKeepsEveryByteAndFieldsSurvive()
    {
        var map = Coast();
        Assert.Equal(map.ToBytes(), new LogicMap(map.ToBytes()).ToBytes());
        map.Slot[At(3, 3)] = 0;
        map.Trade[At(3, 3)] = 0b101101;
        map.Road[At(4, 4)] = 0b110011;
        var read = new LogicMap(map.ToBytes());
        Assert.Equal(0, read.Slot[At(3, 3)]);
        Assert.Equal(0b101101, read.Trade[At(3, 3)]);
        Assert.Equal(0b110011, read.Road[At(4, 4)]);
        Assert.Throws<InvalidDataException>(() => new LogicMap(new byte[40]));
    }

    [Fact]
    public void HalfRoadIsJoinedOrCut()
    {
        var map = Coast();
        Column(map.Road, 3, 2, 5);
        map.Road[At(3, 4)] &= ~(1 << 3);            // 3 -> 4 is missing its other half
        map.Road[At(3, 5)] |= 1;                    // 5 -> 6: no road there
        Assert.Equal(2, Count(map, "D4"));
        Assert.Equal([("D4", 2)], new MapCheck(map).Fix("D4").Repairs);
        Assert.Equal(0, Count(map, "D4"));
        Assert.Equal(1 | 1 << 3, map.Road[At(3, 4)]);
        Assert.Equal(1 << 3, map.Road[At(3, 5)]);
    }

    [Fact]
    public void RiverMouthIsNotAGap()
    {
        var map = Coast();
        var shore = At(8, 5);
        map.Terr[shore] = LogicMap.Beach;
        var toSea = Enumerable.Range(0, 6).First(d => map.Nb[shore * 6 + d] is >= 0 and var j && map.Terr[j] == LogicMap.Sea);
        map.River[shore] = 1 << toSea;
        Assert.Equal(0, Count(map, "D5"));
        map.River[At(3, 3)] = 1;                    // inland it is one
        Assert.Equal(1, Count(map, "D5"));
    }

    [Fact]
    public void FixAllLeavesClosedRoadsAndRegionOrderAlone()
    {
        var map = Coast("b", "a");
        Column(map.Road, 3, 2, 5);
        map.Imp[At(3, 3)] = 1;
        map.Ground[At(5, 5)] = -1;
        var result = new MapCheck(map).FixAll();
        Assert.Contains(result.Repairs, r => r.Code == "E3");
        Assert.Equal(1, map.Imp[At(3, 3)]);
        Assert.Equal(["b", "a"], map.LandRegions);
        Assert.Empty(result.Painted);

        new MapCheck(map).Fix("B11");
        var sorted = new LogicMap(map.ToBytes());
        Assert.Equal(["a", "b"], sorted.LandRegions);
        Assert.Equal("b", sorted.RegionName(sorted.Region[At(3, 3)]));
        Assert.Throws<ArgumentException>(() => new MapCheck(map).Fix("X1"));
    }

    [Fact]
    public void RepairReportsHexesTheTileMapHasToFollow()
    {
        var map = Coast();
        map.River[At(10, 5)] = 1;
        map.River[At(10, 6)] = 1 << 3;
        Assert.Equal([At(10, 5), At(10, 6)], new MapCheck(map).Fix("D3").Painted);
    }

    [Fact]
    public void SaveIsUndoneAndForeignChangesAreKept()
    {
        var dir = Directory.CreateTempSubdirectory("a3k_mapcheck").FullName;
        try
        {
            var path = Path.Combine(dir, "map.hex");
            var original = Coast().ToBytes();
            File.WriteAllBytes(path, original);
            var file = new MapHexEditor(new ProjectPaths { OutputRoot = Path.Combine(dir, "out") }, path);
            file.Map.Imp[At(2, 2)] = 1;
            file.Save("test");
            Assert.Equal(1, LogicMap.Read(path).Imp[At(2, 2)]);
            Assert.Equal("test", file.Undo()!.Label);
            Assert.Equal(original, File.ReadAllBytes(path));

            File.WriteAllBytes(path, Coast("b", "c").ToBytes());
            Assert.Throws<InvalidOperationException>(() => file.Save("over another program's change"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>The picture of <paramref name="logic"/>, as CA's maps have it.</summary>
    private static HexTileMap Picture(LogicMap logic)
    {
        var map = HexTileMap.Create(W, H);
        for (var i = 0; i < logic.N; i++)
            map.SetHex(i % W, i / W, logic.Terr[i] switch { LogicMap.Sea => 0x3971b7, LogicMap.Beach => 0xffff00, LogicMap.Cliff => 0xf9ad69, _ => 0x96aa64 });
        return map;
    }

    [Fact]
    public void TileMapAndMapHexAreCompared()
    {
        var logic = Coast();
        var map = Picture(logic);
        Assert.Empty(TileLogicCheck.Find(map, logic));

        map.SetHex(8, 4, 0xffff00);
        Assert.Equal(TileLogicCheck.Shore, Assert.Single(TileLogicCheck.Find(map, logic)).Code);
        map.SetHex(8, 4, 0x9f222a);                  // a cliff end is a cliff
        Assert.Empty(TileLogicCheck.Find(map, logic));

        for (var c = 9; c < W; c++) map.SetHex(c, 6, 0x96aa64);
        var cut = TileLogicCheck.Find(map, logic);
        Assert.Single(cut, e => e.Code == TileLogicCheck.Cut);
        Assert.Equal(3, cut.Count(e => e.Code == TileLogicCheck.SeaLand));
        Assert.All(cut, e => Assert.NotEqual("", e.Advice));
    }

    [Theory]
    [InlineData(0x0000ffu), InlineData(0xda43ffu), InlineData(0x7f00ffu), InlineData(0x2c067fu)]
    public void EveryRiverColourCountsAsRiver(uint colour)
    {
        var logic = Coast();
        logic.River[At(4, 4)] = 1;
        var map = Picture(logic);
        Assert.Equal(TileLogicCheck.River, Assert.Single(TileLogicCheck.Find(map, logic)).Code);
        map.SetHex(4, 4, colour);
        Assert.Empty(TileLogicCheck.Find(map, logic));
    }

    [Fact]
    public void RepairLocksTownsRoadsAndRivers()
    {
        var logic = Coast();
        logic.Slot[At(6, 6)] = 0;
        logic.Road[At(2, 9)] = 1;
        var map = Picture(logic);
        map.SetHex(1, 1, 0x7f00ff);
        var locks = TileAutoRepair.Locks(map, logic);
        Assert.Equal(TileAutoRepair.Lock.Locked, locks[At(6, 6)]);
        Assert.Equal(TileAutoRepair.Lock.Locked, locks[At(2, 9)]);
        Assert.Equal(TileAutoRepair.Lock.Locked, locks[At(1, 1)]);
        Assert.Equal(TileAutoRepair.Lock.LastResort, locks[At(8, 6)]);
        Assert.Equal(TileAutoRepair.Lock.Free, locks[At(9, 0)]);
    }

    /// <summary>A coast that differs from the picture: a beach with a river mouth, and a bay of two hexes.</summary>
    private static (LogicMap Logic, HexTileMap Picture) Different()
    {
        var logic = Coast();
        var map = Picture(logic);
        map.SetHex(7, 5, 0x3971b7);
        map.SetHex(8, 5, 0x3971b7);
        map.SetHex(8, 9, 0xffff00);
        map.SetHex(2, 2, 0xb4b4ff);
        map.SetHex(2, 3, 0x0000ff);
        map.SetHex(2, 4, 0xb4b4ff);
        return (logic, map);
    }

    [Fact]
    public void PictureFollowsMapHex()
    {
        var (logic, map) = Different();
        var paint = TileLogicSync.FromLogic(map, logic, TileLogicSync.Differing(map, logic));
        Assert.Empty(TileLogicCheck.Find(HexTileMap.FromHexColours(W, H, paint.Colours), logic));
        Assert.Equal(Picture(logic).HexColours(), paint.Colours);
        Assert.Equal([At(7, 5), At(8, 5)], TileLogicSync.Patch(map, logic, At(9, 5)));      // the bay only, not the beach or the river
    }

    [Fact]
    public void PictureGetsSpringsMouthsAndCliffEnds()
    {
        var logic = Coast();
        for (var c = 6; c <= 8; c++) logic.River[At(c, 5)] = 1;
        logic.Terr[At(8, 5)] = LogicMap.Beach;
        logic.River[At(7, 5)] = 0b11;
        var map = Picture(Coast());
        var paint = TileLogicSync.FromLogic(map, logic, TileLogicSync.Differing(map, logic));
        Assert.Equal(0xb4b4ffu, paint.Colours[At(6, 5)]);
        Assert.Equal(0x0000ffu, paint.Colours[At(7, 5)]);
        Assert.Equal(0xccccffu, paint.Colours[At(8, 5)]);
        logic.River[At(8, 5)] = 0;
        paint = TileLogicSync.FromLogic(map, logic, TileLogicSync.Differing(map, logic));
        Assert.Equal(0x9f222au, paint.Colours[At(8, 6)]);        // beside the new beach, itself unchanged in map.hex
    }

    [Fact]
    public void MapHexFollowsThePictureButKeepsTowns()
    {
        var (logic, map) = Different();
        logic.Slot[At(7, 5)] = 0;
        var edit = TileLogicSync.ToLogic(map, logic, TileLogicSync.Differing(map, logic));
        Assert.Equal((At(7, 5), "town"), Assert.Single(edit.Skipped));
        Assert.Equal(LogicMap.Sea, logic.Terr[At(8, 5)]);
        Assert.Equal((1, Water), (logic.Region[At(8, 5)], logic.Ground[At(8, 5)]));
        Assert.Equal(LogicMap.Beach, logic.Terr[At(8, 9)]);
        Assert.Equal([1, 0b1001, 0b1000], new[] { 2, 3, 4 }.Select(r => logic.River[At(2, r)]));
        Assert.Equal([At(7, 5)], TileLogicSync.Differing(map, logic));
        Assert.Equal(0, Count(logic, "D5"));

        // and the other way: the river goes, with the neighbours' halves
        map.SetHex(2, 3, 0x96aa64);
        TileLogicSync.ToLogic(map, logic, [At(2, 3)]);
        Assert.Equal([0, 0, 0], new[] { 2, 3, 4 }.Select(r => logic.River[At(2, r)]));
    }

    [Fact]
    public void NewSeaAtTheMapEdgeIsNotPassable()
    {
        var logic = Coast();
        var map = Picture(logic);
        map.SetHex(8, 0, 0x3971b7);
        TileLogicSync.ToLogic(map, logic, [At(8, 0)]);
        Assert.Equal((LogicMap.Sea, 1), (logic.Terr[At(8, 0)], logic.Imp[At(8, 0)]));
    }

    [Fact]
    public void IntendedPlacesAreLeftOutAndTheirRepairsSkipped()
    {
        var dir = Directory.CreateTempSubdirectory("a3k_mapcheck").FullName;
        try
        {
            var path = Path.Combine(dir, "map.hex");
            var map = Coast();
            map.Ground[At(5, 5)] = map.Ground[At(2, 2)] = -1;
            map.Climate[At(4, 4)] = -1;
            File.WriteAllBytes(path, map.ToBytes());
            var paths = new ProjectPaths { OutputRoot = Path.Combine(dir, "out") };
            var file = new MapHexEditor(paths, path);
            file.Intended.Set("E3", [At(5, 5)], W, true);

            file = new MapHexEditor(paths, path);                // the mark is kept
            var (open, intended) = file.Check();
            Assert.Equal(At(2, 2), Assert.Single(open.Single(f => f.Code == "E3").At).Cell);
            Assert.Equal(At(5, 5), Assert.Single(Assert.Single(intended).At).Cell);

            var before = File.ReadAllBytes(path);
            var (repaired, result) = file.TryRepair(null);
            Assert.Equal(["E1"], result.Repairs.Select(r => r.Code));
            Assert.Equal((At(4, 4), "climate temperate"), Assert.Single(repaired.ChangesSince(file.Map)));
            Assert.Equal(before, File.ReadAllBytes(path));       // only worked out
            Assert.Equal(-1, file.Map.Climate[At(4, 4)]);
            file.Save("repair", repaired);
            Assert.Equal(0, LogicMap.Read(path).Climate[At(4, 4)]);

            file.Intended.Set("E3", [At(5, 5)], W, false);
            Assert.Equal(2, file.Check().Open.Single(f => f.Code == "E3").Count);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void ShoreAgainstPlainLandIsADifference()
    {
        var logic = Coast();
        var map = Picture(logic);
        map.SetHex(5, 5, 0xffff00);
        Assert.Equal("beach in the picture, plain land in map.hex", Assert.Single(TileLogicCheck.Find(map, logic)).Message);
    }

    [Fact]
    public void ChangesSinceTheLastVersionAreRemembered()
    {
        var dir = Directory.CreateTempSubdirectory("a3k_mapcheck").FullName;
        try
        {
            var path = Path.Combine(dir, "map.hex");
            var map = Coast();
            map.Climate[At(4, 4)] = -1;
            File.WriteAllBytes(path, map.ToBytes());
            var file = new MapHexEditor(new ProjectPaths { OutputRoot = Path.Combine(dir, "out") }, path);
            Assert.False(file.Compare(file.Check()).Any);           // the first check has nothing to compare with

            map.Climate[At(4, 4)] = 0;
            map.Climate[At(5, 5)] = map.Climate[At(6, 6)] = -1;
            File.WriteAllBytes(path, map.ToBytes());
            file.Reload();
            for (var again = 0; again < 2; again++)                 // the same file again: the same answer
            {
                var changes = file.Compare(file.Check());
                Assert.Equal([At(5, 5), At(6, 6)], changes.New["E1"].Order());
                Assert.Equal(1, changes.Solved["E1"]);
            }
            file.Intended.Set("E1", [At(5, 5)], W, true);           // a mark solves nothing
            Assert.Equal(1, file.Compare(file.Check()).SolvedCount);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
