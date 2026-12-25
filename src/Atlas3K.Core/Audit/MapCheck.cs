namespace Atlas3K.Core.Audit;

/// <summary>
/// Checks a logic map (map.hex) for the mistakes that crash the game, stop a file from being built or leave part of a
/// campaign map unusable. The repairs with one sensible answer are in MapCheck.Repairs.cs. A rule that CA's own
/// map breaks, or that a map which builds and runs breaks, is a warning, never an error.
/// </summary>
public sealed partial class MapCheck(LogicMap map)
{
    public enum Level { Passed, Warning, Error }

    /// <summary>One rule. <paramref name="InFixAll"/>: false for a repair to look at first (it redraws a coast, renumbers the
    /// regions, or opens hexes that may be closed on purpose); those run only on their own.</summary>
    private sealed record Rule(string Code, Level Level, string Name, string Effect, string HowTo, Func<MapCheck, int>? Fix = null, bool InFixAll = true);

    /// <summary>The result of one rule: how many places, which ones (a hex and a note each; empty for the whole map), what it
    /// does in game and what to do about it.</summary>
    public sealed record Finding(string Code, string Name, Level Level, int Count, IReadOnlyList<(int Cell, string Note)> At,
                                 string Effect, string HowTo, bool CanFix, bool InFixAll, string Detail);

