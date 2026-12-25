using Atlas3K.Formats.Maps;

namespace Atlas3K.Core.Campaign.TileMapCheck;

/// <summary>Counts from a simulated Tilemap run. PlacedPerPass uses BOB's log names (large, transition, junction,
/// link_target, linked, all). BobFailedMessages (BOB's "Failed to find tile for point" lines) is approximate.</summary>
public sealed record TileMatchSummary(int Placed, int BobFailedMessages, IReadOnlyDictionary<string, int> PlacedPerPass, int NoTilePoints);

/// <summary>One placed tile: the variation's model folder, its scan origin (tile-map pixel, y = 0 south), rotation
/// (0x10/0x20/0x40/0x80), climate index and layer (1 = the tile, 2 = an also-place tile under it).</summary>
/// <param name="AnchorX">First covered point (sub-tiles in row order, north row first), where BOB stores the instance.</param>
public sealed record SimulatedTile(string Location, int X, int Y, int Rotation, int Climate, int Layer, int AnchorX, int AnchorY);

public sealed record TileMatchResult(TileMatchSummary Summary, IReadOnlyList<(int X, int Y)> NoTile, IReadOnlyList<SimulatedTile> Tiles)
{
    /// <summary>The hexes holding the no-tile points (each hex once), [col, row].</summary>
    public IReadOnlyList<int[]> NoTileHexes(HexTileMap map)
    {
        var seen = new HashSet<int>();
        var result = new List<int[]>();
        foreach (var (x, y) in NoTile)
        {
            // internal y is from the south; image row = H-1-y
            var imageRow = map.PixelHeight - 1 - y;
            var col = x / 2;
            var row = (2 * map.Height - imageRow - (col & 1)) / 2;
            if (col < 0 || col >= map.Width || row < 0 || row >= map.Height) continue;
            if (seen.Add(row * map.Width + col)) result.Add([col, row]);
        }
        return result;
    }
}

/// <summary>
/// Port of BOB's campaign tile matching, WARSCAPE::EDITOR_TILE_MAP::build_tile_map (warscape.modder.x64.dll; notes
/// in docs/bob_tile_matching.md, decompiles in research/bob_re/editor_tile_map, tilematch*). Tile-map pixels are the
/// points; each pixel's exact RGB picks a placement group (tile set, tile or variation colour). Passes large,
/// transition, junction, link target, linked and all place tiles whose sub-tiles all fall in one group, whose
/// links (TLT_EQUALS / TLT_NOT_EQUALS) agree with the neighbours and with the link map earlier tiles left.
/// Same database order, introsort, xoroshiro128+ seed and quirks as BOB. Checked against BOB runs: vanilla per-pass
/// counts large/transition/junction/link-target are exact, linked/all within 0.05%, and the uncovered points are
/// BOB's (vanilla 175 of 176, main190 all 54 plus 4). Which of several equally ranked edge tiles BOB tries first is
/// not reproduced yet (~12% of records differ in variant or rotation), and with it BobFailedMessages, which depends on
/// the last candidate of the final pass, is approximate.
/// </summary>
public sealed class TileMatchSimulator
{
    private const int Invalid = -1;

    private sealed class Tile
    {
        public required CampaignTile Source;
        public int Index;                 // position after TILE_DATABASE::sort
        public int Set;                   // tile-set index
        public int W, H;
        public bool[] Mask = [];          // row-major, row 0 north; empty = all valid
        public bool Masked => Mask.Length != 0;
        public bool MaskOk;               // mask length == W*H (else every masked sub-tile is invalid)
        public int ValidCount;
        public Link[] Links = [];
        public (int Set, int X, int Y)[] Targets = [];
        public bool RandomRotatable;
        public int VariationCount;
        public string Variation0 = "";
        public (int Set, int Lx, int Ly, int Tx, int Ty)[] LinkEntries = [];   // EDITOR_TILE_MAP this+0x68
        public bool[] MatchesGroup = [];  // TILE_PLACEMENT_GROUPS::matches(group, variation(0))
        // per rotation (0-3): the covered sub-tiles (unmasked: all, masked: the valid ones) in row order, north row
        // first, as offsets from the origin; the links' and targets' points the same way
        public int[][] Dx = [], Dy = [];
        public int[][] LinkDx = [], LinkDy = [], TargetDx = [], TargetDy = [];
        public int[] LinkAs = [];         // per link: index of the link set's link_as set, Invalid if none

        public bool SubtileValid(int col, int row)
        {
            if (col < 0 || row < 0 || col >= W || row >= H) return false;
            if (Mask.Length == 0) return true;
            return MaskOk && Mask[row * W + col];
        }
    }

    private sealed record Link(int Set, int X, int Y, int BaseX, int BaseY, bool IsEntry, int BlendSize, bool NoOfflineBlend, bool EqualsTest);

    private sealed class Group
    {
        public uint Rgb;
        public int[] Sets = [];           // tile-set list
        public int[] Tiles = [];          // tiles of the variation list (one entry per variation)
        public string[] VariationKeys = [];
        public string LinkAs = "";        // PLACEMENT_GROUP link_as_set (xml groups only)
    }

    /// <summary>A placement group loaded from a tile_placement_groups.xml (TILE_PLACEMENT_GROUPS::load_and_merge appends
    /// these after the database's own groups): colour 0xRRGGBB, link_as_set, tile-set names, variation locations.</summary>
    public sealed record ExtraGroup(uint Rgb, string LinkAs, IReadOnlyList<string> TileSets, IReadOnlyList<string> Variations);

    /// <summary>An explicit_tiles.txt tile (EDITOR_TILE_MAP::add_explicit_tiles, placed before the passes): variation
    /// location, top-left of the footprint in image space, rotation code 0x10/0x20/0x40/0x80.</summary>
    public sealed record ExplicitTile(string Location, int ImageX, int ImageY, int Rotation);

    /// <summary>EDITOR_TILE_MAP::is_campaign: false for battle maps, which skip the campaign-only junction-pass 2×2 rule.</summary>
    public bool IsCampaign { get; init; } = true;

    /// <summary>Diagnostics: stop the run (Run returns the partial state) once this many tiles are placed; -1 = off.</summary>
    public int StopAfterPlacements { get; init; } = -1;

    private sealed class StopRun : Exception;

    /// <summary>explicit_tiles.txt tiles (battle maps); none on the campaign path.</summary>
    public IReadOnlyList<ExplicitTile> ExplicitTiles { get; init; } = [];

    private readonly IReadOnlyList<ExtraGroup> _extraGroups = [];
    private readonly Func<string, int>? _listingRank;

