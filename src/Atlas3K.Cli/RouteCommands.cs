using System.Globalization;
using System.Text;
using System.Text.Json;
using Atlas3K.Core;
using Atlas3K.Core.Campaign.AiPathfinding;
using Atlas3K.Formats.Maps;

/// <summary>
/// route: the game's cheapest army route between two settlements / hexes, with the cost and kind of every step.
///   route --from &lt;region key|onscreen name|x,y&gt; --to &lt;...&gt; [--via x,y]... [--avoid x,y,r]... [--ppd P] [--hex H]
///         [--map-data M] [--roads-from-hex H2] [--loc regions.loc.tsv] [--tilemap png] [--png out.png] [--csv out.csv] [--json]
///   Grid: the ppd (default: the kit working_data campaign map), slots from map_data.esf (--map-data, or next to the ppd)
///   or, with --slots hex, from the map.hex. --roads-from-hex replaces the ppd roads with the roads CAIME would trace
///   from that map.hex (preview a road edit before building). With --via/--avoid the unconstrained best route is drawn too.
/// ghost-roads: painted map.hex road hexes CAIME's ppd tracer never reaches (they cost terrain in the game).
///   ghost-roads [--hex H] [--box x0,x1,y0,y1] [--json out.json]
/// route-pairs: many settlement routes on one grid (same grid options as route).
///   route-pairs (--pairs pairs.csv | --adjacent) [--out out.csv] [--paths paths.tsv] [--png-dir dir [--loc regions.loc.tsv]]
/// </summary>
static class RouteCommands
{
    public static readonly HashSet<string> Names = ["route", "ghost-roads", "route-pairs"];

    static string? Option(string[] a, string name)
    {
        var i = Array.IndexOf(a, name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }

    static IEnumerable<string> Options(string[] a, string name)
    {
        for (var i = 0; i + 1 < a.Length; i++)
            if (a[i] == name) yield return a[i + 1];
    }

    public static int Run(ProjectPaths paths, string command, string[] a)
    {
        paths = MapCatalog.WithRememberedMap(paths, AppSettings.Current);   // no --map: the map the app has open, not vanilla
        var hexPath = Option(a, "--hex") ?? Path.Combine(paths.AkDesignCampaignMapDir, "map.hex");
        var hex = MapHexFile.Read(hexPath);
        return command switch { "ghost-roads" => Ghosts(hex, a), "route-pairs" => Pairs(paths, hex, a), _ => Route(paths, hex, a) };
    }

    static int Ghosts(MapHexFile hex, string[] a)
    {
        var t = RoadTracer.Trace(hex);
        var ghosts = t.Ghosts().ToList();
        Console.WriteLine($"routes {t.Routes.Count}, painted road hexes {t.RoadHexCount}, ghost (not in any route) {ghosts.Count}");
        if (Option(a, "--ppd") is { } pp)
        {
            var ppd = PathfindingPpd.Read(pp);
            var inPpd = new HashSet<int>(ppd.Roads.SelectMany(r => r.Hexes).Select(h => h.Y * hex.Width + h.X));
            var used = Enumerable.Range(0, t.Used.Length).Where(i => t.Used[i]).ToHashSet();
            Console.WriteLine($"vs ppd: ppd road hexes {inPpd.Count}, traced {used.Count}, traced-not-in-ppd {used.Count(h => !inPpd.Contains(h))}, ppd-not-traced {inPpd.Count(h => !used.Contains(h))}");
            var ppdMask = new byte[t.Used.Length];
            foreach (var (_, hs) in ppd.Roads)
                foreach (var (x, y, m) in hs) ppdMask[y * hex.Width + x] |= m;
            var walked = t.WalkedMasks();
            var diff = Enumerable.Range(0, walked.Length).Where(i => walked[i] != ppdMask[i]).ToList();
            Console.WriteLine($"edge masks: {diff.Count} hexes differ from the ppd's (walked edges)" +
                              (diff.Count > 0 ? ": " + string.Join(" ", diff.Take(12).Select(i => $"{i % hex.Width},{i / hex.Width} {walked[i]}/{ppdMask[i]}")) : ""));
        }
        if (Option(a, "--box") is { } b)
        {
            var v = b.Split(',').Select(int.Parse).ToArray();
            var inBox = ghosts.Where(g => g.X >= v[0] && g.X < v[1] && g.Y >= v[2] && g.Y < v[3]).ToList();
            Console.WriteLine($"ghost hexes in box: {inBox.Count} {string.Join(" ", inBox.Take(80).Select(g => $"{g.X},{g.Y}"))}");
        }
        if (Option(a, "--json") is { } j)
            File.WriteAllText(j, JsonSerializer.Serialize(new { ghost = ghosts.Select(g => new[] { g.X, g.Y }) }));
        return 0;
    }

    static Dictionary<string, string> OnscreenNames(string? loc)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (loc is null || !File.Exists(loc)) return d;
        foreach (var line in File.ReadLines(loc))
        {
            var p = line.Split('\t');
            if (p.Length > 1 && p[0].StartsWith("regions_onscreen_")) d.TryAdd(p[1], p[0]["regions_onscreen_".Length..]);
        }
        return d;
    }