    private static readonly Rule[] Rules =
    [
        new("A1", Level.Error, "The map width is not a multiple of 4 hexes", "The global mesh's last columns are missing.", "Pad the width to a multiple of 4."),
        new("A2", Level.Error, "The map is wider than 2048 hexes", "The height map (8 pixels per hex) is over the 16384 pixels a graphics card takes.", "Make the map narrower."),
        new("A3", Level.Warning, "The map has the name of a CA map", "Building or exporting replaces CA's files.", "Unless you mean to replace CA's map, give it a new name in CAIME."),
        new("B1", Level.Error, "Hexes without a region", "The files after map.hex cannot be built.", "Single hexes: the repair gives them to the nearest region. Large areas: paint the region layer first.", d => d.FixNoRegion()),
        new("B2", Level.Warning, "More than 511 regions", "The normal game and CA's tools stop at 511: map data cannot be built, or the AI plans with the wrong regions.", "Keep land and sea regions together at 511, or build the map for the Script Extender's 1023-region mode (docs/REGION_LIMIT_HANDOFF.md)."),
        new("B3", Level.Error, "More than 1023 regions", "The region number does not fit.", "Merge regions."),
        new("B4", Level.Error, "Regions in the list that are not on the map", "The list and the map do not match.", "Delete them from CAIME's region list, or paint them."),
        new("B5", Level.Error, "Land hexes in a sea region", "The hex belongs to the wrong kind of region.", "The repair gives them to the nearest land region.", d => d.FixRegionKind(false)),
        new("B6", Level.Error, "Sea hexes in a land region", "The hex belongs to the wrong kind of region.", "The repair gives them to the nearest sea region.", d => d.FixRegionKind(true)),
        new("B7", Level.Warning, "A region in more than 63 pieces", "CA's pathfinding build can fail on it. A map with more than 511 regions cannot be built with it at all.", "Remove small patches, or split the region."),
        new("B8", Level.Warning, "A walkable piece of more than 2500 hexes", "Finding a route is slow there.", "Split large wilderness into several regions."),
        new("B11", Level.Warning, "The regions are not in alphabetical order", "CAIME sorts them when it opens the map; the region numbers then no longer match pathfinding, map data, lookup and startpos.",
            "The repair sorts them as in CA's map. Build all of those files again afterwards.", d => { d._m.SortRegions(); return 1; }, false),
        new("C1", Level.Error, "Two or more towns in one region", "A region holds one town.", "Delete one, or split the region."),
        new("C2", Level.Warning, "Port hexes outside their region's bounds", "Building the startpos can crash, or write to the wrong hex.", "Paint the region larger, around the port hex."),
        new("C3", Level.Error, "Town on impassable hexes", "Armies cannot leave the town.", "The repair makes the hexes passable.",
            d => d.SetAll(i => d._m.Slot[i] >= 0 && d._m.Imp[i] > 0, i => d._m.Imp[i] = 0)),
        new("C4", Level.Error, "Town (not its port) on sea hexes", "The town is in the water.", "The repair makes the hexes land.", d => d.FixTownOnWater()),
        new("C5", Level.Error, "Town on a river", "Armies may not get in.", "The repair cuts the river under the town.",
            d => d.SetAll(i => d._m.Slot[i] >= 0 && d._m.River[i] > 0, i => d.ClearEdges(d._m.River, i))),
        new("C6", Level.Error, "Town cut off from the rest of the map, by sea too", "No army reaches it.", "Add a road or open a pass."),
        new("C7", Level.Warning, "No road within two hexes of the town", "The town has no road.", "The repair adds one to the nearest road, up to 60 hexes away. Farther ones by hand.", d => d.FixTownRoad()),
        new("C8", Level.Error, "Town hexes outside the town area (sprawl)", "The town is drawn wrong.", "The repair adds the hexes to the town area.",
            d => d.SetAll(i => d._m.Slot[i] >= 0 && d._m.Slot[i] != LogicMap.PortSlot && d._m.Sprawl[i] == 0, i => d._m.Sprawl[i] = 1)),
        new("C9", Level.Error, "Obstacles in the two rings around the town are laid out wrong", "The town has no name plate and no zone of control.",
            "The repair clears the rings; next to water and at passes it leaves one unbroken stretch of obstacles. What is left: move the town away from the water.", d => d.FixRings()),
        new("C10", Level.Error, "Beach next to a town without a port", "Reported to crash when an army lands there.", "The repair turns the beach into cliff. A beach with a road is left for you.", d => d.FixBeachAtTown()),
        new("C12", Level.Error, "Pieces of town area without a town", "CAIME reports an error, and the town spreads in patches.", "The repair keeps only the area around the town.", d => d.FixLooseSprawl()),
        new("D1", Level.Warning, "Road on impassable hexes", "The road is painted but cannot be walked.", "The repair makes the hexes passable. Leave them if the way is closed on purpose (CA's map has three).",
            d => d.SetAll(i => d._m.Road[i] > 0 && d._m.Imp[i] > 0, i => d._m.Imp[i] = 0), false),
        new("D2", Level.Error, "Road on the sea", "The road ends in the water.", "Build a bridge, or delete this part."),
        new("D3", Level.Error, "River in the sea", "The river goes on past its mouth.", "The repair cuts it off.",
            d => d.SetAll(i => d._m.River[i] > 0 && d._m.Terr[i] == LogicMap.Sea, i => d.ClearEdges(d._m.River, i))),
        new("D4", Level.Error, "Road that does not connect to the next hex", "The two hexes are not joined.", "The repair joins them if the next hex has a road, else it removes the end.", d => d.FixHalf(d._m.Road)),
        new("D5", Level.Warning, "River that does not connect to the next hex", "The river has a gap.", "The repair joins them if the next hex has a river, else it removes the end.", d => d.FixHalf(d._m.River)),
        new("D6", Level.Error, "Road on a cliff without a bridge", "The road ends at the cliff.", "Build a bridge, or make a gap in the cliff."),
        new("D7", Level.Warning, "Road that armies cannot follow", "Armies leave the road and go around.", "Move road and river one hex apart; build a bridge where the road crosses a river or cliff."),
        new("D8", Level.Error, "The map has no bridge", "Nothing crosses rivers and cliffs.", "Paint bridges in CAIME, both ends."),
        new("D9", Level.Error, "The map has no trade routes", "There is no trade; roads do not count.", "Paint the trade routes in CAIME."),
        new("D10", Level.Error, "Trade route that does not connect to the next hex", "The trade route is broken.", "The repair joins them if the next hex has a trade route, else it removes the end.", d => d.FixHalf(d._m.Trade)),
        new("D11", Level.Warning, "No trade route within two hexes of the town", "The town has no trade.", "Paint the trade route up to the town."),
        new("D12", Level.Warning, "The large rivers have no ford or ferry", "They are crossed at bridges only.", "Paint a river_navigable ground type at good places."),
        new("E1", Level.Error, "Land without a climate", "Wrong seasons, snow and trees.", "The repair takes the climate of the nearest land.", d => d.FixClimate(false)),
        new("E2", Level.Warning, "Sea without a climate", "CA's map has no such hex.", "The repair takes the climate of the nearest land.", d => d.FixClimate(true)),
        new("E3", Level.Error, "Land without a ground type", "Wrong movement cost.", "The repair takes the ground of the nearest land.", d => d.FixGround(false)),
        new("E4", Level.Warning, "Water ground on land, or land ground on the sea", "Wrong movement cost.", "The repair takes the ground of the nearest hex of the same kind.", d => d.FixGround(true)),
        new("F1", Level.Warning, "Land one hex wide that ends in the water", "It is drawn as a row of dots.", "The repair turns those without a road or town into sea. It changes the coast: look first.", d => d.FixTips(), false),
        new("F2", Level.Warning, "Land one hex wide between two waters", "Flattening the banks can flood it.", "Make it two hexes wide, or cut it."),
        new("F3", Level.Warning, "Islands of less than ten hexes", "Even a small island needs a region.", "Give it a region, or make it sea."),
        new("F4", Level.Warning, "Small areas nobody can enter or leave", "Pathfinding works on them for nothing.", "The repair makes them impassable.", d => d.FixSealed()),
        new("F5", Level.Warning, "Water of three hexes or less", "Too small to look like water.", "The repair turns it into land. It changes the coast: look first.", d => d.FixPuddles(), false),
        new("G1", Level.Warning, "River and road in one hex, not crossing straight", "BOB has no tile for it, and the river is cut.", "Move them one hex apart; where they cross, take the river straight through with one road hex on each side."),
        new("G2", Level.Warning, "River junction that shows a bare patch", "CA's tile for it is unfinished: no water in the middle.", "The hex above or below the junction must not be another junction or a road crossing: move it by one hex."),
        new("G3", Level.Warning, "River of less than five hexes", "The river stops and starts again.", "Join it to the next river, or delete it."),
    ];