    private readonly CampaignTileDatabase _db;
    private readonly Tile[] _tiles;
    private readonly Group[] _groups;
    private readonly Dictionary<uint, int> _groupByRgb = new();
    private readonly string[] _setLinkAs;
    private readonly Dictionary<string, int> _setByName;
    private readonly int[] _alsoPlace;    // set → also_place set index, -1 none
    private readonly int _setCount;
    private readonly int[] _linkAsId;     // set → id of its link_as name (equal ids = equal names)
    private readonly bool[] _matchesLinkAs;   // [group * set count + set]: MatchesLinkAs

    public IReadOnlyList<string> Messages => _messages;
    public Action<string>? Log { get; init; }
    /// <summary>Run only the first n passes (large, transition, junction, link target, linked, all); diagnostics.</summary>
    public int MaxPasses { get; init; } = 6;
    /// <summary>Checked once per scanned row.</summary>
    public CancellationToken Cancel { get; init; }
    private readonly List<string> _messages = [];

    /// <param name="listingRank">VFS listing group of a tile file (lower first): BOB lists the packs' tiles, then the
    /// kit's loose working_data ones (battle _assembly_kit entries). Null = all files in one group.</param>
    public TileMatchSimulator(CampaignTileDatabase db, IReadOnlyList<ExtraGroup>? extraGroups = null, Func<string, int>? listingRank = null)
    {
        _db = db;
        _extraGroups = extraGroups ?? [];
        _listingRank = listingRank;
        _setCount = db.TileSets.Count;
        _setByName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < _setCount; i++) _setByName.TryAdd(db.TileSets[i].Name, i);
        _setLinkAs = db.TileSets.Select(s => s.LinkAs).ToArray();
        _alsoPlace = db.TileSets.Select(s => s.AlsoPlaceTileSet.Length > 0 && _setByName.TryGetValue(s.AlsoPlaceTileSet, out var a) ? a : -1).ToArray();

        // TILE_DATABASE: tiles in VFS listing order (lower-case file name, ordinal: '_' before letters), then
        // TILE_DATABASE::sort
        var tiles = db.Tiles.OrderBy(t => _listingRank?.Invoke(t.File) ?? 0)
            .ThenBy(t => t.File.ToLowerInvariant(), StringComparer.Ordinal).Select(Build).ToArray();
        MsvcSort.Sort(tiles, DatabaseLess);
        for (var i = 0; i < tiles.Length; i++) tiles[i].Index = i;
        _tiles = tiles;

        foreach (var t in _tiles) BuildLinkEntries(t);
        _groups = BuildGroups();
        foreach (var t in _tiles)
        {
            t.MatchesGroup = new bool[_groups.Length];
            for (var g = 0; g < _groups.Length; g++)
                t.MatchesGroup[g] = _groups[g].Sets.Contains(t.Set) || _groups[g].VariationKeys.Contains(VariationKey(t.Source, 0));
        }

