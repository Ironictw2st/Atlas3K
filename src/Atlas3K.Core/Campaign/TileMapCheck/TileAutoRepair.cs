using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Atlas3K.Core.Audit;
using Atlas3K.Formats.Maps;

namespace Atlas3K.Core.Campaign.TileMapCheck;

/// <summary>
/// Repaints coast hexes (and, when allowed, rivers) until BOB's tile matching covers the map: first the coast
/// neighbourhoods CA's map never uses, then the holes, each move tried with <see cref="TileMatchSimulator"/> on a window
/// around the hole. It never cuts a water in two or joins two, never fills the sea in front of a river mouth, and changes
/// land to sea (or back) only where <see cref="Locks"/> allows it. Not every hole has a repair: the result says what is left.
/// The searches have time limits, so another computer may pick other hexes.
/// </summary>
public sealed class TileAutoRepair
{
    /// <summary>May a hex change between sea and land: yes, no, or only after two rounds without it.</summary>
    public enum Lock : byte { Free, Locked, LastResort }

    /// <param name="RiverHexes">Hexes that were river and are not any more, or the other way round.</param>
    /// <param name="BadRiverTiles">Junctions that got CA's unfinished placeholder tile (a bare patch), and mouths without sea.</param>
    public sealed record Result(uint[] Colours, IReadOnlyList<int> Changed, IReadOnlyList<int> Holes, IReadOnlyList<int> BadRiverTiles,
                                IReadOnlyList<int> RiverHexes, int Rounds);

    /// <summary>Let the repair move or remove river hexes. Off by default: map.hex keeps its rivers, so the two would differ.</summary>
    public bool AllowRiverEdits { get; init; }
    public int MaxRounds { get; init; } = 14;
    public Action<string> Log { get; init; } = _ => { };
    public CancellationToken Cancel { get; init; }

    private const int Margin = 4;          // hexes at a window's edge that are not judged: their neighbours are missing
    private const int Forbidden = 99;      // score of a move that breaks a rule

    private readonly int _w, _h;
    private readonly CampaignTileDatabase _db;
    private readonly HashSet<long> _coasts;
    private readonly byte[] _climate;
    private readonly Lock[] _locks;
    private readonly int[] _nb;            // [hex * 6 + direction], -1 off the map
    private readonly uint[] _original, _land;   // the map as given, and without its rivers
    private readonly ConcurrentDictionary<int, HashSet<long>> _borderCoasts = new();   // per mask of off-map sides
    private readonly ThreadLocal<TileMatchSimulator> _sim;
    private bool _lastResort;

    /// <param name="climate">Per image pixel, as <see cref="TileMapEditor.Climate"/>.</param>
    /// <param name="coasts">The coast neighbourhoods CA's map uses (<see cref="TileMapValidator.VanillaCoasts"/>).</param>
    public TileAutoRepair(HexTileMap map, CampaignTileDatabase db, byte[] climate, HashSet<long> coasts, Lock[] locks)
    {
        (_w, _h, _db, _climate, _coasts, _locks) = (map.Width, map.Height, db, climate, coasts, locks);
        _original = map.HexColours();
        _nb = new int[_original.Length * 6];
        for (var i = 0; i < _original.Length; i++)
            for (var d = 0; d < 6; d++)
                _nb[i * 6 + d] = map.Neighbour(i % _w, i / _w, d, out var c, out var r) ? r * _w + c : -1;
        _land = WithoutRivers(_original);
        _sim = new(() => new TileMatchSimulator(_db) { Cancel = Cancel });
    }

    /// <summary>Which hexes may change between land and sea: towns, roads, rivers and bridges never, the hexes around towns
    /// and bridges only as a last resort. Without a map.hex of the same size only what the picture shows is kept.</summary>
    public static Lock[] Locks(HexTileMap map, LogicMap? logic)
    {
        var colours = map.HexColours();
        var locks = new Lock[colours.Length];
        if (logic is not null && (logic.W != map.Width || logic.H != map.Height)) logic = null;
        for (var i = 0; logic is not null && i < locks.Length; i++)
        {
            if (logic.Slot[i] >= 0) Around(i, 2);
            if (logic.Bridge[i] > 0) Around(i, 6);
        }
        for (var i = 0; i < locks.Length; i++)
            if (TileColours.IsRoad(colours[i]) || TileColours.IsRiver(colours[i])
                || logic is not null && (logic.Slot[i] >= 0 || logic.Road[i] > 0 || logic.Bridge[i] > 0 || logic.River[i] > 0))
                locks[i] = Lock.Locked;
        return locks;

        void Around(int i, int radius)
        {
            for (var r = Math.Max(0, i / map.Width - radius); r <= Math.Min(map.Height - 1, i / map.Width + radius); r++)
                for (var c = Math.Max(0, i % map.Width - radius); c <= Math.Min(map.Width - 1, i % map.Width + radius); c++)
                    locks[r * map.Width + c] = Lock.LastResort;
        }
    }