    private readonly LogicMap _m = map;
    private List<Finding> _found = [];
    private int[] _town = [];                 // per hex: number of its town, -1 none
    private List<List<int>> _towns = [];      // the hexes of each town, port included

    private int N => _m.N;

    // ---------------------------------------------------------------- the checks

    /// <summary>Runs every rule. The passed ones are in the result too.</summary>
    public IReadOnlyList<Finding> Check()
    {
        _found = [];
        FindTowns();
        CheckRegions();
        CheckTowns();
        CheckLines();
        CheckGround();
        CheckShapes();
        return _found.OrderBy(f => Array.FindIndex(Rules, r => r.Code == f.Code)).ToList();
    }

    private void Add(string code, IEnumerable<(int Cell, string Note)> at, string detail = "")
    {
        var list = at.ToList();
        Add(code, list.Count, list, detail);
    }

    private void Add(string code, IEnumerable<int> at, string detail = "") => Add(code, at.Select(i => (i, "")), detail);
    private void Add(string code, bool broken, string detail = "") => Add(code, broken ? 1 : 0, [], detail);

    private void Add(string code, int count, List<(int Cell, string Note)> at, string detail, Level? level = null)
    {
        var rule = Rules.First(r => r.Code == code);
        var canFix = count > 0 && rule.Fix is not null && at.Count > 0;
        _found.Add(new Finding(code, rule.Name, count > 0 ? level ?? rule.Level : Level.Passed, count, at, rule.Effect, rule.HowTo, canFix, canFix && rule.InFixAll, detail));
    }