        var linkAsIds = new Dictionary<string, int>(StringComparer.Ordinal);
        _linkAsId = _setLinkAs.Select(name => linkAsIds.TryGetValue(name, out var id) ? id : linkAsIds[name] = linkAsIds.Count).ToArray();
        _matchesLinkAs = new bool[_groups.Length * _setCount];
        for (var g = 0; g < _groups.Length; g++)
            for (var s = 0; s < _setCount; s++)
                _matchesLinkAs[g * _setCount + s] = MatchesLinkAs(g, s);
    }

    private int SetIndex(string name) => _setByName.TryGetValue(name, out var i) ? i : Invalid;

    private Tile Build(CampaignTile t)
    {
        var tile = new Tile
        {
            Source = t, Set = SetIndex(t.TileSet), W = t.Width, H = t.Height,
            Mask = t.Mask.Select(c => c == '1').ToArray(),
            RandomRotatable = t.RandomRotatable, VariationCount = t.Variations.Count,
            Variation0 = t.Variations.Count > 0 ? t.Variations[0].Location : "",
            Links = t.Links.Select(l => new Link(SetIndex(l.LinkSet), l.X, l.Y, l.BaseX, l.BaseY, l.IsEntry, l.BlendSize, l.NoOfflineBlend, l.TestEquals)).ToArray(),
            Targets = t.LinkTargets.Select(x => (SetIndex(x.TargetSet), x.X, x.Y)).ToArray(),
        };
        tile.MaskOk = tile.Mask.Length == tile.W * tile.H;
        for (var r = 0; r < tile.H; r++)
            for (var c = 0; c < tile.W; c++)
                if (tile.SubtileValid(c, r)) tile.ValidCount++;

        tile.Dx = new int[4][]; tile.Dy = new int[4][];
        tile.LinkDx = new int[4][]; tile.LinkDy = new int[4][];
        tile.TargetDx = new int[4][]; tile.TargetDy = new int[4][];
        for (var rot = 0; rot < 4; rot++)
        {
            var cells = new List<(int, int)>();
            for (var row = 0; row < tile.H; row++)
                for (var col = 0; col < tile.W; col++)
                    if (!tile.Masked || tile.SubtileValid(col, row)) cells.Add(Rotate(tile.W, tile.H, rot, col, tile.H - row - 1));
            tile.Dx[rot] = cells.Select(c => c.Item1).ToArray();
            tile.Dy[rot] = cells.Select(c => c.Item2).ToArray();
            var links = tile.Links.Select(l => Rotate(tile.W, tile.H, rot, l.X, tile.H - l.Y - 1)).ToArray();
            tile.LinkDx[rot] = links.Select(c => c.X).ToArray();
            tile.LinkDy[rot] = links.Select(c => c.Y).ToArray();
            var targets = tile.Targets.Select(x => Rotate(tile.W, tile.H, rot, x.X, tile.H - x.Y - 1)).ToArray();
            tile.TargetDx[rot] = targets.Select(c => c.X).ToArray();
            tile.TargetDy[rot] = targets.Select(c => c.Y).ToArray();
        }
        tile.LinkAs = tile.Links.Select(l => l.Set >= 0 ? SetIndex(_setLinkAs[l.Set]) : Invalid).ToArray();
        return tile;
    }

    private static string VariationKey(CampaignTile t, int v) => t.File + "#" + v;

    /// <summary>TILE_DATABASE::sort comparator: larger area first, then more link targets, then name (ordinal).
    /// BOB runs the sort before link targets are filled in: link_target_count() is 0 for every tile at that point
    /// (Frida dump of a vanilla Tilemap run, 2026-10-04, research/bob_re/frida_out), so the targets term never
    /// separates two tiles and the order is area, then name.</summary>
    private static bool DatabaseLess(Tile a, Tile b)
    {
        int areaA = a.W * a.H, areaB = b.W * b.H;
        if (areaA != areaB) return areaA > areaB;
        return string.CompareOrdinal(a.Source.Name, b.Source.Name) < 0;
    }

    /// <summary>EDITOR_TILE_MAP constructor: for each TLT_EQUALS link whose clamped point is one of the tile's
    /// targets of the same link_as set, remember (target set, link point, target point), both y-inverted.</summary>
    private void BuildLinkEntries(Tile t)
    {
        var entries = new List<(int, int, int, int, int)>();
        foreach (var l in t.Links)
        {
            if (!l.EqualsTest) continue;
            int lx = Math.Clamp(l.X, 0, Math.Max(0, t.W - 1)), ly = Math.Clamp(l.Y, 0, Math.Max(0, t.H - 1));
            foreach (var target in t.Targets)
            {
                if (target.X != lx || target.Y != ly) continue;
                if (l.Set < 0 || target.Set < 0 || _setLinkAs[l.Set] != _setLinkAs[target.Set]) continue;
                var s = SetIndex(_setLinkAs[target.Set]);
                if (s < 0) { _messages.Add($"Failed to find tile set {_setLinkAs[target.Set]} to link to {t.Source.Name}"); continue; }
                entries.Add((s, l.X, t.H - l.Y - 1, target.X, t.H - target.Y - 1));
            }
        }
        t.LinkEntries = [.. entries];
    }

    /// <summary>TILE_PLACEMENT_GROUPS::init_from_tile_database: a group per tile set, per coloured tile and per
    /// coloured variation (find_group: first exact RGB match wins).</summary>
    private Group[] BuildGroups()
    {
        var groups = new List<Group>();
        for (var s = 0; s < _setCount; s++)
            groups.Add(new Group { Rgb = _db.TileSets[s].Rgb, Sets = [s] });
        foreach (var t in _tiles)
            if (t.Source.Rgb != 0)
                groups.Add(new Group
                {
                    Rgb = t.Source.Rgb,
                    Tiles = Enumerable.Repeat(t.Index, t.VariationCount).ToArray(),
                    VariationKeys = Enumerable.Range(0, t.VariationCount).Select(v => VariationKey(t.Source, v)).ToArray(),
                });
        foreach (var t in _tiles)
            for (var v = 0; v < t.VariationCount; v++)
                if (t.Source.Variations[v].Rgb != 0)
                    groups.Add(new Group { Rgb = t.Source.Variations[v].Rgb, Tiles = [t.Index], VariationKeys = [VariationKey(t.Source, v)] });
        // tile_placement_groups.xml groups, merged after the database's (get_tiles: the listed variations, unique)
        foreach (var x in _extraGroups)
        {
            var tiles = new List<int>();
            var keys = new List<string>();
            foreach (var location in x.Variations)
            {
                var hit = FindVariation(location);
                if (hit is not { } h || keys.Contains(VariationKey(_tiles[h.Tile].Source, h.Variation))) continue;
                tiles.Add(h.Tile);
                keys.Add(VariationKey(_tiles[h.Tile].Source, h.Variation));
            }
            groups.Add(new Group
            {
                Rgb = x.Rgb, LinkAs = x.LinkAs,
                Sets = x.TileSets.Select(SetIndex).Where(s => s >= 0).ToArray(),
                Tiles = [.. tiles], VariationKeys = [.. keys],
            });
        }
        for (var g = 0; g < groups.Count; g++) _groupByRgb.TryAdd(groups[g].Rgb, g);
        return [.. groups];
    }

    /// <summary>TILE_DATABASE::tile_variation_from_location (case-insensitive, slashes either way, trailing one optional).</summary>
    private (int Tile, int Variation)? FindVariation(string location)
    {
        static string Norm(string s) => s.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
        var want = Norm(location);
        foreach (var t in _tiles)
            for (var v = 0; v < t.Source.Variations.Count; v++)
                if (Norm(t.Source.Variations[v].Location) == want) return (t.Index, v);
        return null;
    }

    /// <summary>The tile sets a group stands for (add_tile_sets_from_group).</summary>
    private IEnumerable<int> GroupSets(int g) => _groups[g].Sets.Concat(_groups[g].Tiles.Select(t => _tiles[t].Set)).Distinct();

    /// <summary>contains_link_as: a set (or a variation's tile's set) in the group links as the set's link_as.</summary>
    private bool MatchesLinkAs(int g, int set)
    {
        var name = _setLinkAs[set];
        if (_groups[g].LinkAs.Length > 0 && _groups[g].LinkAs == name) return true;
        foreach (var t in _groups[g].Tiles) if (_setLinkAs[_tiles[t].Set] == name) return true;
        foreach (var s in _groups[g].Sets) if (_setLinkAs[s] == name) return true;
        return false;
    }

    /// <summary>add_tiles_from_group: the variation list, then every variation of every tile in each set
    /// (database order). Entries are tiles, one per variation.</summary>
    private List<int> GroupTiles(int g)
    {
        var list = new List<int>(_groups[g].Tiles);
        foreach (var s in _groups[g].Sets)
            foreach (var t in _tiles)
                if (t.Set == s)
                    for (var v = 0; v < t.VariationCount; v++) list.Add(t.Index);
        return list;
    }

    // ------------------------------------------------------------------ state

    private int _w, _h;
    private int[] _group = [];            // per point, Invalid = no group
    private byte[] _climate = [];
    private int[] _layer1 = [];           // per point: placed tile index + 1 (0 = empty)
    private bool[] _layer2 = [];
    private (int MinX, int MinY, int MaxX, int MaxY)[] _box = [];
    // the link map, per point: set flags (bit = link_as set, bit set count = "linked"), and for the few points that
    // are link targets, up to 4 link points per set ((0, 0) = empty slot)
    private ulong[] _linkFlags = [];
    private readonly Dictionary<int, Dictionary<int, (int X, int Y)[]>> _linkPoints = new();
    private Xoroshiro _rng;
    private readonly List<SimulatedTile> _placed = [];
    private int _placedLayer1;
    private int[][] _pointsOf = [];       // per group: its points on this map, in scan order
    private int[] _stamps = [];           // per point: the last CollectOrigins call that added it
    private int _stamp;
    private readonly Tile[]?[] _passTiles = new Tile[]?[6];   // SelectTiles per pass (depends on the database only)
    private readonly Dictionary<(int Group, int Tile), List<int>> _matching = new();

    private static bool HasLink(ulong flags, int id) => (flags >> id & 1) != 0;

    private void AddLinkPoint(int p, int id, (int X, int Y) point)
    {
        _linkFlags[p] |= 1UL << id;
        if (!_linkPoints.TryGetValue(p, out var points)) _linkPoints[p] = points = new();
        if (!points.TryGetValue(id, out var pts)) points[id] = pts = new (int, int)[4];
        for (var i = 0; i < 4; i++)
            if (pts[i] == (0, 0)) { pts[i] = point; return; }
    }

    private struct Xoroshiro(ulong s0, ulong s1)
    {
        private ulong _s0 = s0, _s1 = s1;

        /// <summary>FUN_1803e2470: the seeding mix.</summary>
        public static Xoroshiro Seed(ulong a, ulong b)
        {
            if (a == 0 && b == 0) { a = 0x33001294d9708f82; b = 0xa524c8b000000004; }
            var t = a ^ b;
            return new Xoroshiro(ulong.RotateRight(a, 9) ^ (t << 14) ^ t, ulong.RotateRight(t, 28));
        }

        public ushort Next16()
        {
            var result = _s0 + _s1;
            var t = _s1 ^ _s0;
            _s0 = ulong.RotateLeft(_s0, 55) ^ t ^ (t << 14);
            _s1 = ulong.RotateLeft(t, 36);
            return (ushort)(result >> 48);
        }

        /// <summary>BOB's bounded draw: reject values ≤ 0xffff % n, then take the value mod n.</summary>
        public int Next(int n)
        {
            if (n <= 0) return 0;
            var threshold = 0xffff % n;
            int r;
            do r = Next16(); while (r <= threshold);
            return r % n;
        }
    }

    private int P(int x, int y) => y * _w + x;
    private int AlsoPlace(Tile t) => t.Set >= 0 ? _alsoPlace[t.Set] : -1;
    private bool Occupied(Tile t, int p) => AlsoPlace(t) >= 0 ? _layer2[p] : _layer1[p] != 0;

    /// <summary>TILE_MAP::rotate_in_tile_space (W, H = tile size; y counted from the tile's south row).</summary>
    private static (int X, int Y) Rotate(int w, int h, int rot, int x, int y) => rot switch
    {
        1 => (y, w - 1 - x),
        2 => (w - 1 - x, h - 1 - y),
        3 => (h - 1 - y, x),
        _ => (x, y),
    };

    private static int RotationCode(int rot) => rot switch { 1 => 0x20, 2 => 0x40, 3 => 0x80, _ => 0x10 };

    // ------------------------------------------------------------------ run

    /// <summary>Runs every pass on a tile map (climate: per image pixel, row-major from the top, as
    /// TileMapValidator.ClimateIndices returns).</summary>
    public TileMatchResult Run(HexTileMap map, byte[] climate)
    {
        _w = map.PixelWidth;
        _h = map.PixelHeight;
        var n = _w * _h;
        _group = new int[n];
        _climate = new byte[n];
        for (var y = 0; y < _h; y++)
            for (var x = 0; x < _w; x++)
            {
                var image = (_h - 1 - y) * _w + x;
                _group[P(x, y)] = _groupByRgb.TryGetValue(map.Pixels[image], out var g) ? g : Invalid;
                _climate[P(x, y)] = image < climate.Length ? climate[image] : (byte)0;
            }
        _layer1 = new int[n];
        _layer2 = new bool[n];
        _linkFlags = new ulong[n];
        _linkPoints.Clear();
        _placed.Clear();
        _placedLayer1 = 0;
        _pointsOf = PointsByGroup();
        _stamps = new int[n];
        _stamp = 0;
        _rng = Xoroshiro.Seed(0x12344332, 0x12344332);
        ScanTileAreas();
        AddExplicitTiles();

        var perPass = new Dictionary<string, int>();
        var failed = 0;
        try
        {
            foreach (var (pass, name) in new[] { (1, "large"), (2, "transition"), (3, "junction"), (4, "link_target"), (5, "linked"), (0, "all") }.Take(MaxPasses))
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                perPass[name] = Scan(pass, ref failed);
                Log?.Invoke($"{name}: {perPass[name]:N0} tiles, {sw.Elapsed.TotalSeconds:F1} s");
            }
        }
        catch (StopRun) { Log?.Invoke($"stopped after {StopAfterPlacements} placements"); }

        var noTile = new List<(int, int)>();
        for (var y = 0; y < _h; y++)
            for (var x = 0; x < _w; x++)
            {
                var p = P(x, y);
                if (_group[p] != Invalid && _layer1[p] == 0 && !_layer2[p]) noTile.Add((x, y));
            }
        var summary = new TileMatchSummary(perPass.Values.Sum(), failed, perPass, noTile.Count);
        return new TileMatchResult(summary, noTile, [.. _placed]);
    }

    /// <summary>EDITOR_TILE_MAP::add_explicit_tiles: y' = H − 1 − image y (load_explicit_tiles), the climate at (x, y'),
    /// then place_tile (TILE_MAP::place_tile + place_also_place_tiles) at (x, y' − h + 1), h = the tile's height
    /// (width at 0x20/0x80). No link map entry, no draw.</summary>
    private void AddExplicitTiles()
    {
        foreach (var e in ExplicitTiles)
        {
            var hit = FindVariation(e.Location);
            if (hit is not { } h) { _messages.Add($"explicit tile {e.Location}: not in the tile database"); continue; }
            var t = _tiles[h.Tile];
            int x = e.ImageX, y = _h - 1 - e.ImageY;
            if (x < 0 || y < 0 || x > _w || y > _h) { _messages.Add($"explicit tile error: tile {e.Location} ({x}, {y}) is outside the tilemap bounds."); continue; }
            var climate = x < _w && y < _h ? _climate[P(x, y)] : (byte)0;
            var rot = e.Rotation switch { 0x20 => 1, 0x40 => 2, 0x80 => 3, _ => 0 };
            var height = rot is 1 or 3 ? t.W : t.H;
            if (PlaceTile(t, x, y - height + 1, rot, climate, 1)) PlaceAlsoPlace(t, x, y - height + 1, rot, climate);
            else _messages.Add($"explicit tile error: tile {e.Location} ({x}, {y}) overlaps another tile.");
        }
    }

    /// <summary>Diagnostics: why <paramref name="location"/> can or cannot go at (x, y) now (y from the south): occupied,
    /// in-box, and per rotation the space and link checks (each link's point, group, placed tile, link state).</summary>
    public string Explain(string location, int x, int y)
    {
        var hit = FindVariation(location);
        if (hit is not { } h) return "not in the database";
        var t = _tiles[h.Tile];
        var p = P(x, y);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{t.Source.File} {t.W}x{t.H} masked={t.Masked} links={t.Links.Length} targets={t.Targets.Length} occupied={Occupied(t, p)} inbox={InBox(t, x, y)} group={_group[p]}");
        for (var r = 0; r < 4; r++)
        {
            int anchor = -1, g = Invalid;
            var space = SpaceFree(t, x, y, r, ref anchor, ref g);
            sb.AppendLine($"  rot {r}: space {space} links {LinksMatch(t, x, y, r)}");
            foreach (var l in t.Links)
            {
                var (rx, ry) = Rotate(t.W, t.H, r, l.X, t.H - l.Y - 1);
                int px = x + rx, py = y + ry;
                if (px < 0 || py < 0 || px >= _w || py >= _h) { sb.AppendLine($"    link {_db.TileSets[l.Set].Name} eq={l.EqualsTest} at {px},{py}: off map"); continue; }
                var q = P(px, py);
                var s = l.Set >= 0 ? SetIndex(_setLinkAs[l.Set]) : Invalid;
                var st = _linkFlags[q];
                var placed = _layer1[q];
                sb.AppendLine($"    link {(l.Set >= 0 ? _db.TileSets[l.Set].Name : "?")}->{(s >= 0 ? _setLinkAs[s] : "?")} eq={l.EqualsTest} at {px},{py}: group {_group[q]} " +
                              $"matchesLinkAs={(s >= 0 && _group[q] != Invalid ? MatchesLinkAs(_group[q], s) : false)} placed={(placed > 0 ? _tiles[placed - 1].Source.File : "-")} " +
                              $"state={(st == 0 ? "none" : st.ToString("x"))} has={(s >= 0 && HasLink(st, s))}");
            }
        }
        return sb.ToString();
    }

    private int[][] PointsByGroup()
    {
        var count = new int[_groups.Length];
        foreach (var g in _group)
            if (g != Invalid) count[g]++;
        var points = count.Select(c => new int[c]).ToArray();
        Array.Clear(count);
        for (var p = 0; p < _group.Length; p++)
            if (_group[p] is var g && g != Invalid) points[g][count[g]++] = p;
        return points;
    }

    /// <summary>scan_tile_areas: per tile set, the bounds (±128 points) of the points whose group stands for it.</summary>
    private void ScanTileAreas()
    {
        _box = Enumerable.Repeat((int.MaxValue, int.MaxValue, -int.MaxValue, -int.MaxValue), _setCount).ToArray();
        var setsOf = Enumerable.Range(0, _groups.Length).Select(g => GroupSets(g).ToArray()).ToArray();
        for (var y = 0; y < _h; y++)
            for (var x = 0; x < _w; x++)
            {
                var g = _group[P(x, y)];
                if (g == Invalid) continue;
                foreach (var s in setsOf[g])
                {
                    var b = _box[s];
                    _box[s] = (Math.Min(b.MinX, x - 128), Math.Min(b.MinY, y - 128), Math.Max(b.MaxX, x + 128), Math.Max(b.MaxY, y + 128));
                }
            }
    }

    private bool InBox(Tile t, int x, int y)
    {
        if (t.Set < 0) return false;
        var b = _box[t.Set];
        return x >= b.MinX && x <= b.MaxX && y >= b.MinY && y <= b.MaxY;
    }

    /// <summary>Tile files in a pass's candidate order (diagnostics).</summary>
    public IReadOnlyList<string> PassOrder(int pass) => SelectTiles(pass).Select(t => $"{t.Source.File} v{t.ValidCount} t{t.Targets.Length} l{t.Links.Length} r{(t.RandomRotatable ? 1 : 0)}").ToList();

    /// <summary>Tile files in database order (diagnostics).</summary>
    public IReadOnlyList<string> DatabaseOrder => _tiles.Select(t => t.Source.File).ToList();

    /// <summary>select_tiles_for_pass, then the pass sort (std::sort).</summary>
    private Tile[] SelectTiles(int pass)
    {
        var list = new List<Tile>();
        foreach (var t in _tiles)
        {
            if (pass == 4)
            {
                foreach (var l in t.Links)
                    foreach (var u in _tiles)
                        if (u.Links.Length == 0 && u.Set == l.Set && !list.Contains(u)) list.Add(u);
                continue;
            }
            if (pass == 5 && t.Links.Length == 0) continue;
            if (pass == 3)
            {
                var own = t.Set >= 0 ? _setLinkAs[t.Set] : "";
                // FUN_1803e6680 is "not equal": a target of another link_as set makes a junction
                var otherLinkAs = t.Targets.Any(x => x.Set >= 0 && _setLinkAs[x.Set] != own);
                var linkAsSet = t.Set >= 0 && _db.TileSets[t.Set].LinkAsSet.Length > 0 && t.Targets.Length > 0;
                if (!otherLinkAs && t.Targets.Length < 3 && !linkAsSet) continue;
            }
            if (pass == 2 && !t.Targets.Any(x => x.Set != t.Targets[0].Set)) continue;
            if (pass == 1 && !(t.Targets.Length == 0 && !t.Masked && t.W > 7 && t.H > 7)) continue;
            list.Add(t);
        }
        var array = list.ToArray();
        if (pass == 3) MsvcSort.Sort(array, (a, b) => a.Targets.Length < b.Targets.Length);
        else MsvcSort.Sort(array, (a, b) => a.ValidCount != b.ValidCount ? a.ValidCount > b.ValidCount : a.Targets.Length > b.Targets.Length);
        return array;
    }

    private int Scan(int pass, ref int failed)
    {
        var list = _passTiles[pass] ??= SelectTiles(pass);
        if (list.Length == 0) return 0;
        var placed = 0;
        if (pass == 0)
        {
            var origins = new List<int>();
            for (var i = 0; i < list.Length; i++)
            {
                var t = list[i];
                Cancel.ThrowIfCancellationRequested();
                origins.Clear();
                CollectOrigins(t, 0, _h, origins);
                origins.Sort();
                if (i < list.Length - 1)
                {
                    foreach (var p in origins)
                        if (TryFinal(t, p % _w, p / _w)) placed++;
                    continue;
                }
                // the last tile also counts the points in its box still without a tile
                if (t.Set < 0) continue;
                var b = _box[t.Set];
                var next = 0;
                for (var y = Math.Max(0, b.MinY); y <= Math.Min(_h - 1, b.MaxY); y++)
                    for (var x = Math.Max(0, b.MinX); x <= Math.Min(_w - 1, b.MaxX); x++)
                    {
                        var p = P(x, y);
                        while (next < origins.Count && origins[next] < p) next++;
                        if (next < origins.Count && origins[next] == p && TryFinal(t, x, y)) placed++;
                        if (_group[p] != Invalid && _layer1[p] == 0 && !_layer2[p]) failed++;
                    }
            }
            return placed;
        }

        // bands of rows (bounds the memory on any map size): the tiles worth testing at each point, in list order, as
        // chains (head per point, next per entry; entry 0 = end)
        const int band = 64;
        var head = new int[band * _w];
        var chain = new List<(int Tile, int Next)>();
        var found = new List<int>();
        for (var by = 0; by < _h; by += band)
        {
            var end = Math.Min(_h, by + band);
            var first = P(0, by);
            Array.Clear(head);
            chain.Clear();
            chain.Add(default);
            for (var i = list.Length - 1; i >= 0; i--)
            {
                Cancel.ThrowIfCancellationRequested();
                found.Clear();
                CollectOrigins(list[i], by, end, found);
                foreach (var p in found)
                {
                    chain.Add((i, head[p - first]));
                    head[p - first] = chain.Count - 1;
                }
            }
            for (var y = by; y < end; y++)
            {
                Cancel.ThrowIfCancellationRequested();
                for (var x = 0; x < _w; x++)
                {
                    var p = P(x, y);
                    int climate = _climate[p];
                    for (var e = head[p - first]; e != 0; e = chain[e].Next)
                    {
                        var t = list[chain[e].Tile];
                        if (!(pass == 3 || t.Masked || !Occupied(t, p))) continue;
                        if (!InBox(t, x, y)) continue;
                        if (!TestFinalPosition(t, x, y, out var rot, ref climate, out var group)) continue;
                        if (IsCampaign && pass == 3 && t.W == 2 && t.H == 2 && TwoHighStripBeside(x, y)) continue;
                        PlaceChosen(t, x, y, rot, climate, group);
                        placed++;
                        if (pass == 5) break;
                    }
                }
            }
        }
        return placed;
    }

    /// <summary>Adds the origins in rows [y0, y1) where the tile could go now, each once, in no particular order: for some
    /// rotation its first sub-tile is on a free point of a group it matches. At every other origin
    /// <see cref="TestFinalPosition"/> fails on that sub-tile without drawing a number, and points only ever get
    /// occupied, so leaving those out does not change the run.</summary>
    private void CollectOrigins(Tile t, int y0, int y1, List<int> origins)
    {
        if (t.ValidCount == 0)
        {
            // no sub-tile to fail on: every point is an origin
            for (var p = P(0, y0); p < P(0, y1); p++) origins.Add(p);
            return;
        }
        _stamp++;
        var also = AlsoPlace(t) >= 0;
        // every rotation of an unmasked tile covers its origin, which TestFinalPosition checks first
        for (var r = 0; r < (t.Masked ? 4 : 1); r++)
        {
            int dx = t.Masked ? t.Dx[r][0] : 0, dy = t.Masked ? t.Dy[r][0] : 0;
            int from = P(0, Math.Clamp(y0 + dy, 0, _h)), to = P(0, Math.Clamp(y1 + dy, 0, _h));
            for (var g = 0; g < _pointsOf.Length; g++)
            {
                var points = _pointsOf[g];
                if (points.Length == 0 || !t.MatchesGroup[g]) continue;
                var k = Array.BinarySearch(points, from);
                for (k = k < 0 ? ~k : k; k < points.Length && points[k] < to; k++)
                {
                    var q = points[k];
                    if (also ? _layer2[q] : _layer1[q] != 0) continue;
                    var x = q % _w - dx;
                    if ((uint)x >= (uint)_w) continue;
                    var p = P(x, q / _w - dy);
                    if (_stamps[p] == _stamp) continue;
                    _stamps[p] = _stamp;
                    origins.Add(p);
                }
            }
        }
    }

    /// <summary>Pass 0 at one point: the scan's checks, then test and place.</summary>
    private bool TryFinal(Tile t, int x, int y)
    {
        var p = P(x, y);
        if (!t.Masked && _layer1[p] != 0 && AlsoPlace(t) < 0) return false;
        if (!InBox(t, x, y)) return false;
        int climate = _climate[p];
        if (!TestFinalPosition(t, x, y, out var rot, ref climate, out var group)) return false;
        PlaceChosen(t, x, y, rot, climate, group);
        return true;
    }

    /// <summary>The campaign junction-pass rule for 2×2 tiles: skip when the column left (x-1) or right (x+2)
    /// holds a run of the same group exactly 2 points tall (y, y+1, not y-1 or y+2).</summary>
    private bool TwoHighStripBeside(int x, int y)
    {
        int G(int px, int py)
        {
            var i = py * _w + px;                // BOB indexes linearly (rows wrap)
            return i >= 0 && i < _group.Length ? _group[i] : int.MinValue;
        }
        var g = G(x, y);
        foreach (var cx in new[] { x - 1, x + 2 })
            if (G(cx, y) == g && G(cx, y + 1) == g && G(cx, y - 1) != g && G(cx, y + 2) != g) return true;
        return false;
    }

    /// <summary>collect_matching_tiles + random pick + place_tile + add_tile_to_link_map.</summary>
    private void PlaceChosen(Tile candidate, int x, int y, int rot, int climate, int group)
    {
        if (!_matching.TryGetValue((group, candidate.Index), out var matching))
        {
            matching = [];
            foreach (var ti in GroupTiles(group))
            {
                var u = _tiles[ti];
                if (u.W == candidate.W && u.H == candidate.H && u.Links.Length == candidate.Links.Length && AllLinksMatch(u, candidate))
                    matching.Add(ti);
            }
            _matching[(group, candidate.Index)] = matching;
        }
        var chosen = matching.Count > 0 ? _tiles[matching[_rng.Next(matching.Count)]] : candidate;
        if (PlaceTile(chosen, x, y, rot, climate, 1)) PlaceAlsoPlace(chosen, x, y, rot, climate);
        AddToLinkMap(candidate, x, y, rot, group);
    }

    /// <summary>TILE_DATABASE_TILE::all_links_match: same mask and every link of a has an identical one in b.</summary>
    private static bool AllLinksMatch(Tile a, Tile b)
    {
        if (a.Links.Length != b.Links.Length || a.Mask.Length != b.Mask.Length) return false;
        for (var i = 0; i < a.Mask.Length; i++) if (a.Mask[i] != b.Mask[i]) return false;
        foreach (var l in a.Links)
            if (!b.Links.Contains(l)) return false;
        return true;
    }

    /// <summary>TILE_MAP::place_tile: writes each valid sub-tile; stops (keeping what it wrote) at an occupied point.</summary>
    private bool PlaceTile(Tile t, int x, int y, int rot, int climate, int layer)
    {
        var anchor = -1;
        int[] dxs = t.Dx[rot], dys = t.Dy[rot];
        for (var k = 0; k < dxs.Length; k++)
        {
            int px = x + dxs[k], py = y + dys[k];
            if (py >= _h || py < 0) continue;
            if (px < 0 || px >= _w) continue;
            var p = P(px, py);
            if (layer == 1 ? _layer1[p] != 0 : _layer2[p]) return false;
            if (anchor < 0)
            {
                anchor = p;
                _placed.Add(new SimulatedTile(t.Variation0, x, y, RotationCode(rot), climate, layer, px, py));
                if (layer == 1 && StopAfterPlacements >= 0 && ++_placedLayer1 > StopAfterPlacements) throw new StopRun();
            }
            if (layer == 1) _layer1[p] = t.Index + 1;
            else _layer2[p] = true;
        }
        return true;
    }

    /// <summary>place_also_place_tiles: under a tile whose set has also_place_tile_set, the first tile of that set
    /// (database order) with the same mask goes in layer 2; else a 1×1 tile of it on each sub-tile.</summary>
    private void PlaceAlsoPlace(Tile t, int x, int y, int rot, int climate)
    {
        var also = AlsoPlace(t);
        if (also < 0) return;
        foreach (var u in _tiles)
        {
            if (u.Set != also) continue;
            if (u.W == t.W && u.H == t.H && u.Mask.SequenceEqual(t.Mask))
            {
                PlaceTile(u, x, y, rot, climate, 2);
                return;
            }
            if (u.W == 1 && u.H == 1)
            {
                for (var k = 0; k < t.Dx[rot].Length; k++)
                    if (!PlaceTile(u, x + t.Dx[rot][k], y + t.Dy[rot][k], 0, climate, 2)) return;
                return;
            }
        }
    }

    /// <summary>test_final_tile_position: try the 4 rotations (space free and links match); draw the unused
    /// variation number; a random-rotatable tile takes the first good rotation from a random start, any other
    /// tile only rotation 0.</summary>
    private bool TestFinalPosition(Tile t, int x, int y, out int rotation, ref int climate, out int group)
    {
        group = Invalid;
        rotation = 0;
        if (!t.Masked)
        {
            // every rotation of an unmasked tile covers its origin point: a wrong group there fails all four
            var o = P(x, y);
            var g0 = _group[o];
            if (g0 == Invalid || !t.MatchesGroup[g0] || (AlsoPlace(t) >= 0 ? _layer2[o] : _layer1[o] != 0)) return false;
        }
        Span<bool> ok = stackalloc bool[4];
        Span<int> anchors = stackalloc int[4];
        var any = false;
        for (var r = 0; r < 4; r++)
        {
            anchors[r] = -1;
            ok[r] = SpaceFree(t, x, y, r, ref anchors[r], ref group) && LinksMatch(t, x, y, r);
            any |= ok[r];
        }
        if (!any) return false;
        _rng.Next(t.VariationCount);
        if (!t.RandomRotatable) return ok[0];
        var start = _rng.Next(4);
        for (var k = 0; k < 4; k++)
        {
            var r = (start + k) % 4;
            if (!ok[r]) continue;
            rotation = r;
            if (t.Masked && anchors[r] >= 0) climate = _climate[anchors[r]];
            return true;
        }
        return false;
    }

    /// <summary>space_free_for_tile: every valid sub-tile on the map, in a group that matches the tile, all in one
    /// group, and free (layer 2 when the set also-places, else layer 1).</summary>
    private bool SpaceFree(Tile t, int x, int y, int rot, ref int anchor, ref int groupOut)
    {
        var seen = Invalid;
        var also = AlsoPlace(t) >= 0;
        int[] dxs = t.Dx[rot], dys = t.Dy[rot];
        for (var k = 0; k < dxs.Length; k++)
        {
            int px = x + dxs[k], py = y + dys[k];
            if ((uint)px >= (uint)_w || (uint)py >= (uint)_h) return false;
            var p = P(px, py);
            if (anchor < 0) anchor = p;
            var g = _group[p];
            if (g == Invalid || !t.MatchesGroup[g]) return false;
            if (seen != Invalid && seen != g) return false;
            if (also ? _layer2[p] : _layer1[p] != 0) return false;
            groupOut = g;
            seen = g;
        }
        return true;
    }

    /// <summary>links_match: each link's point (outside the tile) must hold the linked set (TLT_EQUALS, also
    /// checked against the link map) or must not (TLT_NOT_EQUALS). Off-map links are ignored.</summary>
    private bool LinksMatch(Tile t, int x, int y, int rot)
    {
        int[] ldx = t.LinkDx[rot], ldy = t.LinkDy[rot];
        for (var i = 0; i < t.Links.Length; i++)
        {
            int px = x + ldx[i], py = y + ldy[i];
            if (px < 0 || py < 0 || px >= _w || py >= _h) continue;     // no transition tile sets on campaign
            var p = P(px, py);
            var g = _group[p];
            var s = t.LinkAs[i];
            if (g == Invalid || s == Invalid) return false;
            bool eq;
            var placed = _layer1[p];
            if (placed == 0) eq = _matchesLinkAs[g * _setCount + s];
            else eq = _linkAsId[s] == _linkAsId[_tiles[placed - 1].Set];
            var state = _linkFlags[p];
            if (t.Links[i].EqualsTest)
            {
                if (eq && state == 0) continue;
                if (!HasLink(state, s)) return false;
                var pts = _linkPoints.TryGetValue(p, out var points) ? points.GetValueOrDefault(s) : null;
                if (pts == null || pts.All(q => q == (0, 0))) continue;
                var found = false;
                foreach (var q in pts)
                {
                    if (q == (0, 0)) continue;
                    for (var j = 0; j < t.Targets.Length; j++)
                        if (x + t.TargetDx[rot][j] == q.X && y + t.TargetDy[rot][j] == q.Y) { found = true; break; }
                }
                if (!found) return false;
            }
            else if (eq) return false;
        }
        return true;
    }

    /// <summary>add_tile_to_link_map: a tile without targets marks its sub-tiles with its link_as set; a tile with
    /// targets marks them with the "linked" sentinel and records, at each target, the point its link reaches.</summary>
    private void AddToLinkMap(Tile t, int x, int y, int rot, int group)
    {
        if (t.Targets.Length == 0)
        {
            // TILE_PLACEMENT_GROUPS::link_as_set(group) when the group has one (xml groups), else the set's link_as
            var name = group >= 0 && group < _groups.Length && _groups[group].LinkAs.Length > 0 ? _groups[group].LinkAs
                     : t.Set >= 0 ? _setLinkAs[t.Set] : "";
            var s = SetIndex(name);
            if (s < 0) { _messages.Add($"Failed to find tile set {name} to link to {t.Source.Name}"); return; }
            for (var k = 0; k < t.Dx[rot].Length; k++)
            {
                var p = P(x + t.Dx[rot][k], y + t.Dy[rot][k]);
                var g = _group[p];
                if (g != Invalid && t.MatchesGroup[g]) _linkFlags[p] |= 1UL << s;
            }
            return;
        }
        for (var k = 0; k < t.Dx[rot].Length; k++)
            _linkFlags[P(x + t.Dx[rot][k], y + t.Dy[rot][k])] |= 1UL << _setCount;
        foreach (var e in t.LinkEntries)
        {
            var (tx, ty) = Rotate(t.W, t.H, rot, e.Tx, e.Ty);
            var (lx, ly) = Rotate(t.W, t.H, rot, e.Lx, e.Ly);
            int cx = x + tx, cy = y + ty;
            if ((uint)cx >= (uint)_w || (uint)cy >= (uint)_h) continue;
            AddLinkPoint(P(cx, cy), e.Set, (x + lx, y + ly));
        }
    }
}

