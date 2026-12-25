using Atlas3K.Core.Audit;

namespace Atlas3K.Core.Campaign.TileMapCheck;

/// <summary>
/// Compares the painted map (tile_map.png) with the logic map (map.hex). In CA's map the two agree on every hex about sea,
/// beach, cliff and river. Where they differ, ships sail over land or armies walk on water; worst is a water that is one
/// piece in one and two in the other.
/// </summary>
public static class TileLogicCheck
{
    public const string Prefix = "logic.";
    public const string Cut = "logic.water_cut", Joined = "logic.water_joined", SeaLand = "logic.sea_land", Shore = "logic.shore", River = "logic.river";

    /// <summary>One error per hex, without fixes: which of the two is right is the map maker's call.</summary>
    public static List<TileError> Find(HexTileMap map, LogicMap logic)
    {
        if (map.Width != logic.W || map.Height != logic.H)
            throw new InvalidDataException($"tile map is {map.Width} x {map.Height} hexes, map.hex is {logic.W} x {logic.H}");
        var colours = map.HexColours();
        var drawn = Enumerable.Range(0, colours.Length).Select(i => Drawn(colours[i], logic.Terr[i])).ToArray();
        var inLogic = Waters(logic, logic.Terr);
        var inPicture = Waters(logic, drawn);
        var errors = new List<TileError>();
        void Add(string code, string severity, int cell, string message) =>
            errors.Add(new TileError(code, severity, cell % logic.W, cell / logic.W, message, TileErrors.AdviceFor(code), null));

        foreach (var (cell, size, largest) in Split(logic, inLogic.Water, inPicture.Water, inPicture.Size))
            Add(Cut, TileMapFinding.Error, cell, $"one water in map.hex is cut in the picture; this piece has {size} hexes, the largest {largest}");
        foreach (var (cell, size, largest) in Split(logic, inPicture.Water, inLogic.Water, inLogic.Size))
            Add(Joined, TileMapFinding.Error, cell, $"two waters in map.hex are one in the picture; this one has {size} hexes, the largest {largest}");
        for (var i = 0; i < drawn.Length; i++)
        {
            int d = drawn[i], l = logic.Terr[i];
            if (d == LogicMap.Sea != (l == LogicMap.Sea))
                Add(SeaLand, TileMapFinding.Error, i, d == LogicMap.Sea ? "sea in the picture, land in map.hex" : "land in the picture, sea in map.hex");
            else if (d != l) Add(Shore, TileMapFinding.Warning, i, $"{Name(d)} in the picture, {Name(l)} in map.hex");
            if (TileColours.IsRiver(colours[i]) != logic.River[i] > 0)
                Add(River, TileMapFinding.Warning, i, logic.River[i] > 0 ? "river in map.hex, none in the picture" : "river in the picture, none in map.hex");
        }
        return errors;
    }

    /// <summary>The terrain a tile-map colour shows. A river mouth lies on a beach or on a cliff: it agrees with either.</summary>
    internal static int Drawn(uint colour, int logic) => colour switch
    {
        TileColours.Sea => LogicMap.Sea,
        TileColours.Beach => LogicMap.Beach,
        TileColours.Cliff or TileColours.CliffEnd => LogicMap.Cliff,
        TileColours.RiverMouth => logic == LogicMap.Cliff ? LogicMap.Cliff : LogicMap.Beach,
        _ => LogicMap.Land,
    };

    private static string Name(int terrain) => terrain switch { LogicMap.Sea => "sea", LogicMap.Beach => "beach", LogicMap.Cliff => "cliff", _ => "plain land" };

    /// <summary>Whether the picture and map.hex disagree on a hex.</summary>
    internal static bool Differs(uint colour, LogicMap logic, int i) =>
        Drawn(colour, logic.Terr[i]) != logic.Terr[i] || TileColours.IsRiver(colour) != logic.River[i] > 0;

