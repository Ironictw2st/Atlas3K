using System.Numerics;
using Atlas3K.Core.Audit;

namespace Atlas3K.Core.Campaign.TileMapCheck;

/// <summary>
/// Makes the picture (tile_map.png) and map.hex agree on chosen hexes, either way round. The rules are those CA's map keeps
/// without exception: a river with one edge is a spring, one on the shore next to the sea is a mouth, a river with a road is a
/// crossing, and a cliff next to a beach is a cliff end.
/// </summary>
public static class TileLogicSync
{
    /// <param name="Colours">The picture's new colour per hex.</param>
    public sealed record Repaint(uint[] Colours, IReadOnlyList<int> Changed);

    /// <param name="Changed">Hexes of map.hex that changed terrain or river.</param>
    /// <param name="Skipped">Hexes left alone, with the reason: towns, bridges and roads are the map maker's to move.</param>
    public sealed record LogicEdit(IReadOnlyList<int> Changed, IReadOnlyList<(int Cell, string Why)> Skipped);

    /// <summary>Every hex on which the two disagree.</summary>
    public static List<int> Differing(HexTileMap map, LogicMap logic)
    {
        var colours = Colours(map, logic);
        return Enumerable.Range(0, logic.N).Where(i => TileLogicCheck.Differs(colours[i], logic, i)).ToList();
    }

    /// <summary>The differing hexes that hang together with <paramref name="cell"/> (or with a neighbour of it).</summary>
    public static List<int> Patch(HexTileMap map, LogicMap logic, int cell)
    {
        var colours = Colours(map, logic);
        var patch = new HashSet<int>();
        var open = new Stack<int>();
        void Try(int i) { if (i >= 0 && TileLogicCheck.Differs(colours[i], logic, i) && patch.Add(i)) open.Push(i); }
        Try(cell);
        if (patch.Count == 0) foreach (var j in Around(logic, cell)) Try(j);
        while (open.TryPop(out var i)) foreach (var j in Around(logic, i)) Try(j);
        return patch.Order().ToList();
    }

    /// <summary>The hexes to change for these logic.* errors: the hex itself, and for a cut or joined water the patch it lies in.</summary>
    public static List<int> CellsOf(HexTileMap map, LogicMap logic, IEnumerable<TileError> errors) =>
        errors.SelectMany(e => e.Code is TileLogicCheck.Cut or TileLogicCheck.Joined
            ? Patch(map, logic, e.Row * logic.W + e.Col) : (IEnumerable<int>)[e.Row * logic.W + e.Col]).Distinct().Order().ToList();

    // ---------------------------------------------------------------- the picture follows map.hex

    public static Repaint FromLogic(HexTileMap map, LogicMap logic, IEnumerable<int> cells)
    {
        var old = Colours(map, logic);
        var colours = (uint[])old.Clone();
        var changing = cells.Where(i => TileLogicCheck.Differs(old[i], logic, i)).ToHashSet();
        var plain = Nearest(logic, i => !changing.Contains(i) && logic.Terr[i] == LogicMap.Land && IsPlain(old[i]));
        var road = Nearest(logic, i => TileColours.IsRoad(old[i]));
        foreach (var i in changing) colours[i] = Wanted(i);

        // the hexes beside a change keep their kind but may need its other form: cliff or cliff end, spring or river
        foreach (var i in changing.SelectMany(i => Around(logic, i)).Where(i => !changing.Contains(i)).Distinct())
        {
            var c = colours[i];
            if (c is TileColours.Cliff or TileColours.CliffEnd) colours[i] = CliffFor(i);
            else if (c is TileColours.River or TileColours.RiverStart && logic.River[i] > 0 && logic.Terr[i] == LogicMap.Land && logic.Road[i] == 0) colours[i] = RiverFor(i);
        }
        return new Repaint(colours, Enumerable.Range(0, old.Length).Where(i => colours[i] != old[i]).ToList());

        uint Wanted(int i) => logic.Terr[i] switch
        {
            LogicMap.Sea => TileColours.Sea,
            LogicMap.Beach or LogicMap.Cliff when logic.River[i] > 0 && Around(logic, i).Any(j => logic.Terr[j] == LogicMap.Sea) => TileColours.RiverMouth,
            LogicMap.Beach => TileColours.Beach,
            LogicMap.Cliff => CliffFor(i),
            _ when logic.River[i] > 0 => logic.Road[i] > 0 ? TileColours.CrossingOf(RoadFor(i)) : RiverFor(i),
            _ when TileColours.IsCrossing(old[i]) => TileColours.RoadOf(old[i]),
            _ when logic.Road[i] > 0 => RoadFor(i),
            _ => plain[i] >= 0 ? old[plain[i]] : TileColours.Land,
        };
        uint RoadFor(int i) => TileColours.IsRoad(old[i]) ? old[i] : road[i] >= 0 ? old[road[i]] : TileColours.RoadTrack;
        uint RiverFor(int i) => BitOperations.PopCount((uint)logic.River[i]) == 1 ? TileColours.RiverStart : TileColours.River;
        // the beach as it will be painted: map.hex's inside the change, the picture's outside it
        uint CliffFor(int i) => Around(logic, i).Any(j => changing.Contains(j) ? logic.Terr[j] == LogicMap.Beach && logic.River[j] == 0 : old[j] == TileColours.Beach)
            ? TileColours.CliffEnd : TileColours.Cliff;
    }