/// <summary>MSVC's std::sort (introsort: insertion sort up to 32, median-of-3 / Tukey ninther partition, heap sort
/// when too deep). Unstable, so ties come out exactly as BOB's.</summary>
internal static class MsvcSort
{
    private const int InsertionMax = 32;

    public static void Sort<T>(T[] a, Func<T, T, bool> less) => SortRange(a, 0, a.Length, a.Length, less);

    private static void SortRange<T>(T[] a, int first, int last, int ideal, Func<T, T, bool> less)
    {
        for (;;)
        {
            if (last - first <= InsertionMax)
            {
                InsertionSort(a, first, last, less);
                return;
            }
            if (ideal <= 0)
            {
                HeapSort(a, first, last, less);
                return;
            }
            var (mf, ms) = Partition(a, first, last, less);
            ideal = (ideal >> 1) + (ideal >> 2);
            if (mf - first < last - ms)
            {
                SortRange(a, first, mf, ideal, less);
                first = ms;
            }
            else
            {
                SortRange(a, ms, last, ideal, less);
                last = mf;
            }
        }
    }

    private static void InsertionSort<T>(T[] a, int first, int last, Func<T, T, bool> less)
    {
        if (first == last) return;
        for (var mid = first + 1; mid != last; mid++)
        {
            var val = a[mid];
            if (less(val, a[first]))
            {
                Array.Copy(a, first, a, first + 1, mid - first);
                a[first] = val;
            }
            else
            {
                var hole = mid;
                for (var prev = hole - 1; less(val, a[prev]); hole = prev, prev--)
                    a[hole] = a[prev];
                a[hole] = val;
            }
        }
    }

