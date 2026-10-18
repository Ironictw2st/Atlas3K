using Atlas3K.Formats.Maps;

namespace Atlas3K.Core.Campaign.AiPathfinding;

/// <summary>
/// Which painted map.hex roads reach pathfinding.ppd: a port of CAIME's TownRouteTracer (the ppd ROAD_SEGMENTS
/// source; Python replica research/main190/road_trace.py, which matches the 190E ppd to 18 of 19,856 hexes).
/// Walks the road edge bits out of every main-slot town hex, branching at junctions; a walk that reaches another
/// town's main slot registers a route. Dead-end walks are dropped (unless they run entirely through sprawl), and a
/// walk that wanders into another town's sprawl may only continue inside that sprawl. Road hexes no registered route
/// uses are "ghost roads": drawn on the map, but the game charges terrain cost there.
/// </summary>
public sealed class RoadTracer
{
    public int Width { get; }
    public int Height { get; }
    /// <summary>Hexes some registered route runs through (row-major).</summary>
    public bool[] Used { get; }
    /// <summary>Registered routes: region indices (map.hex land+sea order) and the hexes walked.</summary>
    public List<(int RegionA, int RegionB, int[] Hexes)> Routes { get; } = [];
    private readonly MapHexFile _hex;

    private RoadTracer(MapHexFile hex)
    {
        _hex = hex;
        Width = hex.Width;
        Height = hex.Height;
        Used = new bool[Width * Height];
    }

    public bool IsGhost(int x, int y) => _hex.RoadAt(x, y) != 0 && !Used[y * Width + x];

    public IEnumerable<(int X, int Y)> Ghosts()
    {
        for (var y = 0; y < Height; y++)
        for (var x = 0; x < Width; x++)
            if (IsGhost(x, y)) yield return (x, y);
    }

    public int GhostCount => Ghosts().Count();
    public int RoadHexCount { get { var n = 0; for (var y = 0; y < Height; y++) for (var x = 0; x < Width; x++) if (_hex.RoadAt(x, y) != 0) n++; return n; } }

    /// <summary>The traced roads as a ppd road layer (one segment, every used hex with the edges routes walk), for
    /// previewing a map.hex road edit in <see cref="CampaignPathGrid"/> before a build.</summary>
    public (List<(ushort From, ushort To)> RegionPairs, List<(ushort X, ushort Y, byte Mask)> Hexes) RoadLayer()
    {
        var mask = WalkedMasks();
        var hexes = new List<(ushort, ushort, byte)>();
        for (var y = 0; y < Height; y++)
        for (var x = 0; x < Width; x++)
            if (Used[y * Width + x]) hexes.Add(((ushort)x, (ushort)y, mask[y * Width + x]));
        return ([], hexes);
    }

    /// <summary>Per hex, the road edges some registered route walks (CAIME's segment masks, OR-ed). A painted edge
    /// between two used hexes that no route walks (e.g. a cross-link between two chains) is not a road in the ppd.</summary>
    public byte[] WalkedMasks()
    {
        var mask = new byte[Width * Height];
        foreach (var (_, _, hexes) in Routes)
            for (var i = 0; i + 1 < hexes.Length; i++)
            {
                int a = hexes[i], b = hexes[i + 1];
                for (var d = 0; d < 6; d++)
                    if (Neighbour(a % Width, a / Width, d, out var nx, out var ny) && ny * Width + nx == b)
                    {
                        mask[a] |= (byte)(1 << d);
                        mask[b] |= (byte)(1 << (d + 3) % 6);
                        break;
                    }
            }
        return mask;
    }

    /// <summary>Replaces <paramref name="ppd"/>'s road segments with the roads traced from <paramref name="hex"/>.</summary>
    public static void ApplyRoads(PathfindingPpd ppd, MapHexFile hex)
    {
        var t = Trace(hex);
        ppd.Roads.Clear();
        ppd.Roads.Add(t.RoadLayer());
    }

    private bool Neighbour(int x, int y, int d, out int nx, out int ny)
    {
        var (dx, dy) = PathfindingPpd.Directions[x & 1][d];
        nx = x + dx;
        ny = y + dy;
        return (uint)nx < (uint)Width && (uint)ny < (uint)Height;
    }

    private sealed class Step
    {
        public int Dep;
        public int Ent;
        public int EntSprawl;
        public int Unexplored;
    }

    public static RoadTracer Trace(MapHexFile hex)
    {
        var t = new RoadTracer(hex);
        t.Run();
        return t;
    }

    private void Run()
    {
        int W = Width;
        var chain = new List<Step>();
        var onWalk = new int[W * Height];
        var origin = -1;

        int Road(int h) => _hex.RoadAt(h % W, h / W);
        bool Spr(int h) => _hex.SprawlAt(h % W, h / W);
        int Reg(int h) => _hex.RegionIndexAt(h % W, h / W);
        bool Main(int h) => _hex.SlotAt(h % W, h / W) == 0;

        void Register(int a, int b)
        {
            if (a == b && !chain.TrueForAll(s => Spr(s.Dep))) return;
            var hexes = new int[chain.Count + 1];
            for (var i = 0; i < chain.Count; i++) hexes[i] = chain[i].Dep;
            hexes[^1] = chain[^1].Ent;
            Routes.Add((Math.Min(a, b), Math.Max(a, b), hexes));
            foreach (var h in hexes) Used[h] = true;
        }

        void Enter(int dep, int d, int depSprawl)
        {
            if (!Neighbour(dep % W, dep / W, d, out var nx, out var ny)) return;
            var ent = ny * W + nx;
            var entSprawl = Spr(ent) ? Reg(ent) : -1;
            chain.Add(new Step { Dep = dep, Ent = ent, EntSprawl = entSprawl });
            onWalk[dep]++;
            if (depSprawl != -1 && depSprawl != origin && entSprawl != depSprawl) return;
            if (Main(ent)) { Register(origin, Reg(ent)); return; }
            var onward = Road(ent) & ~(1 << (d + 3) % 6);
            if (onward == 0)
            {
                if (origin >= 0) Register(origin, origin);
                return;
            }
            if (onWalk[ent] > 0) return;
            chain[^1].Unexplored = onward;
        }

        for (var h = 0; h < W * Height; h++)
        {
            if (!Main(h) || Road(h) == 0) continue;
            origin = Reg(h);
            for (var d0 = 0; d0 < 6; d0++)
            {
                if ((Road(h) >> d0 & 1) == 0) continue;
                Enter(h, d0, Spr(h) ? origin : -1);
                while (chain.Count > 0)
                {
                    var st = chain[^1];
                    if (st.Unexplored == 0)
                    {
                        onWalk[st.Dep]--;
                        chain.RemoveAt(chain.Count - 1);
                        continue;
                    }
                    var b = System.Numerics.BitOperations.TrailingZeroCount(st.Unexplored);
                    st.Unexplored &= ~(1 << b);
                    Enter(st.Ent, b, st.EntSprawl);
                }
            }
        }
    }
}