    private void CheckRegions()
    {
        int land = _m.LandRegions.Count, all = land + _m.SeaRegions.Count;
        Add("A1", _m.W % 4 != 0, $"{_m.W} x {_m.H} hexes");
        Add("A2", _m.W > 2048);
        Add("A3", _m.MapName is "3k_dlc07_main_map" or "3k_main_map" or "3k_dlc04_main_map", _m.MapName);

        var none = Cells(i => _m.Region[i] < 0);
        if (none.Count > N / 50) Add("B1", none.Count, [], "a large area: paint the region layer first");
        else Add("B1", none);
        Add("B2", all > 511, $"{land} land, {_m.SeaRegions.Count} sea");
        Add("B3", all > 1023);
        var first = new int[all];              // a hex of each region
        Array.Fill(first, -1);
        for (var i = N - 1; i >= 0; i--) if (InRange(_m.Region[i])) first[_m.Region[i]] = i;
        var missing = Enumerable.Range(0, all).Where(r => first[r] < 0).ToList();
        Add("B4", missing.Count, [], string.Join(", ", missing.Take(4).Select(_m.RegionName)) + (missing.Count > 4 ? ", ..." : ""));
        Add("B5", Cells(i => _m.Terr[i] != LogicMap.Sea && _m.Region[i] >= land));
        Add("B6", Cells(i => _m.Terr[i] == LogicMap.Sea && _m.Region[i] >= 0 && _m.Region[i] < land));
        Add("B11", _m.RegionsSorted ? [] : [(0, "the whole list")]);
        if (none.Count > N / 50 || all == 0) return;     // the rest needs painted regions

        // pathfinding cuts a region into pieces of one kind of ground each
        var kind = new int[N];
        for (var i = 0; i < N; i++)
            kind[i] = _m.Imp[i] > 0 ? 7 : _m.Terr[i] switch { LogicMap.Land => _m.Bridge[i] > 0 ? 3 : 0, LogicMap.Sea => 4, LogicMap.Beach => 1, _ => 6 };
        var (piece, size) = Pieces(i => _m.Region[i] >= 0, (a, b) => _m.Region[a] == _m.Region[b] && kind[a] == kind[b]);
        var pieces = new int[all];
        var large = new List<(int, string)>();
        var seen = new bool[size.Count];
        for (var i = 0; i < N; i++)
        {
            if (piece[i] < 0 || seen[piece[i]]) continue;
            seen[piece[i]] = true;
            if (InRange(_m.Region[i])) pieces[_m.Region[i]]++;
            if (size[piece[i]] > 2500 && _m.Terr[i] == LogicMap.Land && _m.Imp[i] == 0) large.Add((i, $"{_m.RegionName(_m.Region[i])}: {size[piece[i]]} hexes"));
        }
        // the 1023-region layout has room for 63 pieces, CA's own for 127
        var split = Enumerable.Range(0, all).Where(r => pieces[r] > 63).Select(r => (first[r], $"{_m.RegionName(r)}: {pieces[r]} pieces")).ToList();
        Add("B7", split.Count, split, $"at most {pieces.Max()}", all > 511 ? Level.Error : null);
        Add("B8", large);

        var home = _towns.Select(t => t.Where(i => !Port(i)).Select(i => _m.Region[i]).DefaultIfEmpty(-1).Last()).ToArray();
        var perRegion = home.Where(r => r >= 0).GroupBy(r => r).ToDictionary(g => g.Key, g => g.Count());
        Add("C1", TownsWhere(t => home[t] >= 0 && perRegion[home[t]] > 1));

        var bounds = new (int Left, int Right, int Bottom, int Top)[all];
        Array.Fill(bounds, (int.MaxValue, -1, int.MaxValue, -1));
        for (var i = 0; i < N; i++)
        {
            if (!InRange(_m.Region[i])) continue;
            ref var b = ref bounds[_m.Region[i]];
            int c = i % _m.W, r = i / _m.W;
            b = (Math.Min(b.Left, c), Math.Max(b.Right, c), Math.Min(b.Bottom, r), Math.Max(b.Top, r));
        }
        Add("C2", Cells(i =>
        {
            if (!Port(i) || !InRange(home[_town[i]])) return false;
            var b = bounds[home[_town[i]]];
            int c = i % _m.W, r = i / _m.W;
            return c < b.Left || c > b.Right || r < b.Bottom || r > b.Top;
        }));

        bool InRange(int r) => r >= 0 && r < all;
    }