    /// <summary>Every water of <paramref name="whole"/> that lies in several waters of <paramref name="other"/>: one hex for each piece but the largest.</summary>
    private static IEnumerable<(int Cell, int Size, int Largest)> Split(LogicMap logic, int[] whole, int[] other, List<int> size)
    {
        var pieces = new Dictionary<int, Dictionary<int, int>>();
        for (var i = 0; i < whole.Length; i++)
        {
            if (whole[i] < 0 || other[i] < 0) continue;
            if (!pieces.TryGetValue(whole[i], out var of)) pieces[whole[i]] = of = [];
            // the hex shown is where the pieces part: next to a hex that is water in only one of the two
            if (!of.TryGetValue(other[i], out var at) || !Edge(at) && Edge(i)) of[other[i]] = i;
        }
        foreach (var of in pieces.Values.Where(p => p.Count > 1))
        {
            var largest = of.Keys.MaxBy(k => size[k]);
            foreach (var (piece, cell) in of)
                if (piece != largest) yield return (cell, size[piece], size[largest]);
        }

        bool Edge(int i)
        {
            for (var d = 0; d < 6; d++)
                if (logic.Nb[i * 6 + d] is >= 0 and var j && whole[j] >= 0 != other[j] >= 0) return true;
            return false;
        }
    }

    /// <summary>The connected waters: a number per hex (-1 = not sea) and the size of each.</summary>
    private static (int[] Water, List<int> Size) Waters(LogicMap logic, int[] terrain)
    {
        var water = new int[terrain.Length];
        Array.Fill(water, -1);
        var size = new List<int>();
        var open = new Stack<int>();
        for (var start = 0; start < terrain.Length; start++)
        {
            if (terrain[start] != LogicMap.Sea || water[start] >= 0) continue;
            var count = 0;
            water[start] = size.Count;
            open.Push(start);
            while (open.TryPop(out var i))
            {
                count++;
                for (var d = 0; d < 6; d++)
                {
                    var j = logic.Nb[i * 6 + d];
                    if (j < 0 || terrain[j] != LogicMap.Sea || water[j] >= 0) continue;
                    water[j] = size.Count;
                    open.Push(j);
                }
            }
            size.Add(count);
        }
        return (water, size);
    }
}

/// <summary>The tile-map colours the sea / coast / river logic needs by name (0xRRGGBB, the campaign tile database's).</summary>
internal static class TileColours
{
    public const uint Sea = 0x3971b7, Land = 0x96aa64, Beach = 0xffff00, Cliff = 0xf9ad69, CliffEnd = 0x9f222a,
        River = 0x0000ff, RiverStart = 0xb4b4ff, RiverMouth = 0xccccff,
        RoadTrack = 0x5d0018, RoadPaved = 0x5d4218, RoadImperial = 0xc10018,
        CrossingTrack = 0xda43ff, CrossingPaved = 0x7f00ff, CrossingImperial = 0x2c067f;

    public static bool IsCoast(uint c) => c is Beach or Cliff or CliffEnd;
    public static bool IsCrossing(uint c) => c is CrossingTrack or CrossingPaved or CrossingImperial;
    public static bool IsRiver(uint c) => c is River or RiverStart or RiverMouth || IsCrossing(c);
    public static bool IsRoad(uint c) => c is RoadTrack or RoadPaved or RoadImperial;
    /// <summary>The mountain sets a river repair may turn into plain land.</summary>
    public static bool IsRock(uint c) => c is 0x1820c1 or 0xb69237 or 0x53b021;
    /// <summary>The crossing where a river meets a road of this colour.</summary>
    public static uint CrossingOf(uint road) => road switch { RoadPaved => CrossingPaved, RoadImperial => CrossingImperial, _ => CrossingTrack };
    /// <summary>The road left when the river under a crossing goes.</summary>
    public static uint RoadOf(uint crossing) => crossing switch { CrossingPaved => RoadPaved, CrossingImperial => RoadImperial, _ => RoadTrack };
}