    public Result Run()
    {
        var map = (uint[])_original.Clone();
        RepairPatterns(map);
        if (AllowRiverEdits)
        {
            var mouths = Enumerable.Range(0, map.Length).Where(i => map[i] == TileColours.RiverMouth).ToList();
            if (RepairRivers(map, mouths, 18) is { Count: > 0 } left) RepairCoast(map, left, 18);
        }

        List<int> holes = [], badRivers = [];
        var (best, bestLeft) = (map, int.MaxValue);
        var (last, still, round) = ((uint[])map.Clone(), 0, 0);
        for (; round < MaxRounds; round++)
        {
            Cancel.ThrowIfCancellationRequested();
            if (round > 0)
            {
                still = last.AsSpan().SequenceEqual(map) ? still + 1 : 0;
                last = (uint[])map.Clone();
                _lastResort = round >= 2;
                if (still == 4) { Log("No progress for four rounds: what is left needs a change by hand"); break; }
            }
            (holes, badRivers) = Holes(map, new Window(0, 0, _w, _h));
            Log($"Round {round + 1}: {holes.Count} holes, {badRivers.Count} bad river tiles on the whole map");
            if (holes.Count + badRivers.Count < bestLeft) (best, bestLeft) = ((uint[])map.Clone(), holes.Count + badRivers.Count);
            if (bestLeft == 0) { round++; break; }

            if (badRivers.Count > 0 && AllowRiverEdits) RepairRivers(map, badRivers, 16 + 2 * round);
            if (holes.Count == 0) { if (!AllowRiverEdits) { round++; break; } continue; }
            if (!AllowRiverEdits) RepairCoast(map, holes, 18 + 2 * round);
            else if (round == 0 && holes.Count > 60)
            {
                if (RepairRivers(map, holes, 18) is { Count: > 0 } left) RepairCoast(map, left, 18);
            }
            else if (RepairCoast(map, holes, 18 + 2 * round) is { Count: > 0 } left) RepairRivers(map, left, 16 + 2 * round);
        }
        // the last round's moves were not checked on the whole map: hand back the best map that was
        (holes, badRivers) = Holes(best, new Window(0, 0, _w, _h));
        var changed = Enumerable.Range(0, best.Length).Where(i => best[i] != _original[i]).ToList();
        return new Result(best, changed, holes, badRivers,
            changed.Where(i => TileColours.IsRiver(best[i]) != TileColours.IsRiver(_original[i])).ToList(), round);
    }

    /// <summary>The repaint as tile map ops, one per colour (<see cref="TileMapOps"/>).</summary>
    public static JsonArray PaintOps(HexTileMap map, IEnumerable<int> cells, uint[] colours) =>
        new(cells.GroupBy(i => colours[i]).Select(g => (JsonNode)new JsonObject
        {
            ["op"] = "paint", ["set"] = $"#{g.Key:x6}",
            ["hexes"] = new JsonArray(g.Select(i => (JsonNode)new JsonArray(i % map.Width, i / map.Width)).ToArray()),
        }).ToArray());

    // ---------------------------------------------------------------- hex helpers

    private IEnumerable<int> Nb(int i)
    {
        for (var d = 0; d < 6; d++) if (_nb[i * 6 + d] is >= 0 and var j) yield return j;
    }

    private bool Touches(uint[] m, int i, uint colour)
    {
        for (var d = 0; d < 6; d++) if (_nb[i * 6 + d] is >= 0 and var j && m[j] == colour) return true;
        return false;
    }

    private bool Adjacent(int i, int j) => Nb(i).Contains(j);

    /// <summary>The hexes within <paramref name="steps"/> of the seeds, seeds included.</summary>
    private HashSet<int> Ring(IEnumerable<int> seeds, int steps)
    {
        var all = new HashSet<int>(seeds);
        for (; steps > 0; steps--)
            foreach (var i in all.ToList())
                foreach (var j in Nb(i)) all.Add(j);
        return all;
    }