    private void CheckTowns()
    {
        Add("C3", Cells(i => Town(i) && _m.Imp[i] > 0));
        Add("C4", Cells(i => Town(i) && !Port(i) && _m.Terr[i] == LogicMap.Sea));
        Add("C5", Cells(i => Town(i) && _m.River[i] > 0));

        var (area, main) = Reachable();
        Add("C6", TownsWhere(t => !_towns[t].Any(i => area[i] == main || Any(i, j => area[j] == main))));

        // a town alone on its island has nowhere for a road to go
        var (island, _) = Pieces(i => Walkable(i) && _m.Terr[i] != LogicMap.Sea, Linked);
        var islands = _towns.Select(t => t.Concat(t.SelectMany(Around)).Select(i => island[i]).Where(k => k >= 0).ToHashSet()).ToArray();
        var townsOn = islands.SelectMany(s => s).GroupBy(k => k).ToDictionary(g => g.Key, g => g.Count());
        Add("C7", TownsWhere(t => !Within(_towns[t], 2, i => _m.Road[i] > 0) && islands[t].Any(k => townsOn[k] > 1)));
        Add("C8", Cells(i => Town(i) && !Port(i) && _m.Sprawl[i] == 0));
        Add("C9", TownsWhere(t => _towns[t].Any(i => !Port(i)) && !RingsOk(_towns[t])));
        var hasPort = _towns.Select(t => t.Any(Port)).ToArray();
        Add("C10", Cells(i => _m.Terr[i] == LogicMap.Beach && !Town(i) && Any(i, j => _town[j] >= 0 && !hasPort[_town[j]])));
        var (sprawl, loose) = LooseSprawl();
        Add("C12", FirstOf(sprawl, k => loose[k]).Select(i => (i, _m.RegionName(_m.Region[i]))));
    }

    private void CheckLines()
    {
        Add("D1", Cells(i => _m.Road[i] > 0 && _m.Imp[i] > 0));
        Add("D2", Cells(i => _m.Road[i] > 0 && _m.Terr[i] == LogicMap.Sea));
        Add("D3", Cells(i => _m.River[i] > 0 && _m.Terr[i] == LogicMap.Sea));
        Add("D4", Cells(i => HalfEdge(_m.Road, i)));
        Add("D5", Cells(i => HalfEdge(_m.River, i)));
        Add("D6", Cells(i => _m.Road[i] > 0 && _m.Terr[i] == LogicMap.Cliff && _m.Bridge[i] == 0));
        Add("D7", Cells(i =>
        {
            for (var d = 0; d < 6; d++)
                if (Has(_m.Road[i], d) && Nb(i, d) is >= 0 and var j && !(Linked(i, j) && Walkable(i) && Walkable(j))) return true;
            return false;
        }));
        Add("D8", !_m.Bridge.Any(b => b > 0));
        var trade = _m.Trade.Any(t => t > 0);
        Add("D9", !trade);
        Add("D10", Cells(i => HalfEdge(_m.Trade, i)));
        Add("D11", TownsWhere(t => trade && !Within(_towns[t], 2, i => _m.Trade[i] > 0)));
        Add("D12", !_m.Ground.Any(g => g >= 0 && g < _m.Grounds.Count && _m.Grounds[g].StartsWith("river_navigable_", StringComparison.Ordinal)));

        // rivers one hex wide: in CA's map all 159 crossings are straight, and river\junction1_mirror is unfinished
        Add("G1", Cells(i => _m.River[i] > 0 && _m.Road[i] > 0 && !CrossesStraight(i)));
        Add("G2", Cells(i => _m.River[i] is 0b010101 or 0b101010 && Nb(i, Has(_m.River[i], 0) ? 0 : 3) is >= 0 and var j
                             && (int.PopCount(_m.River[j]) >= 3 || _m.Road[j] > 0)));
        Add("G3", SmallPieces(i => _m.River[i] > 0, 4));
    }

