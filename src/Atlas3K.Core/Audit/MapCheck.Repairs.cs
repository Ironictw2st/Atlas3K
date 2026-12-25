namespace Atlas3K.Core.Audit;

public sealed partial class MapCheck
{
    /// <param name="Repairs">Per rule, how many places its repair changed.</param>
    /// <param name="Painted">Hexes whose terrain or river changed: tile_map.png has to follow there.</param>
    public sealed record FixResult(IReadOnlyList<(string Code, int Count)> Repairs, IReadOnlyList<int> Painted);

    /// <summary>Rules <see cref="FixAll"/> leaves alone: those with places marked as intended.</summary>
    public IReadOnlySet<string> Skip { get; init; } = new HashSet<string>();

    /// <summary>Repairs one rule's findings.</summary>
    public FixResult Fix(string code) => Track(() =>
    {
        var n = Repair(code);
        return n > 0 ? [(code, n)] : [];
    });

    /// <summary>Every repair except those to look at first, repeated because one repair can uncover another.</summary>
    public FixResult FixAll() => Track(() =>
    {
        var sum = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (var round = 0; round < 4; round++)
        {
            var changed = 0;
            foreach (var code in Check().Where(f => f.InFixAll && !Skip.Contains(f.Code)).Select(f => f.Code).ToList())
            {
                var n = Repair(code);
                changed += n;
                if (n > 0) sum[code] = sum.GetValueOrDefault(code) + n;
            }
            if (changed == 0) break;
        }
        return sum.Select(x => (x.Key, x.Value)).ToList();
    });

    private int Repair(string code)
    {
        FindTowns();
        return (Rules.FirstOrDefault(r => r.Code == code) ?? throw new ArgumentException($"no rule {code}")).Fix?.Invoke(this) ?? 0;
    }

    private FixResult Track(Func<IReadOnlyList<(string, int)>> repair)
    {
        int[] terrain = [.. _m.Terr], river = [.. _m.River];
        var repairs = repair();
        return new FixResult(repairs, Cells(i => _m.Terr[i] != terrain[i] || _m.River[i] > 0 != river[i] > 0));
    }

    // ---------------------------------------------------------------- helpers

    private int SetAll(Func<int, bool> where, Action<int> set)
    {
        var cells = Cells(where);
        cells.ForEach(set);
        return cells.Count;
    }

    /// <summary>Clears the hex's road / river / trade edges, and the other halves next to it.</summary>
    private void ClearEdges(int[] edges, int i)
    {
        for (var d = 0; d < 6; d++)
            if (Has(edges[i], d) && Nb(i, d) is >= 0 and var j) edges[j] &= ~(1 << (d + 3) % 6);
        edges[i] = 0;
    }

    /// <summary>For every hex the nearest one that passes; -1 when none does.</summary>
    private int[] Nearest(Func<int, bool> from)
    {
        var nearest = new int[N];
        Array.Fill(nearest, -1);
        var open = new Queue<int>();
        for (var i = 0; i < N; i++) if (from(i)) { nearest[i] = i; open.Enqueue(i); }
        while (open.TryDequeue(out var i))
            foreach (var j in Around(i))
                if (nearest[j] < 0) { nearest[j] = nearest[i]; open.Enqueue(j); }
        return nearest;
    }

    private bool LandRegion(int i) => _m.Region[i] >= 0 && _m.Region[i] < _m.LandRegions.Count;
    private bool SeaRegion(int i) => _m.Region[i] >= _m.LandRegions.Count;
    private bool GoodLandGround(int i) => _m.Ground[i] >= 0 && !WaterGround(i);

    private void CopyGround(int to, int from) => (_m.Ground[to], _m.Climate[to]) = (_m.Ground[from], _m.Climate[from]);

    // ---------------------------------------------------------------- regions, climate, ground

    private int FixNoRegion()
    {
        var bad = Cells(i => _m.Region[i] < 0);
        if (bad.Count == 0 || bad.Count > N / 50) return 0;
        int[] land = Nearest(LandRegion), sea = Nearest(SeaRegion);
        var n = 0;
        foreach (var i in bad)
            if ((_m.Terr[i] == LogicMap.Sea ? sea : land)[i] is >= 0 and var from) { _m.Region[i] = _m.Region[from]; n++; }
        return n;
    }

    private int FixRegionKind(bool sea)
    {
        var from = Nearest(i => _m.Terr[i] == LogicMap.Sea == sea && (sea ? SeaRegion(i) : LandRegion(i)));
        return SetAll(i => from[i] >= 0 && _m.Terr[i] == LogicMap.Sea == sea && (sea ? LandRegion(i) : SeaRegion(i)), i => _m.Region[i] = _m.Region[from[i]]);
    }