    private static bool IsPlain(uint c) => c != TileColours.Sea && !TileColours.IsCoast(c) && !TileColours.IsRiver(c) && !TileColours.IsRoad(c);

    // ---------------------------------------------------------------- map.hex follows the picture

    /// <summary>Changes <paramref name="logic"/> in memory. A hex that turns from sea to land, or back, takes region, ground,
    /// climate and passability from the nearest hex of its new kind.</summary>
    public static LogicEdit ToLogic(HexTileMap map, LogicMap logic, IEnumerable<int> cells)
    {
        var colours = Colours(map, logic);
        var skipped = new List<(int, string)>();
        var changing = new List<int>();
        foreach (var i in cells.Distinct().Order())
        {
            if (!TileLogicCheck.Differs(colours[i], logic, i)) continue;
            var why = logic.Slot[i] >= 0 ? "town" : logic.Bridge[i] > 0 ? "bridge"
                : logic.Road[i] > 0 && TileLogicCheck.Drawn(colours[i], logic.Terr[i]) == LogicMap.Sea ? "road" : null;
            if (why is null) changing.Add(i); else skipped.Add((i, why));
        }
        var set = changing.ToHashSet();
        var land = Nearest(logic, i => !set.Contains(i) && logic.Terr[i] != LogicMap.Sea && logic.Region[i] >= 0 && logic.Region[i] < logic.LandRegions.Count);
        var sea = Nearest(logic, i => !set.Contains(i) && logic.Terr[i] == LogicMap.Sea && logic.Region[i] >= logic.LandRegions.Count);
        foreach (var i in changing)
        {
            var (now, was) = (TileLogicCheck.Drawn(colours[i], logic.Terr[i]), logic.Terr[i]);
            logic.Terr[i] = now;
            if (now == LogicMap.Sea == (was == LogicMap.Sea)) continue;
            if ((now == LogicMap.Sea ? sea : land)[i] is >= 0 and var from)
                (logic.Region[i], logic.Ground[i], logic.Climate[i], logic.Imp[i]) = (logic.Region[from], logic.Ground[from], logic.Climate[from], logic.Imp[from]);
            if (now != LogicMap.Sea) continue;
            logic.Sprawl[i] = 0;
            int c = i % logic.W, r = i / logic.W;
            if (c == 0 || r == 0 || c == logic.W - 1 || r == logic.H - 1) logic.Imp[i] = 1;      // sea a fleet can enter at the map's edge crashes the game
        }

        foreach (var i in changing.Where(i => logic.River[i] > 0 && !TileColours.IsRiver(colours[i]))) Cut(i);
        var rivers = changing.Where(i => logic.River[i] == 0 && TileColours.IsRiver(colours[i])).ToHashSet();
        foreach (var i in rivers)
            for (var d = 0; d < 6; d++)
                if (logic.Nb[i * 6 + d] is >= 0 and var j && TileColours.IsRiver(colours[j]) && (rivers.Contains(j) || logic.River[j] > 0)) Join(i, d, j);
        foreach (var i in rivers.Where(i => colours[i] == TileColours.RiverMouth))
        {
            // a mouth has one more edge, into the sea: the side that carries the river straight on, if it can
            var from = Enumerable.Range(0, 6).FirstOrDefault(d => (logic.River[i] >> d & 1) != 0, -1);
            var to = Enumerable.Range(0, 6).Where(d => logic.Nb[i * 6 + d] is >= 0 and var j && logic.Terr[j] == LogicMap.Sea)
                .OrderBy(d => from < 0 ? 0 : 3 - Math.Min((d - from + 6) % 6, (from - d + 6) % 6)).FirstOrDefault(-1);
            if (to >= 0) logic.River[i] |= 1 << to;
        }
        return new LogicEdit(changing, skipped);

        void Join(int i, int d, int j) { logic.River[i] |= 1 << d; logic.River[j] |= 1 << (d + 3) % 6; }
        void Cut(int i)
        {
            for (var d = 0; d < 6; d++) if ((logic.River[i] >> d & 1) != 0 && logic.Nb[i * 6 + d] is >= 0 and var j) logic.River[j] &= ~(1 << (d + 3) % 6);
            logic.River[i] = 0;
        }
    }

    // ---------------------------------------------------------------- helpers

    private static uint[] Colours(HexTileMap map, LogicMap logic) => map.Width == logic.W && map.Height == logic.H ? map.HexColours()
        : throw new InvalidDataException($"tile map is {map.Width} x {map.Height} hexes, map.hex is {logic.W} x {logic.H}");

    private static IEnumerable<int> Around(LogicMap logic, int i)
    {
        for (var d = 0; d < 6; d++) if (logic.Nb[i * 6 + d] is >= 0 and var j) yield return j;
    }

    private static int[] Nearest(LogicMap logic, Func<int, bool> from)
    {
        var nearest = new int[logic.N];
        Array.Fill(nearest, -1);
        var open = new Queue<int>();
        for (var i = 0; i < logic.N; i++) if (from(i)) { nearest[i] = i; open.Enqueue(i); }
        while (open.TryDequeue(out var i))
            foreach (var j in Around(logic, i))
                if (nearest[j] < 0) { nearest[j] = nearest[i]; open.Enqueue(j); }
        return nearest;
    }
}