    private bool MayFlip(int i) => _locks[i] == Lock.Free || _lastResort && _locks[i] == Lock.LastResort;

    private bool Near(int i, int j, int distance) => Math.Abs(i % _w - j % _w) <= distance && Math.Abs(i / _w - j / _w) <= distance;

    /// <summary>Groups of hexes linked by steps of at most <paramref name="distance"/>.</summary>
    private List<List<int>> Clusters(IEnumerable<int> cells, int distance)
    {
        var groups = new List<List<int>>();
        foreach (var i in cells)
        {
            var near = groups.Where(g => g.Any(j => Near(i, j, distance))).ToList();
            if (near.Count == 0) { groups.Add([i]); continue; }
            near[0].Add(i);
            foreach (var g in near.Skip(1)) { near[0].AddRange(g); groups.Remove(g); }
        }
        foreach (var g in groups) g.Sort();
        return groups;
    }

    private ParallelOptions Workers => new() { CancellationToken = Cancel, MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount - 2) };

    /// <summary>True when the coast hex has a neighbourhood CA's map never uses. Sides off the map match anything.</summary>
    private bool Unseen(uint[] m, int i)
    {
        if (!TileColours.IsCoast(m[i])) return false;
        long key = CoastKind(m[i]), place = 1;
        var off = 0;
        for (var d = 0; d < 6; d++, place *= 10)
            if (_nb[i * 6 + d] is >= 0 and var j) key += 10 * place * CoastKind(m[j]); else off |= 1 << d;
        if (off == 0) return !_coasts.Contains(key);
        return !_borderCoasts.GetOrAdd(off, mask => _coasts.Select(k =>
        {
            long p = 10;
            for (var d = 0; d < 6; d++, p *= 10) if ((mask >> d & 1) != 0) k -= k / p % 10 * p;
            return k;
        }).ToHashSet()).Contains(key);
    }

    private int UnseenIn(uint[] m, IEnumerable<int> cells) => cells.Count(i => Unseen(m, i));

    private static int CoastKind(uint c) => c switch
    {
        TileColours.Sea => TileMapValidator.Sea, TileColours.Beach => TileMapValidator.Beach,
        TileColours.Cliff => TileMapValidator.Cliff, TileColours.CliffEnd => TileMapValidator.CliffEnd, _ => 0,
    };

    /// <summary>The key <see cref="Unseen"/> looks up: the hex's kind, then its six neighbours' (land 0, off the map 9), base 10.</summary>
    internal static long CoastKey(int own, ReadOnlySpan<int> around)
    {
        long key = own, place = 10;
        foreach (var k in around) { key += place * k; place *= 10; }
        return key;
    }

    /// <summary>The map as it was before the rivers were painted: each river hex takes the land around it.</summary>
    private uint[] WithoutRivers(uint[] colours)
    {
        var land = (uint[])colours.Clone();
        var todo = new List<int>();
        for (var i = 0; i < land.Length; i++)
            if (TileColours.IsCrossing(land[i])) land[i] = TileColours.RoadOf(land[i]);
            else if (TileColours.IsRiver(land[i])) todo.Add(i);
        while (todo.Count > 0)
        {
            var known = new List<(int Cell, uint Rgb)>();
            foreach (var i in todo)
            {
                var around = Nb(i).Select(j => land[j]).Where(v => v != TileColours.Sea && !TileColours.IsRiver(v) && !TileColours.IsRoad(v) && !TileColours.IsCoast(v)).ToList();
                if (around.Count > 0) known.Add((i, around.GroupBy(v => v).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key));
            }
            if (known.Count == 0) { foreach (var i in todo) land[i] = TileColours.Land; break; }
            foreach (var (i, rgb) in known) land[i] = rgb;
            todo.RemoveAll(i => !TileColours.IsRiver(land[i]));
        }
        return land;
    }

    // ---------------------------------------------------------------- waters

    /// <summary>Whether the change left every water around it in one piece and joined no two (<paramref name="undo"/>: the changed hexes' old colours).</summary>
    private bool WatersKept(uint[] m, List<(int Cell, uint Old)> undo, int centre)
    {
        if (undo.All(u => u.Old == TileColours.Sea == (m[u.Cell] == TileColours.Sea))) return true;
        var area = Ring([centre], 9);
        if (!undo.All(u => area.Contains(u.Cell))) area = Ring(undo.Select(u => u.Cell), 6);
        var now = Waters(m, area);
        var changed = undo.Select(u => (u.Cell, m[u.Cell])).ToList();
        Restore(m, undo);
        var before = Waters(m, area);
        Restore(m, changed);
        return now == before;
    }

    private int Waters(uint[] m, HashSet<int> area)
    {
        var seen = new HashSet<int>();
        var open = new Stack<int>();
        var n = 0;
        foreach (var start in area)
        {
            if (m[start] != TileColours.Sea || !seen.Add(start)) continue;
            n++;
            open.Push(start);
            while (open.TryPop(out var i))
                foreach (var j in Nb(i))
                    if (m[j] == TileColours.Sea && area.Contains(j) && seen.Add(j)) open.Push(j);
        }
        return n;
    }

    private static void Restore(uint[] m, List<(int Cell, uint Old)> undo) { foreach (var (i, old) in undo) m[i] = old; }

    // ---------------------------------------------------------------- tile matching on a window

    /// <summary>A part of the map to run the tile matching on; the column is even, so the hex pattern stays the same.</summary>
    private readonly record struct Window(int Col, int Row, int W, int H);

    private Window WindowAround(int col, int row, int half, int shift = 0)
    {
        int w = Math.Min(2 * half, _w), h = Math.Min(2 * half, _h);
        return new(Math.Clamp(col - half + shift, 0, _w - w) & ~1, Math.Clamp(row - half - shift, 0, _h - h), w, h);
    }

    /// <summary>The hexes in the window that get no tile, and the river hexes that get a bad one: junctions with
    /// river\junction1_mirror (a tile CA never finished: a bare patch without water in game) and mouths without sea.</summary>
    private (List<int> Holes, List<int> BadRivers) Holes(uint[] m, Window v)
    {
        Cancel.ThrowIfCancellationRequested();
        var map = HexTileMap.Create(v.W, v.H);
        for (var r = 0; r < v.H; r++)
            for (var c = 0; c < v.W; c++)
                map.SetHex(c, r, m[(v.Row + r) * _w + v.Col + c]);
        var climate = _climate;
        if (v.W != _w || v.H != _h)
        {
            climate = new byte[map.PixelWidth * map.PixelHeight];
            var top = 2 * (_h - v.Row - v.H);
            for (var y = 0; y < map.PixelHeight; y++)
                Array.Copy(_climate, (top + y) * 2 * _w + 2 * v.Col, climate, y * map.PixelWidth, map.PixelWidth);
        }
        var run = _sim.Value!.Run(map, climate);

        bool Judged(int c, int r) => (c >= Margin || v.Col == 0) && (c < v.W - Margin || v.Col + v.W >= _w)
                                     && (r >= Margin || v.Row == 0) && (r < v.H - Margin || v.Row + v.H >= _h);
        int Cell(int c, int r) => (v.Row + r) * _w + v.Col + c;
        var holes = run.NoTileHexes(map).Where(x => Judged(x[0], x[1])).Select(x => Cell(x[0], x[1])).ToList();
        var bad = new HashSet<int>();
        foreach (var t in run.Tiles)
        {
            if (!t.Location.Contains(@"river\junction1_mirror", StringComparison.Ordinal) || t.Location.Contains("river_", StringComparison.Ordinal)) continue;
            int c = t.AnchorX / 2, r = (t.AnchorY - (c & 1)) / 2;
            if (Judged(c, r)) bad.Add(Cell(c, r));
        }
        for (var r = 0; r < v.H; r++)
            for (var c = 0; c < v.W; c++)
                if (Cell(c, r) is var i && m[i] == TileColours.RiverMouth && Judged(c, r) && !Touches(m, i, TileColours.Sea)) bad.Add(i);
        return (holes, bad.ToList());
    }

    private HashSet<int> AllBad(uint[] m, Window v)
    {
        var (holes, rivers) = Holes(m, v);
        return [.. holes, .. rivers];
    }

    // ---------------------------------------------------------------- coast moves

    private enum Coast { ToSea, ToCliff, ToBeach, Swap }

    /// <summary>The coast moves on these hexes: sea to shore, shore to sea, beach to cliff and back.</summary>
    private List<(int Cell, Coast Kind)> CoastMoves(uint[] m, IEnumerable<int> cells)
    {
        var moves = new List<(int, Coast)>();
        foreach (var i in cells)
            if (m[i] == TileColours.Sea)
            {
                if (MayFlip(i) && Nb(i).Any(j => m[j] != TileColours.Sea)) { moves.Add((i, Coast.ToCliff)); moves.Add((i, Coast.ToBeach)); }
            }
            else
            {
                if (TileColours.IsCoast(m[i])) moves.Add((i, Coast.Swap));
                if (MayFlip(i) && Touches(m, i, TileColours.Sea)) moves.Add((i, Coast.ToSea));
            }
        return moves;
    }

    /// <summary>Makes the moves, then puts the coast ring and the cliff ends around them right. Returns the changed hexes' old colours.</summary>
    private List<(int Cell, uint Old)> Apply(uint[] m, IReadOnlyList<(int Cell, Coast Kind)> moves)
    {
        var old = new Dictionary<int, uint>();
        void Set(int i, uint v) { old.TryAdd(i, m[i]); m[i] = v; }
        foreach (var (i, kind) in moves)
            Set(i, kind switch
            {
                Coast.ToSea => TileColours.Sea, Coast.ToCliff => TileColours.Cliff, Coast.ToBeach => TileColours.Beach,
                _ => m[i] == TileColours.Beach ? TileColours.Cliff : TileColours.Beach,
            });
        var area = Ring(moves.Select(x => x.Cell), 2);
        foreach (var i in area)
        {
            if (m[i] is TileColours.Sea or TileColours.RiverMouth) continue;
            var shore = Touches(m, i, TileColours.Sea);
            if (shore && !TileColours.IsCoast(m[i])) Set(i, TileColours.Cliff);
            else if (!shore && TileColours.IsCoast(m[i])) Set(i, TileColours.Land);
        }
        foreach (var i in area) if (CliffFor(m, i) is { } want && m[i] != want) Set(i, want);
        return old.Select(x => (x.Key, x.Value)).ToList();
    }

    /// <summary>For a cliff hex: cliff end next to a beach, else plain cliff.</summary>
    private uint? CliffFor(uint[] m, int i) =>
        m[i] is not (TileColours.Cliff or TileColours.CliffEnd) ? null : Touches(m, i, TileColours.Beach) ? TileColours.CliffEnd : TileColours.Cliff;

    /// <summary>Reshapes the coast where CA's map has no such neighbourhood. Clusters far apart do not affect each other: one core each.</summary>
    private void RepairPatterns(uint[] map)
    {
        var unseen = Enumerable.Range(0, map.Length).Where(i => Unseen(map, i)).ToList();
        Log($"{unseen.Count} coast hexes have a neighbourhood CA's map never uses");
        var changes = new ConcurrentDictionary<int, uint>();
        Parallel.ForEach(Clusters(unseen, 16), Workers, cluster =>
        {
            var m = (uint[])map.Clone();
            foreach (var i in cluster) if (Unseen(m, i)) RepairPattern(m, i);
            foreach (var i in cluster)
                for (var r = Math.Max(0, i / _w - 8); r <= Math.Min(_h - 1, i / _w + 8); r++)
                    for (var c = Math.Max(0, i % _w - 8); c <= Math.Min(_w - 1, i % _w + 8); c++)
                        if (m[r * _w + c] != map[r * _w + c]) changes[r * _w + c] = m[r * _w + c];
        });
        foreach (var (i, v) in changes) map[i] = v;
        Log($"{UnseenIn(map, Enumerable.Range(0, map.Length))} left, {changes.Count} hexes repainted");
    }

    /// <summary>The smallest set of coast moves around a hex that leaves the fewest unseen neighbourhoods: one, two, then
    /// three moves, then random sets of up to seven.</summary>
    private void RepairPattern(uint[] m, int cell)
    {
        var area = Ring([cell], 6);
        var mouths = area.Where(i => m[i] == TileColours.RiverMouth && Touches(m, i, TileColours.Sea)).ToArray();
        var before = UnseenIn(m, area);
        var moves = CoastMoves(m, Ring([cell], 2));
        List<(int Cell, Coast Kind)>? best = null;
        var (gain, cost, solved) = (0, int.MaxValue, false);

        void Try(params List<(int Cell, Coast Kind)> set)
        {
            var undo = Apply(m, set);
            if (mouths.All(i => m[i] == TileColours.RiverMouth && Touches(m, i, TileColours.Sea)))
            {
                var g = before - UnseenIn(m, area);
                var c = set.Sum(x => x.Kind == Coast.Swap ? 1 : 3);
                if (g > 0 && (g > gain || g == gain && c < cost) && WatersKept(m, undo, cell)) (best, gain, cost, solved) = (set, g, c, !Unseen(m, cell));
            }
            Restore(m, undo);
        }

        foreach (var a in moves) Try(a);
        for (var a = 0; !solved && a < moves.Count; a++)
            for (var b = a + 1; b < moves.Count; b++)
                if (moves[a].Cell != moves[b].Cell) Try(moves[a], moves[b]);
        for (var a = 0; !solved && a < moves.Count; a++)
        {
            Cancel.ThrowIfCancellationRequested();
            for (var b = a + 1; b < moves.Count; b++)
                for (var c = b + 1; c < moves.Count; c++)
                    if (moves[a].Cell != moves[b].Cell && moves[a].Cell != moves[c].Cell && moves[b].Cell != moves[c].Cell) Try(moves[a], moves[b], moves[c]);
        }
        if (!solved && moves.Count > 0)
        {
            var random = new Random(cell);
            var time = Stopwatch.StartNew();
            while (gain < before && time.Elapsed.TotalSeconds < 20)
            {
                Cancel.ThrowIfCancellationRequested();
                var set = new Dictionary<int, Coast>();
                for (var n = random.Next(4, 8); n > 0; n--) { var x = moves[random.Next(moves.Count)]; set[x.Cell] = x.Kind; }
                Try(set.Select(x => (x.Key, x.Value)).ToList());
            }
        }
        if (best is not null) Apply(m, best);
    }

    /// <summary>Closes holes by moving the coast around them. Returns the holes it could not close.</summary>
    private List<int> RepairCoast(uint[] map, IReadOnlyList<int> holes, int half)
    {
        var left = new ConcurrentBag<int>();
        var changes = new ConcurrentDictionary<int, uint>();
        Parallel.ForEach(Clusters(holes, 8), Workers, cluster =>
        {
            var m = (uint[])map.Clone();
            int col = (int)cluster.Average(i => i % _w), row = (int)cluster.Average(i => i / _w);
            var window = WindowAround(col, row, half);
            HashSet<int> Bad() => AllBad(m, window).Where(i => cluster.Any(j => Near(i, j, 12))).ToHashSet();
            var bad = Bad();
            // a hole on the whole map can be missing in a small window: try other sizes and places
            foreach (var (more, shift) in from more in new[] { 3, 7, 12, 20, 32, 48, 80 } from shift in new[] { 0, 5, -6 } select (more, shift))
            {
                if (bad.Count > 0) break;
                window = WindowAround(col, row, half + more, shift);
                bad = Bad();
            }
            var time = Stopwatch.StartNew();
            var touched = new HashSet<int>();

            int Score(params (int Cell, Coast Kind)[] set)
            {
                var ring = Ring(set.Select(x => x.Cell), 4);
                var unseen = UnseenIn(m, ring);
                var undo = Apply(m, set);
                var score = UnseenIn(m, ring) > unseen || undo.Any(u => TileColours.IsRoad(u.Old) || TileColours.IsRiver(u.Old)) || !WatersKept(m, undo, set[0].Cell)
                    ? Forbidden : Bad().Count;
                Restore(m, undo);
                return score;
            }

            for (var step = 0; step < 8 && bad.Count > 0; step++)
            {
                (int Cell, Coast Kind)[]? best = null;
                var fewest = bad.Count;
                var singles = new List<(int Score, (int Cell, Coast Kind) Move)>();
                foreach (var move in CoastMoves(m, Ring(bad, 5)).OrderByDescending(x => x.Kind))
                {
                    var score = Score(move);
                    singles.Add((score, move));
                    if (score < fewest) (fewest, best) = (score, [move]);
                    if (fewest == 0) break;
                }
                if (best is null)
                {
                    var top = singles.Where(x => x.Score <= bad.Count + 1 || x.Score == Forbidden).OrderBy(x => x.Score).Take(260).Select(x => x.Move).ToList();
                    for (var a = 0; a < top.Count && best is null; a++)
                        for (var b = a + 1; b < top.Count && best is null && time.Elapsed.TotalSeconds < 120; b++)
                            if (top[a].Cell != top[b].Cell && Score(top[a], top[b]) is var score && score < fewest) (fewest, best) = (score, [top[a], top[b]]);
                }
                if (best is null) break;
                foreach (var (i, _) in Apply(m, best)) touched.Add(i);
                bad = Bad();
            }
            foreach (var i in bad) left.Add(i);
            foreach (var i in touched) if (m[i] != map[i]) changes[i] = m[i];
        });
        foreach (var (i, v) in changes) map[i] = v;
        Log($"Coast: {changes.Count} hexes repainted, {left.Count} holes left there");
        return left.Order().ToList();
    }

    // ---------------------------------------------------------------- river moves

    private enum River { Swap, FlattenRock, Bend, Remove1, Remove2, Remove3 }

    /// <summary>Closes holes and bad river tiles by moving a river's bends, flattening rock beside it, or taking away up to
    /// three river hexes. Returns what it could not repair.</summary>
    private List<int> RepairRivers(uint[] map, IReadOnlyList<int> cells, int half)
    {
        var left = new ConcurrentBag<int>();
        var changes = new ConcurrentDictionary<int, uint>();
        Parallel.ForEach(Clusters(cells, 9), Workers, cluster =>
        {
            var m = (uint[])map.Clone();
            int col = (int)cluster.Average(i => i % _w), row = (int)cluster.Average(i => i / _w);
            var reach = cluster.Max(i => Math.Max(Math.Abs(i % _w - col), Math.Abs(i / _w - row))) + 12;
            var window = WindowAround(col, row, Math.Max(half, reach));
            var bad = AllBad(m, window);
            var random = new Random(col * 7 + row);
            var time = Stopwatch.StartNew();
            var touched = new HashSet<int>();

            for (var step = 0; step < 30 && bad.Count > 0 && time.Elapsed.TotalSeconds < 150; step++)
            {
                var moves = RiverMoves(m, Ring(bad, 3)).OrderBy(x => x.Kind).ThenBy(_ => random.Next()).ToList();
                (int Cell, River Kind)[]? best = null;
                var fewest = bad.Count;
                var tried = new List<(int Score, (int Cell, River Kind) Move)>();

                void Singles(bool remove)
                {
                    foreach (var move in moves.Where(x => x.Kind >= River.Remove1 == remove))
                    {
                        if (Apply(m, map, move) is not { } undo) continue;
                        var score = AllBad(m, window).Count;
                        Restore(m, undo);
                        tried.Add((score, move));
                        if (score < fewest) (fewest, best) = (score, [move]);
                        if (fewest == 0 || bad.Count > 3 && fewest <= bad.Count - 2) return;
                    }
                }
                void Pairs(IReadOnlyList<(int Cell, River Kind)> first, IReadOnlyList<(int Cell, River Kind)> second, double seconds)
                {
                    foreach (var a in first)
                    {
                        if (best is not null || time.Elapsed.TotalSeconds > seconds) return;
                        if (Apply(m, map, a) is not { } undoA) continue;
                        foreach (var b in second)
                        {
                            if (a == b || Apply(m, map, b) is not { } undoB) continue;
                            var score = AllBad(m, window).Count;
                            Restore(m, undoB);
                            if (score < fewest) { (fewest, best) = (score, [a, b]); break; }
                        }
                        Restore(m, undoA);
                    }
                }

                // the gentle moves first; taking river away only when nothing else helps
                Singles(remove: false);
                if (best is null)
                {
                    var bends = tried.Where(x => x.Move.Kind is River.Bend or River.Swap).OrderBy(x => x.Score).Select(x => x.Move).ToList();
                    bends.AddRange(moves.Where(x => x.Kind == River.Bend && !bends.Contains(x)));
                    Pairs(bends.Take(40).ToList(), bends.Take(60).ToList(), 90);
                }
                if (best is null) Singles(remove: true);
                if (best is null && tried.OrderBy(x => x.Score).Take(45).Select(x => x.Move).ToList() is var top) Pairs(top, top, 150);
                if (best is null) break;
                foreach (var move in best)
                    foreach (var (i, _) in Apply(m, map, move) ?? []) touched.Add(i);
                bad = AllBad(m, window);
            }
            foreach (var i in bad) left.Add(i);
            foreach (var i in touched) if (m[i] != map[i]) changes[i] = m[i];
        });
        foreach (var (i, v) in changes) map[i] = v;
        Log($"Rivers: {changes.Count} hexes repainted, {left.Count} places left");
        return left.Distinct().Order().ToList();
    }

    private static IEnumerable<(int Cell, River Kind)> RiverMoves(uint[] m, IEnumerable<int> cells)
    {
        foreach (var i in cells)
        {
            if (TileColours.IsRiver(m[i])) { yield return (i, River.Remove1); yield return (i, River.Remove2); yield return (i, River.Remove3); }
            if (m[i] == TileColours.River) yield return (i, River.Bend);
            if (TileColours.IsCoast(m[i])) yield return (i, River.Swap);
            if (TileColours.IsRock(m[i])) yield return (i, River.FlattenRock);
        }
    }

    /// <summary>Makes one river move. Returns the changed hexes' old colours, or null (nothing changed) when it is not allowed.
    /// <paramref name="reference"/>: the map before this round, whose unseen coasts are not held against the move.</summary>
    private List<(int Cell, uint Old)>? Apply(uint[] m, uint[] reference, (int Cell, River Kind) move)
    {
        var old = new Dictionary<int, uint>();
        void Set(int i, uint v) { old.TryAdd(i, m[i]); m[i] = v; }
        List<(int, uint)> Undo() => old.Select(x => (x.Key, x.Value)).ToList();
        List<(int, uint)>? Refuse() { Restore(m, Undo()); return null; }
        var i = move.Cell;
        switch (move.Kind)
        {
            case River.Swap:
                if (!TileColours.IsCoast(m[i])) return null;
                Set(i, m[i] == TileColours.Beach ? TileColours.Cliff : TileColours.Beach);
                foreach (var j in Ring([i], 1)) if (CliffFor(m, j) is { } want && m[j] != want) Set(j, want);
                return Ring([i], 2).Any(j => Unseen(m, j)) ? Refuse() : Undo();

            case River.FlattenRock:
                if (!TileColours.IsRock(m[i])) return null;
                Set(i, TileColours.Land);
                return Undo();

            case River.Bend:
                return Bend(i);

            default:
                return Remove(i, 1 + move.Kind - River.Remove1);
        }

        // the river turns at i, between a and b: take it through the other hex that touches both
        List<(int, uint)>? Bend(int i)
        {
            if (m[i] != TileColours.River) return null;
            var ends = Nb(i).Where(j => TileColours.IsRiver(m[j])).ToList();
            if (ends.Count != 2 || ends.Any(j => TileColours.IsCrossing(m[j]) || m[j] == TileColours.RiverMouth)) return null;
            var other = Nb(ends[0]).Where(j => j != i && Adjacent(ends[1], j)).DefaultIfEmpty(-1).First();
            if (other < 0 || m[other] != TileColours.Land && !TileColours.IsRock(m[other])) return null;
            if (Nb(other).Any(j => m[j] == TileColours.Sea || TileColours.IsRiver(m[j]) && j != i && !ends.Contains(j))) return null;
            Set(other, TileColours.River);
            Set(i, LandUnder(i));
            foreach (var end in ends)
            {
                var around = Nb(end).Where(j => TileColours.IsRiver(m[j])).ToList();
                if (around.Any(a => around.Any(b => a != b && Adjacent(a, b)))) return Refuse();
            }
            return Undo();
        }

        // takes away i and the next river hexes, then tidies the new ends
        List<(int, uint)>? Remove(int i, int count)
        {
            var run = new List<int> { i };
            while (run.Count < count)
            {
                var next = Nb(run[^1]).Where(j => TileColours.IsRiver(m[j]) && !run.Contains(j)).ToList();
                if (next.Count == 0) return null;
                run.Add(next[0]);
            }
            if (run.Any(j => !TileColours.IsRiver(m[j]))) return null;
            foreach (var j in run)
                Set(j, TileColours.IsCrossing(m[j]) ? TileColours.RoadOf(m[j]) : m[j] == TileColours.RiverMouth ? TileColours.Beach : LandUnder(j));
            for (var pass = 0; pass < 3; pass++)
                foreach (var j in Ring(run, 2 + pass))
                {
                    if (!TileColours.IsRiver(m[j])) continue;
                    var n = Nb(j).Count(k => TileColours.IsRiver(m[k]));
                    if (TileColours.IsCrossing(m[j])) { if (n < 2) Set(j, TileColours.RoadOf(m[j])); }
                    else if (n == 0) Set(j, m[j] == TileColours.RiverMouth ? TileColours.Beach : LandUnder(j));
                    else if (n == 1 && m[j] == TileColours.River) Set(j, TileColours.RiverStart);
                }
            foreach (var j in Ring(run, 1)) if (m[j] == TileColours.Cliff && Touches(m, j, TileColours.Beach)) Set(j, TileColours.CliffEnd);
            return Ring(run, 2).Any(j => Unseen(m, j) && !Unseen(reference, j)) ? Refuse() : Undo();
        }

        uint LandUnder(int j) => _land[j] is var v && (v == TileColours.Sea || TileColours.IsRiver(v) || TileColours.IsRoad(v) || TileColours.IsCoast(v)) ? TileColours.Land : v;
    }
}