    private void CheckGround()
    {
        Add("E1", Cells(i => _m.Terr[i] != LogicMap.Sea && NoClimate(i)));
        Add("E2", Cells(i => _m.Terr[i] == LogicMap.Sea && NoClimate(i)));
        Add("E3", Cells(i => _m.Terr[i] != LogicMap.Sea && _m.Ground[i] < 0));
        Add("E4", Cells(WrongGround));
    }

    private void CheckShapes()
    {
        var (tips, bars) = ThinLand();
        Add("F1", tips.Select(Place));
        Add("F2", bars.Select(Place));
        Add("F3", SmallPieces(i => _m.Terr[i] != LogicMap.Sea, 9));
        var shut = SealedAreas();
        var large = shut.Where(p => p.Count > SealedMax).ToList();
        Add("F4", shut.Where(p => p.Count <= SealedMax).Select(Place),
            large.Count > 0 ? $"{large.Count} larger closed areas (up to {large.Max(p => p.Count)} hexes) are not counted: usually wilderness outside the borders" : "");
        Add("F5", SmallPieces(i => _m.Terr[i] == LogicMap.Sea, 3));

        static (int, string) Place(List<int> p) => (p[0], $"{p.Count} hexes");
    }

    // ---------------------------------------------------------------- hexes

    private int Nb(int i, int d) => _m.Nb[i * 6 + d];
    private static bool Has(int edges, int d) => (edges >> d & 1) != 0;
    private bool Town(int i) => _m.Slot[i] >= 0;
    private bool Port(int i) => _m.Slot[i] == LogicMap.PortSlot;

    private IEnumerable<int> Around(int i)
    {
        for (var d = 0; d < 6; d++) if (Nb(i, d) is >= 0 and var j) yield return j;
    }

    private bool Any(int i, Func<int, bool> f)
    {
        for (var d = 0; d < 6; d++) if (Nb(i, d) is >= 0 and var j && f(j)) return true;
        return false;
    }

    private List<int> Cells(Func<int, bool> f)
    {
        var l = new List<int>();
        for (var i = 0; i < N; i++) if (f(i)) l.Add(i);
        return l;
    }

    /// <summary>True when a hex at most <paramref name="steps"/> from the given ones passes.</summary>
    private bool Within(IEnumerable<int> from, int steps, Func<int, bool> f)
    {
        var seen = from.ToHashSet();
        var edge = seen.ToList();
        for (; ; steps--)
        {
            if (edge.Any(f)) return true;
            if (steps == 0) return false;
            edge = edge.SelectMany(Around).Where(seen.Add).ToList();
        }
    }

    /// <summary>The connected pieces of the hexes that pass: a number per hex (-1 = did not pass) and each piece's size.</summary>
    private (int[] Piece, List<int> Size) Pieces(Func<int, bool> on, Func<int, int, bool>? link = null)
    {
        var piece = new int[N];
        for (var i = 0; i < N; i++) piece[i] = on(i) ? -2 : -1;
        var size = new List<int>();
        var open = new Queue<int>();
        for (var start = 0; start < N; start++)
        {
            if (piece[start] != -2) continue;
            var count = 0;
            piece[start] = size.Count;
            open.Enqueue(start);
            while (open.TryDequeue(out var i))
            {
                count++;
                for (var d = 0; d < 6; d++)
                {
                    var j = Nb(i, d);
                    if (j < 0 || piece[j] != -2 || link is not null && !link(i, j)) continue;
                    piece[j] = size.Count;
                    open.Enqueue(j);
                }
            }
            size.Add(count);
        }
        return (piece, size);
    }

    /// <summary>The hexes of every wanted piece.</summary>
    private List<List<int>> Groups(int[] piece, Func<int, bool> want)
    {
        var groups = new Dictionary<int, List<int>>();
        for (var i = 0; i < N; i++)
        {
            if (piece[i] < 0 || !want(piece[i])) continue;
            if (!groups.TryGetValue(piece[i], out var l)) groups[piece[i]] = l = [];
            l.Add(i);
        }
        return [.. groups.Values];
    }

    private IEnumerable<int> FirstOf(int[] piece, Func<int, bool> want) => Groups(piece, want).Select(g => g[0]);

