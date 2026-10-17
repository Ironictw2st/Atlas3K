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
/// </summary>
static class RouteCommands
{
    public static readonly HashSet<string> Names = ["route", "ghost-roads"];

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
        return command == "ghost-roads" ? Ghosts(hex, a) : Route(paths, hex, a);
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

    static int Route(ProjectPaths paths, MapHexFile hex, string[] a)
    {
        var ppdPath = Option(a, "--ppd") ?? Path.Combine(paths.AkWorkingCampaignMapDir, "pathfinding.ppd");
        var ppd = PathfindingPpd.Read(ppdPath);
        if (Option(a, "--roads-from-hex") is { } rh) RoadTracer.ApplyRoads(ppd, MapHexFile.Read(rh));
        var slotsFromHex = Option(a, "--slots") == "hex";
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
        var finder = new RouteFinder(grid, hexSlots);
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