    /// <summary>Hexes of a settlement (its main slot) or a single "x,y" hex.</summary>
    static (string Label, HashSet<int> Hexes) Resolve(string arg, MapHexFile hex, Dictionary<string, string> names)
    {
        if (arg.Contains(','))
        {
            var v = arg.Split(',').Select(int.Parse).ToArray();
            return (arg, [v[1] * hex.Width + v[0]]);
        }
        var key = hex.LandRegions.Contains(arg) ? arg : names.GetValueOrDefault(arg)
                  ?? throw new ArgumentException($"unknown settlement '{arg}' (give a region key, x,y, or --loc for onscreen names)");
        var set = new HashSet<int>();
        for (var y = 0; y < hex.Height; y++)
        for (var x = 0; x < hex.Width; x++)
            if (hex.SlotAt(x, y) == 0 && hex.RegionAt(x, y) == key) set.Add(y * hex.Width + x);
        if (set.Count == 0) throw new ArgumentException($"{key} has no main-slot hexes in the map.hex");
        return (arg, set);
    }

    /// <summary>The route grid of the options (--ppd, --roads-from-hex, --slots, --map-data, --road).</summary>
    static RouteFinder Finder(ProjectPaths paths, MapHexFile hex, string[] a, out string ppdPath, out bool slotsFromHex)
    {
        ppdPath = Option(a, "--ppd") ?? Path.Combine(paths.AkWorkingCampaignMapDir, "pathfinding.ppd");
        var ppd = PathfindingPpd.Read(ppdPath);
        if (Option(a, "--roads-from-hex") is { } rh) RoadTracer.ApplyRoads(ppd, MapHexFile.Read(rh));
        slotsFromHex = Option(a, "--slots") == "hex";
        var mdPath = Option(a, "--map-data") ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ppdPath))!, "map_data.esf");
        MapDataRegions? regions = null;
        if (!slotsFromHex)
        {
            if (File.Exists(mdPath)) regions = MapDataRegions.Read(mdPath);
            else slotsFromHex = true;
        }
        var settings = new CampaignPathGrid.Settings(RoadCost: uint.Parse(Option(a, "--road") ?? "100"));
        var grid = new CampaignPathGrid(ppd, regions, settings);
        IEnumerable<int>? hexSlots = null;
        if (slotsFromHex)
        {
            var s = new List<int>();
            for (var y = 0; y < hex.Height; y++)
            for (var x = 0; x < hex.Width; x++)
                if (hex.SlotAt(x, y) >= 0) s.Add(y * hex.Width + x);
            hexSlots = s;
        }
        return new RouteFinder(grid, hexSlots);
    }

    /// <summary>route-pairs: one route per settlement pair, the grid built once. Pairs from --pairs (csv, first two
    /// columns region keys, header skipped) or --adjacent (every two land regions whose hexes touch). Writes --out csv
    /// (cost and steps by kind, ghost-road steps, centroid distance) and, with --paths, each route's hex list.</summary>
    static int Pairs(ProjectPaths paths, MapHexFile hex, string[] a)
    {
        var finder = Finder(paths, hex, a, out var ppdPath, out _);
        int W = hex.Width, H = hex.Height;
        var towns = new Dictionary<string, HashSet<int>>();
        for (var y = 0; y < H; y++)
        for (var x = 0; x < W; x++)
            if (hex.SlotAt(x, y) == 0 && hex.RegionAt(x, y) is { } r)
            {
                if (!towns.TryGetValue(r, out var set)) towns[r] = set = [];
                set.Add(y * W + x);
            }
        var pairs = new List<(string A, string B)>();
        if (Option(a, "--pairs") is { } pf)
            pairs.AddRange(File.ReadLines(pf).Skip(1).Select(l => l.Split(',')).Where(p => p.Length > 1).Select(p => (p[0], p[1])));
        if (a.Contains("--adjacent"))
        {
            var seen = new HashSet<(int, int)>();
            for (var h = 0; h < W * H; h++)
            {
                var ra = hex.RegionIndexAt(h % W, h / W);
                if (ra < 0) continue;
                for (var d = 0; d < 6; d++)
                {
                    var nb = finder.Grid.Neighbour[h * 6 + d];
                    if (nb < 0) continue;
                    var rb = hex.RegionIndexAt(nb % W, nb / W);
                    if (rb > ra) seen.Add((ra, rb));
                }
            }
            foreach (var (ra, rb) in seen)
                if (hex.RegionName(ra) is { } na && hex.RegionName(rb) is { } nb2 && towns.ContainsKey(na) && towns.ContainsKey(nb2))
                    pairs.Add((na, nb2));
        }
        var tracer = RoadTracer.Trace(hex);
        (double X, double Z) Centre(HashSet<int> s) =>
            (s.Average(h => h % W * 0.668), s.Average(h => h / W * 0.772 + (h % W & 1) * 0.386));
        var sb = new StringBuilder("a,b,status,total,steps,road_steps,road_cost,terrain_steps,terrain_cost,bridge_steps,bridge_cost,beach_steps,beach_cost,slot_steps,ghost_steps,crow\n");
        var sp = Option(a, "--paths") is not null ? new StringBuilder("a\tb\tpath\n") : null;
        var kinds = new[] { RouteFinder.StepKind.Road, RouteFinder.StepKind.Terrain, RouteFinder.StepKind.Bridge, RouteFinder.StepKind.Beach };
        var done = 0;
        var pngDir = Option(a, "--png-dir");
        var byFrom = new Dictionary<string, List<(string To, RouteFinder.Route Route)>>();
        foreach (var (pa, pb) in pairs)
        {
            if (!towns.TryGetValue(pa, out var ha) || !towns.TryGetValue(pb, out var hb)) { sb.Append($"{pa},{pb},missing,,,,,,,,,,,,,\n"); continue; }
            var (ax, az) = Centre(ha); var (bx, bz) = Centre(hb);
            var crow = Math.Sqrt((ax - bx) * (ax - bx) + (az - bz) * (az - bz));
            var r = finder.Find(ha, hb);
            if (r is null) { sb.Append(CultureInfo.InvariantCulture, $"{pa},{pb},nopath,,,,,,,,,,,,,{crow:F2}\n"); continue; }
            sb.Append(CultureInfo.InvariantCulture, $"{pa},{pb},ok,{r.Total},{r.Steps.Count}");
            foreach (var k in kinds) sb.Append(CultureInfo.InvariantCulture, $",{r.Count(k)},{r.Cost(k)}");
            sb.Append(CultureInfo.InvariantCulture, $",{r.Count(RouteFinder.StepKind.Slot)},{r.Steps.Count(s => s.Kind == RouteFinder.StepKind.Terrain && tracer.IsGhost(s.To % W, s.To / W))},{crow:F2}\n");
            sp?.Append($"{pa}\t{pb}\t{string.Join(' ', r.Steps.Select(s => $"{s.To}:{s.Kind.ToString()[0]}{s.Cost}"))}\n");
            if (pngDir is not null)
            {
                if (!byFrom.TryGetValue(pa, out var list)) byFrom[pa] = list = [];
                list.Add((pb, r));
            }
            if (++done % 100 == 0) Console.Error.WriteLine($"  {done}/{pairs.Count}");
        }
        var outPath = Option(a, "--out") ?? "route_pairs.csv";
        File.WriteAllText(outPath, sb.ToString());
        if (sp is not null) File.WriteAllText(Option(a, "--paths")!, sp.ToString());
        if (pngDir is not null)
        {
            // one picture per first settlement: its routes, each with a "name: cost" box (labels = --loc onscreen names)
            Directory.CreateDirectory(pngDir);
            var shown = OnscreenNames(Option(a, "--loc")).GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);
            string Name(string key) => shown.GetValueOrDefault(key) ?? key;
            var tileMap = Option(a, "--tilemap") ?? Path.Combine(paths.AkTerrainDir, "tile_map.png");
            foreach (var (from, routes) in byFrom)
            {
                var layers = routes.Select(t => new RouteRenderer.Layer($"{Name(t.To)} {t.Route.Steps.Count} steps", t.Route)).ToList();
                var labels = new List<(string, int)> { (Name(from), towns[from].Min()) };
                labels.AddRange(routes.Select(t => (Name(t.To), towns[t.To].Min())));
                var box = RouteRenderer.Box(W, layers, labels.Select(l => l.Item2));
                RouteRenderer.Write(Path.Combine(pngDir, from + ".png"), tileMap, W, H, box, layers, labels, scale: 3);
            }
            Console.WriteLine($"{byFrom.Count} route pictures -> {pngDir}");
        }
        Console.WriteLine($"{pairs.Count} pairs -> {outPath} (ppd {ppdPath}, width {W})");
        return 0;
    }

    static int Route(ProjectPaths paths, MapHexFile hex, string[] a)
    {
        var finder = Finder(paths, hex, a, out var ppdPath, out var slotsFromHex);
        var names = OnscreenNames(Option(a, "--loc"));
        var from = Resolve(Option(a, "--from") ?? throw new ArgumentException("--from is required"), hex, names);
        var to = Resolve(Option(a, "--to") ?? throw new ArgumentException("--to is required"), hex, names);
        var via = Options(a, "--via").Select(v => (IReadOnlyCollection<int>)Resolve(v, hex, names).Hexes).ToList();
        var avoid = new HashSet<int>();
        foreach (var s in Options(a, "--avoid"))
        {
            var v = s.Split(',').Select(int.Parse).ToArray();
            for (var y = v[1] - v[2] - 1; y <= v[1] + v[2] + 1; y++)
            for (var x = v[0] - v[2] - 1; x <= v[0] + v[2] + 1; x++)
            {
                if ((uint)x >= (uint)hex.Width || (uint)y >= (uint)hex.Height) continue;
                double dx = (x - v[0]) * 0.668, dz = (y - v[1]) * 0.772 + ((x & 1) - (v[0] & 1)) * 0.386;
                if (dx * dx + dz * dz <= v[2] * 0.75 * (v[2] * 0.75)) avoid.Add(y * hex.Width + x);
            }
        }
        var layers = new List<RouteRenderer.Layer>();
        var constrained = via.Count > 0 || avoid.Count > 0;
        var best = finder.Find(from.Hexes, to.Hexes);
        if (constrained)
        {
            var forced = finder.Find(from.Hexes, to.Hexes, via, avoid);
            if (forced is not null) layers.Add(new("forced (via/avoid)", forced));
            if (best is not null) layers.Add(new("best", best, Dashed: true));
        }
        else if (best is not null) layers.Add(new("best", best));
        if (layers.Count == 0) { Console.WriteLine("NO PATH"); return 1; }
        var kinds = Enum.GetValues<RouteFinder.StepKind>();
        foreach (var l in layers)
            Console.WriteLine($"{l.Name}: total {l.Route.Total}, {l.Route.Steps.Count} steps; " +
                              string.Join(", ", kinds.Select(k => $"{k.ToString().ToLowerInvariant()} {l.Route.Count(k)} steps / {l.Route.Cost(k)}")));
        var W = hex.Width;
        if (Option(a, "--csv") is { } csv)
        {
            var sb = new StringBuilder("route,step,from,to,cost,kind,cum,impassable_to,river_to,road_bits_to,ghost_road_to\n");
            var tracer = RoadTracer.Trace(hex);
            foreach (var l in layers)
            {
                ulong cum = 0;
                for (var i = 0; i < l.Route.Steps.Count; i++)
                {
                    var s = l.Route.Steps[i];
                    cum += s.Cost;
                    int tx = s.To % W, ty = s.To / W;
                    sb.Append(CultureInfo.InvariantCulture,
                        $"{l.Name},{i},\"{s.From % W},{s.From / W}\",\"{tx},{ty}\",{s.Cost},{s.Kind.ToString().ToLowerInvariant()},{cum},{(hex.ImpassableAt(tx, ty) ? 1 : 0)},{hex.RiverAt(tx, ty)},{hex.RoadAt(tx, ty)},{(tracer.IsGhost(tx, ty) ? 1 : 0)}\n");
                }
            }
            File.WriteAllText(csv, sb.ToString());
        }
        if (Option(a, "--png") is { } png)
        {
            var labels = new List<(string, int)> { (from.Label, from.Hexes.Min()), (to.Label, to.Hexes.Min()) };
            var box = Option(a, "--box") is { } bs && bs.Split(',').Select(int.Parse).ToArray() is { Length: 4 } bv
                ? (bv[0], bv[1], bv[2], bv[3])
                : RouteRenderer.Box(W, layers, from.Hexes.Concat(to.Hexes));
            var tileMap = Option(a, "--tilemap") ?? Path.Combine(paths.AkTerrainDir, "tile_map.png");
            RouteRenderer.Write(png, tileMap, W, hex.Height, box, layers, labels);
        }
        if (a.Contains("--json"))
            Console.WriteLine(JsonSerializer.Serialize(layers.Select(l => new
            {
                name = l.Name, total = l.Route.Total,
                steps = l.Route.Steps.Select(s => new { from = new[] { s.From % W, s.From / W }, to = new[] { s.To % W, s.To / W }, cost = s.Cost, kind = s.Kind.ToString().ToLowerInvariant() }),
            })));
        Console.WriteLine($"grid: ppd {ppdPath}; slots from {(slotsFromHex ? "map.hex" : "map_data.esf")}" +
                          (Option(a, "--roads-from-hex") is { } r2 ? $"; roads traced from {r2}" : ""));
        return 0;
    }
}