    private IEnumerable<(int, string)> SmallPieces(Func<int, bool> on, int most)
    {
        var (piece, size) = Pieces(on);
        return FirstOf(piece, k => size[k] <= most).Select(i => (i, $"{size[piece[i]]} hexes"));
    }

    // ---------------------------------------------------------------- what the game makes of a hex

    /// <summary>Whether an army steps from one hex to the next, passability aside.</summary>
    private bool Linked(int i, int j)
    {
        int a = _m.Terr[i], b = _m.Terr[j];
        if (a == LogicMap.Land && b == LogicMap.Land) return _m.River[i] == 0 || _m.River[j] == 0 || _m.Bridge[i] > 0;
        if (a == LogicMap.Cliff || b == LogicMap.Cliff) return a == LogicMap.Land || b == LogicMap.Land;
        if (a == LogicMap.Beach && b == LogicMap.Beach) return false;
        return a == b || a == LogicMap.Beach || b == LogicMap.Beach;      // land and sea meet at a beach only
    }

    private bool Walkable(int i) => _m.Terr[i] == LogicMap.Cliff ? _m.Bridge[i] > 0 : _m.Imp[i] == 0;

    /// <summary>The areas an army can go around in, ships included, and the number of the largest.</summary>
    private (int[] Area, int Main) Reachable()
    {
        var (area, size) = Pieces(Walkable, Linked);
        return (area, size.Count == 0 ? -2 : size.IndexOf(size.Max()));
    }

    /// <summary>True when the hex has a road / river / trade edge in this direction and the hex there does not have the other
    /// half. A river's edge from the shore into the sea is its mouth, not a gap.</summary>
    private bool HalfEdge(int[] edges, int i, int d)
    {
        if (!Has(edges[i], d)) return false;
        var j = Nb(i, d);
        return j < 0 || !Has(edges[j], (d + 3) % 6)
               && !(edges == _m.River && _m.Terr[i] is LogicMap.Beach or LogicMap.Cliff && _m.Terr[j] == LogicMap.Sea);
    }

    private bool HalfEdge(int[] edges, int i)
    {
        for (var d = 0; d < 6; d++) if (HalfEdge(edges, i, d)) return true;
        return false;
    }

    /// <summary>The river goes straight through and the road has one hex on each side of it.</summary>
    private bool CrossesStraight(int i)
    {
        var road = 0;
        for (var d = 0; d < 6; d++) if (Nb(i, d) is >= 0 and var j && _m.Road[j] > 0) road |= 1 << d;
        for (var d = 0; d < 3; d++)
            if (_m.River[i] == (1 << d | 1 << d + 3))
                return Has(road, d + 1) != Has(road, d + 2) && Has(road, (d + 4) % 6) != Has(road, (d + 5) % 6) && !Has(road, d) && !Has(road, d + 3);
        return false;
    }

    private bool NoClimate(int i) => _m.Climate[i] < 0 || _m.Climate[i] < _m.Climates.Count && _m.Climates[_m.Climate[i]] == "default";
    private bool WaterGround(int i) => _m.Ground[i] >= _m.LandGrounds;

    private bool WrongGround(int i) => _m.Terr[i] switch
    {
        LogicMap.Sea => !WaterGround(i) && (_m.Ground[i] < 0 || _m.Grounds[_m.Ground[i]] != "river_navigable_crossing"),
        LogicMap.Land => WaterGround(i),
        _ => false,
    };

    // ---------------------------------------------------------------- towns

    private void FindTowns()
    {
        (_town, var size) = Pieces(Town);
        _towns = size.Select(n => new List<int>(n)).ToList();
        for (var i = 0; i < N; i++) if (_town[i] >= 0) _towns[_town[i]].Add(i);
    }

    private IEnumerable<(int, string)> TownsWhere(Func<int, bool> f) =>
        Enumerable.Range(0, _towns.Count).Where(f).Select(t => (_towns[t][0], _m.RegionName(_m.Region[_towns[t][0]])));