    private int FixClimate(bool sea)
    {
        var from = Nearest(i => _m.Terr[i] != LogicMap.Sea && !NoClimate(i));
        return SetAll(i => _m.Terr[i] == LogicMap.Sea == sea && NoClimate(i) && from[i] >= 0, i => _m.Climate[i] = _m.Climate[from[i]]);
    }

    private int FixGround(bool wrong)
    {
        int[] land = Nearest(i => _m.Terr[i] != LogicMap.Sea && GoodLandGround(i)), sea = Nearest(i => _m.Terr[i] == LogicMap.Sea && WaterGround(i));
        int From(int i) => (_m.Terr[i] == LogicMap.Sea ? sea : land)[i];
        return SetAll(i => (wrong ? WrongGround(i) : _m.Terr[i] != LogicMap.Sea && _m.Ground[i] < 0) && From(i) >= 0, i => _m.Ground[i] = _m.Ground[From(i)]);
    }

    // ---------------------------------------------------------------- towns

    private int FixTownOnWater()
    {
        var from = Nearest(i => _m.Terr[i] == LogicMap.Land && _m.Imp[i] == 0 && GoodLandGround(i) && LandRegion(i));
        return SetAll(i => Town(i) && !Port(i) && _m.Terr[i] == LogicMap.Sea, i =>
        {
            _m.Terr[i] = LogicMap.Land;
            _m.Imp[i] = 0;
            if (from[i] < 0) return;
            CopyGround(i, from[i]);
            if (!LandRegion(i)) _m.Region[i] = _m.Region[from[i]];
        });
    }

    /// <summary>The shortest walkable way from each town without a road to a road, at most 60 hexes.</summary>
    private int FixTownRoad()
    {
        var n = 0;
        foreach (var town in _towns)
        {
            if (Within(town, 2, i => _m.Road[i] > 0)) continue;
            var from = town.Where(i => !Port(i)).ToDictionary(i => i, _ => -1);
            var edge = from.Keys.ToList();
            var end = -1;
            for (var step = 0; step <= 60 && end < 0 && edge.Count > 0; step++)
            {
                var next = new List<int>();
                foreach (var i in edge)
                    foreach (var j in Around(i))
                    {
                        if (end >= 0 || _m.Terr[j] != LogicMap.Land || _m.Imp[j] > 0 || Town(j) || !Linked(i, j) || !from.TryAdd(j, i)) continue;
                        if (_m.Road[j] > 0) end = j;
                        next.Add(j);
                    }
                edge = next;
            }
            if (end < 0) continue;
            for (var i = end; from[i] >= 0; i = from[i])
                for (var d = 0; d < 6; d++)
                    if (Nb(i, d) == from[i]) { _m.Road[i] |= 1 << d; _m.Road[from[i]] |= 1 << (d + 3) % 6; }
            n++;
        }
        return n;
    }

    private int FixLooseSprawl()
    {
        var (piece, loose) = LooseSprawl();
        return SetAll(i => piece[i] >= 0 && loose[piece[i]], i => _m.Sprawl[i] = 0);
    }

    private int FixBeachAtTown()
    {
        var hasPort = _towns.Select(t => t.Any(Port)).ToArray();
        return SetAll(i => _m.Terr[i] == LogicMap.Beach && !Town(i) && _m.Road[i] == 0 && _m.Bridge[i] == 0 && Any(i, j => _town[j] >= 0 && !hasPort[_town[j]]),
            i => _m.Terr[i] = LogicMap.Cliff);
    }

