namespace Atlas3K.Core.Campaign.AiPathfinding;

/// <summary>
/// Cheapest army route between hexes on the game's movement grid (<see cref="CampaignPathGrid"/>): Dijkstra with
/// back-links, so the path and the cost of every step come out, not just the total. The game's own search finds the
/// same costs (docs/hlp_spd.md). Via points are visited in order; avoided hexes are never entered.
///
/// Settlement slots: the grid built with map_data.esf zeroes slot edges like the game. Without map_data, pass the
/// map.hex slot hexes as <c>hexSlots</c>: every step into or out of one costs 0 and ignores the hex-type table (the
/// model of research/hlp_spd/route_view.py).
/// </summary>
public sealed class RouteFinder
{
    public enum StepKind { Road, Terrain, Bridge, Beach, Slot }

    public readonly record struct Step(int From, int To, uint Cost, StepKind Kind);

    public sealed record Route(IReadOnlyList<Step> Steps, ulong Total)
    {
        public int Count(StepKind k) => Steps.Count(s => s.Kind == k);
        public ulong Cost(StepKind k) => (ulong)Steps.Where(s => s.Kind == k).Sum(s => (long)s.Cost);
    }

    private const int RoadSlot = 0x3E;
    private readonly CampaignPathGrid _grid;
    private readonly HashSet<int>? _hexSlots;

    public CampaignPathGrid Grid => _grid;

    public RouteFinder(CampaignPathGrid grid, IEnumerable<int>? hexSlots = null)
    {
        _grid = grid;
        _hexSlots = hexSlots is null ? null : [.. hexSlots];
    }

    /// <summary>Kind of the grid edge leaving hex h in direction d.</summary>
    public StepKind EdgeKind(int h, int d, uint cost)
    {
        var index = _grid.EdgeBytes[h * 6 + d] & 0x3F;
        if (index == RoadSlot) return StepKind.Road;
        if (index is 1 or 2) return StepKind.Beach;
        if (index == 0 && cost == 0) return StepKind.Slot;
        return StepKind.Terrain;
    }

    /// <summary>Cheapest route from any hex of <paramref name="from"/> through each via set in turn to any hex of
    /// <paramref name="to"/>; null when there is none.</summary>
    public Route? Find(IReadOnlyCollection<int> from, IReadOnlyCollection<int> to,
                       IEnumerable<IReadOnlyCollection<int>>? via = null, ISet<int>? avoid = null)
    {
        var points = new List<IReadOnlyCollection<int>> { from };
        if (via is not null) points.AddRange(via);
        points.Add(to);
        var steps = new List<Step>();
        ulong total = 0;
        IReadOnlyCollection<int> cur = from;
        for (var i = 1; i < points.Count; i++)
        {
            var seg = Segment(cur, points[i], avoid);
            if (seg is null) return null;
            steps.AddRange(seg.Value.Steps);
            total += seg.Value.Cost;
            cur = [seg.Value.End];
        }
        return new Route(steps, total);
    }

    private (List<Step> Steps, ulong Cost, int End)? Segment(IReadOnlyCollection<int> src, IReadOnlyCollection<int> dst, ISet<int>? avoid)
    {
        var n = _grid.Width * _grid.Height;
        var dist = new ulong[n];
        Array.Fill(dist, ulong.MaxValue);
        var prev = new Dictionary<int, Step>();
        var done = new bool[n];
        var target = dst as ISet<int> ?? new HashSet<int>(dst);
        var pq = new PriorityQueue<int, ulong>();
        foreach (var s in src) { dist[s] = 0; pq.Enqueue(s, 0); }

        void Relax(int h, int nb, ulong d, uint c, StepKind kind)
        {
            if (done[nb] || avoid is not null && avoid.Contains(nb)) return;
            var nd = d + c;
            if (nd >= dist[nb]) return;
            dist[nb] = nd;
            prev[nb] = new Step(h, nb, c, kind);
            pq.Enqueue(nb, nd);
        }

        while (pq.TryDequeue(out var h, out var d))
        {
            if (done[h] || d != dist[h]) continue;
            done[h] = true;
            if (target.Contains(h))
            {
                var path = new List<Step>();
                for (var x = h; prev.TryGetValue(x, out var st) && !src.Contains(x); x = st.From) path.Add(st);
                path.Reverse();
                return (path, d, h);
            }
            for (var dir = 0; dir < 6; dir++)
            {
                var nb = _grid.Neighbour[h * 6 + dir];
                if (nb < 0) continue;
                if (_hexSlots is not null && (_hexSlots.Contains(h) || _hexSlots.Contains(nb)))
                {
                    Relax(h, nb, d, 0, StepKind.Slot);
                    continue;
                }
                var c = _grid.Forward[h * 6 + dir];
                if (c == CampaignPathGrid.NoEdge) continue;
                Relax(h, nb, d, c, EdgeKind(h, dir, c));
            }
            for (var l = _grid.LinkStart[h]; l < _grid.LinkStart[h + 1]; l++)
                Relax(h, _grid.Links[l], d, CampaignPathGrid.BridgeCost, StepKind.Bridge);
        }
        return null;
    }
}