    /// <summary>The pieces of town area, and for each whether it is without a town.</summary>
    private (int[] Piece, bool[] Loose) LooseSprawl()
    {
        var (piece, size) = Pieces(i => _m.Sprawl[i] > 0);
        var loose = new bool[size.Count];
        Array.Fill(loose, true);
        for (var i = 0; i < N; i++) if (piece[i] >= 0 && Town(i)) loose[piece[i]] = false;
        return (piece, loose);
    }

    /// <summary>The town's hexes in its own region, the ring around them and the ring around that.</summary>
    private (HashSet<int> Town, HashSet<int> Inner, HashSet<int> Outer) Rings(List<int> town)
    {
        var region = _m.Region[town.FirstOrDefault(i => !Port(i), town[0])];
        var own = town.Where(i => _m.Region[i] == region).ToHashSet();
        var inner = own.SelectMany(Around).Where(i => !own.Contains(i)).ToHashSet();
        var outer = inner.SelectMany(Around).Where(i => !own.Contains(i) && !inner.Contains(i)).ToHashSet();
        return (own, inner, outer);
    }

    private bool Blocked(int i) => _m.River[i] > 0 || _m.Imp[i] > 0 || _m.Terr[i] != LogicMap.Land;

    /// <summary>The game gives a town its name plate and zone of control only when the open ground of the inner ring is one
    /// stretch, and an obstacle in the outer ring touches one in the inner ring. (Straight out from a corner it need not:
    /// CA's map has 23 of those.)</summary>
    private bool RingsOk(List<int> town)
    {
        var (_, inner, outer) = Rings(town);
        return Stretches(inner.Where(i => !Blocked(i))) == 1
               && outer.All(i => !Blocked(i) || Any(i, j => inner.Contains(j) && Blocked(j)) || Around(i).Count(inner.Contains) < 2);
    }

    /// <summary>In how many connected parts the hexes lie.</summary>
    private int Stretches(IEnumerable<int> cells)
    {
        var left = cells.ToHashSet();
        var open = new Stack<int>();
        var n = 0;
        while (left.Count > 0)
        {
            n++;
            open.Push(left.First());
            left.Remove(open.Peek());
            while (open.TryPop(out var i))
                foreach (var j in Around(i)) if (left.Remove(j)) open.Push(j);
        }
        return n;
    }

    // ---------------------------------------------------------------- shapes

    /// <summary>Land one hex wide: the parts that hang on the land at one end only, and those with land at both ends.</summary>
    private (List<List<int>> Tips, List<List<int>> Bars) ThinLand()
    {
        bool Dry(int i) => _m.Terr[i] != LogicMap.Sea;
        var inland = new bool[N];
        for (var i = 0; i < N; i++) inland[i] = Dry(i) && !Any(i, j => !Dry(j));
        var (piece, size) = Pieces(i => Dry(i) && !inland[i] && !Any(i, j => inland[j]));
        var (tips, bars) = (new List<List<int>>(), new List<List<int>>());
        foreach (var part in Groups(piece, k => size[k] >= 2))
        {
            var ends = Stretches(part.SelectMany(Around).Where(j => Dry(j) && piece[j] < 0));
            if (ends > 1) bars.Add(part);
            else if (ends == 1 && !part.Any(i => Town(i) || _m.Road[i] > 0 || _m.Sprawl[i] > 0)) tips.Add(part);
        }
        return (tips, bars);
    }

    private const int SealedMax = 500;     // larger closed areas are usually wilderness outside the borders

    /// <summary>Walkable land of three hexes or more that nothing reaches and that has no town.</summary>
    private List<List<int>> SealedAreas()
    {
        var (area, main) = Reachable();
        var (piece, size) = Pieces(i => Walkable(i) && _m.Terr[i] != LogicMap.Sea, Linked);
        var open = new bool[size.Count];
        for (var i = 0; i < N; i++) if (piece[i] >= 0 && (area[i] == main || Any(i, j => area[j] == main))) open[piece[i]] = true;
        return Groups(piece, k => !open[k] && size[k] >= 3).Where(p => !p.Any(Town)).ToList();
    }
}