    /// <summary>Leaves one stretch of the inner ring blocked (none for most towns) and opens the rest, so that
    /// <see cref="RingsOk"/> holds. The stretch has to take in the ring's water and whatever water of the outer ring touches it;
    /// of those that do, the one with the fewest changes. A pass keeps at least four hexes of it.</summary>
    private int FixRings()
    {
        var mountain = _m.Grounds.IndexOf("mountain");
        var plain = Nearest(i => _m.Terr[i] == LogicMap.Land && _m.Imp[i] == 0 && GoodLandGround(i) && _m.Ground[i] != mountain);
        var n = 0;
        foreach (var town in _towns)
        {
            if (town.All(Port) || RingsOk(town)) continue;
            var (own, inner, outer) = Rings(town);
            var (cx, cy) = (own.Average(i => Centre(i).X), own.Average(i => Centre(i).Y));
            var ring = inner.OrderBy(i => Math.Atan2(Centre(i).Y - cy, Centre(i).X - cx)).ToList();
            var touching = outer.Where(Coastal).Select(i => Around(i).Where(inner.Contains).ToList()).Where(l => l.Count > 0).ToList();
            var pass = _m.RegionName(_m.Region[town[0]]).EndsWith("_pass", StringComparison.Ordinal);

            HashSet<int>? best = null;
            var lowest = double.MaxValue;
            for (var start = 0; start < ring.Count; start++)
                for (var length = start == 0 ? 0 : 1; length < ring.Count - 1; length++)
                {
                    var wall = Enumerable.Range(start, length).Select(k => ring[k % ring.Count]).ToHashSet();
                    if (wall.Any(Town) || ring.Any(i => Coastal(i) && !wall.Contains(i)) || touching.Any(l => !l.Any(wall.Contains))) continue;
                    double cost = pass ? Math.Max(0, 4 - length) * 4 : 0;
                    foreach (var i in ring)
                        if (wall.Contains(i)) cost += (Blocked(i) ? 0 : 1) + (_m.Road[i] > 0 ? 30 : 0);
                        else if (Blocked(i)) cost += 0.5;
                    if (cost < lowest) (lowest, best) = (cost, wall);
                }
            if (best is null) continue;

            foreach (var i in ring.Where(i => !Coastal(i) && !Town(i)))
                if (best.Contains(i)) { _m.Imp[i] = 1; ClearEdges(_m.Road, i); }
                else if (Blocked(i)) Open(i);
            foreach (var i in outer.Where(i => !Coastal(i) && !Town(i) && Blocked(i) && !Any(i, best.Contains))) Open(i);
            if (RingsOk(town)) n++;
        }
        return n;

        bool Coastal(int i) => _m.Terr[i] != LogicMap.Land;
        (double X, double Y) Centre(int i) => (i % _m.W * 0.667478, i / _m.W * 0.770737 + (i % _m.W & 1) * 0.3853685);
        void Open(int i)
        {
            _m.Imp[i] = 0;
            ClearEdges(_m.River, i);
            if (_m.Ground[i] == mountain && plain[i] >= 0) _m.Ground[i] = _m.Ground[plain[i]];
        }
    }

    // ---------------------------------------------------------------- lines and shapes

    private int FixHalf(int[] edges)
    {
        var n = 0;
        for (var i = 0; i < N; i++)
            for (var d = 0; d < 6; d++)
            {
                if (!HalfEdge(edges, i, d)) continue;
                n++;
                var j = Nb(i, d);
                var join = j >= 0 && edges[j] != 0 && (edges == _m.Trade || _m.Terr[j] != LogicMap.Sea) && (edges != _m.Road || _m.Imp[j] == 0);
                if (join) edges[j] |= 1 << (d + 3) % 6; else edges[i] &= ~(1 << d);
            }
        return n;
    }

    private int FixSealed()
    {
        var cells = SealedAreas().Where(p => p.Count <= SealedMax).SelectMany(p => p).Where(i => _m.Road[i] == 0).ToList();
        foreach (var i in cells) _m.Imp[i] = 1;
        return cells.Count;
    }

    private int FixTips()
    {
        var from = Nearest(i => _m.Terr[i] == LogicMap.Sea);
        var cells = ThinLand().Tips.SelectMany(p => p).Where(i => from[i] >= 0).ToList();
        foreach (var i in cells)
        {
            ClearEdges(_m.River, i);
            ClearEdges(_m.Trade, i);
            _m.Terr[i] = LogicMap.Sea;
            _m.Imp[i] = 0;
            _m.Region[i] = _m.Region[from[i]];
            CopyGround(i, from[i]);
        }
        return cells.Count;
    }

    private int FixPuddles()
    {
        var from = Nearest(i => _m.Terr[i] == LogicMap.Land && GoodLandGround(i));
        var (piece, size) = Pieces(i => _m.Terr[i] == LogicMap.Sea);
        var cells = Groups(piece, k => size[k] <= 3).Where(p => !p.Any(i => Town(i) || _m.Bridge[i] > 0)).SelectMany(p => p).Where(i => from[i] >= 0).ToList();
        foreach (var i in cells)
        {
            _m.Terr[i] = LogicMap.Land;
            _m.Imp[i] = _m.Imp[from[i]];
            _m.Region[i] = _m.Region[from[i]];
            CopyGround(i, from[i]);
        }
        return cells.Count;
    }
}