    private static void Swap<T>(T[] a, int i, int j) => (a[i], a[j]) = (a[j], a[i]);

    private static void Med3<T>(T[] a, int first, int mid, int last, Func<T, T, bool> less)
    {
        if (less(a[mid], a[first])) Swap(a, mid, first);
        if (less(a[last], a[mid]))
        {
            Swap(a, last, mid);
            if (less(a[mid], a[first])) Swap(a, mid, first);
        }
    }

    private static void GuessMedian<T>(T[] a, int first, int mid, int last, Func<T, T, bool> less)
    {
        var count = last - first;
        if (count > 40)
        {
            var step = (count + 1) >> 3;
            var twoStep = step << 1;
            Med3(a, first, first + step, first + twoStep, less);
            Med3(a, mid - step, mid, mid + step, less);
            Med3(a, last - twoStep, last - step, last, less);
            Med3(a, first + step, mid, last - step, less);
        }
        else Med3(a, first, mid, last, less);
    }

    private static (int, int) Partition<T>(T[] a, int first, int last, Func<T, T, bool> less)
    {
        var mid = first + ((last - first) >> 1);
        GuessMedian(a, first, mid, last - 1, less);
        int pfirst = mid, plast = pfirst + 1;
        while (first < pfirst && !less(a[pfirst - 1], a[pfirst]) && !less(a[pfirst], a[pfirst - 1])) pfirst--;
        while (plast < last && !less(a[plast], a[pfirst]) && !less(a[pfirst], a[plast])) plast++;
        int gfirst = plast, glast = pfirst;
        for (;;)
        {
            for (; gfirst < last; gfirst++)
            {
                if (less(a[pfirst], a[gfirst])) continue;
                if (less(a[gfirst], a[pfirst])) break;
                if (plast != gfirst) Swap(a, plast, gfirst);
                plast++;
            }
            for (; first < glast; glast--)
            {
                if (less(a[glast - 1], a[pfirst])) continue;
                if (less(a[pfirst], a[glast - 1])) break;
                if (--pfirst != glast - 1) Swap(a, pfirst, glast - 1);
            }
            if (glast == first && gfirst == last) return (pfirst, plast);
            if (glast == first)
            {
                if (plast != gfirst) Swap(a, pfirst, plast);
                plast++;
                Swap(a, pfirst, gfirst);
                pfirst++;
                gfirst++;
            }
            else if (gfirst == last)
            {
                if (--glast != --pfirst) Swap(a, glast, pfirst);
                Swap(a, pfirst, --plast);
            }
            else Swap(a, gfirst++, --glast);
        }
    }

    // MSVC _Make_heap_unchecked / _Pop_heap_hole_by_index
    private static void HeapSort<T>(T[] a, int first, int last, Func<T, T, bool> less)
    {
        var bottom = last - first;
        for (var hole = bottom >> 1; hole > 0;)
        {
            --hole;
            var val = a[first + hole];
            PopHoleByIndex(a, first, hole, bottom, val, less);
        }
        for (; last - first >= 2; last--)
        {
            var val = a[last - 1];
            a[last - 1] = a[first];
            PopHoleByIndex(a, first, 0, last - 1 - first, val, less);
        }
    }

    private static void PopHoleByIndex<T>(T[] a, int first, int hole, int bottom, T val, Func<T, T, bool> less)
    {
        var top = hole;
        var idx = hole;
        var maxSequenceNonLeaf = (bottom - 1) >> 1;
        while (idx < maxSequenceNonLeaf)
        {
            idx = 2 * idx + 2;
            if (less(a[first + idx], a[first + idx - 1])) idx--;
            a[first + hole] = a[first + idx];
            hole = idx;
        }
        if (idx == maxSequenceNonLeaf && bottom % 2 == 0)
        {
            a[first + hole] = a[first + bottom - 1];
            hole = bottom - 1;
        }
        // push val up from hole toward top
        for (var i = (hole - 1) >> 1; top < hole && less(a[first + i], val); i = (hole - 1) >> 1)
        {
            a[first + hole] = a[first + i];
            hole = i;
        }
        a[first + hole] = val;
    }
}
