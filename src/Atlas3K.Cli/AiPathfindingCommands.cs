using System.Diagnostics;
using System.Globalization;
using Atlas3K.Core;
using Atlas3K.Core.Campaign.AiPathfinding;
using Atlas3K.Formats.Esf;
using Atlas3K.Formats.Maps;

/// <summary>
/// hlp-spd: builds a campaign map's hlp_data.esf / spd_data.esf from its pathfinding.ppd + map_data.esf (the native
/// replacement for the game's reprocess_hlp_data / reprocess_spd_data) and optionally compares them with reference files.
///   hlp-spd --in &lt;dir with pathfinding.ppd, map_data.esf&gt; [--out &lt;dir&gt;] [--compare &lt;dir with reference esf&gt;]
///           [--only hlp|spd] [--legacy-stl] [--threshold f] [--centre-blocked] [--threads n] [--spd full|game]
/// </summary>
static class AiPathfindingCommands
{
    public static readonly HashSet<string> Names = ["hlp-spd", "map-data-reencode"];

    static string? Option(string[] a, string name)
    {
        var i = Array.IndexOf(a, name);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }

    /// <summary>--spd full|game: spd layout on maps over 1024 hexes (full map = default; game = CA's 1024 fold).</summary>
    public static SpdLayout SpdLayoutOption(string[] a) => Option(a, "--spd") switch
    {
        null or "full" => SpdLayout.FullMap,
        "game" => SpdLayout.GameFold,
        var v => throw new ArgumentException($"--spd {v}: expected full or game"),
    };

    public static int Run(ProjectPaths paths, string command, string[] a)
    {
        if (command == "map-data-reencode") return Reencode(a);
        var inDir = Option(a, "--in") ?? paths.AkWorkingCampaignMapDir;
        var outDir = Option(a, "--out");
        var compare = Option(a, "--compare");
        var only = Option(a, "--only");
        var threads = int.Parse(Option(a, "--threads") ?? "0");
        var sw = Stopwatch.StartNew();
        var ppd = PathfindingPpd.Read(Path.Combine(inDir, "pathfinding.ppd"));
        var regions = MapDataRegions.Read(Path.Combine(inDir, "map_data.esf"));
        if (regions.Problem is { } problem) { Console.Error.WriteLine(problem); return 1; }
        // the layout comes from the file; the option only says what the caller expects
        if (Option(a, "--region-bits") is { } want && int.Parse(want) != regions.RegionBits)
        {
            Console.Error.WriteLine($"map_data.esf is in the {regions.RegionBits}-bit layout, not {want} (map-data-reencode converts it)");
            return 1;
        }
        if (regions.ExtendedNote is { } extended) Console.WriteLine(extended);
        var settings = AiPathfindingStep.DbSettings(paths);
        Console.WriteLine($"read {ppd.Width}x{ppd.Height}, {regions.Regions.Count} regions in {sw.Elapsed.TotalSeconds:F2} s; road {settings.RoadCost} beach {settings.LandToSeaCost}/{settings.SeaToLandCost}");
        var ts = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var exit = 0;
        if (only is null or "spd")
        {
            var t = Stopwatch.StartNew();
            var grid = new CampaignPathGrid(ppd, regions, settings);
            if (Option(a, "--dump-grid") is { } dump) // research: forward edge costs (u32 per hex·6) + types
            {
                File.WriteAllBytes(dump + ".fwd", System.Runtime.InteropServices.MemoryMarshal.AsBytes(grid.Forward.AsSpan()).ToArray());
                File.WriteAllBytes(dump + ".types", grid.Types);
                File.WriteAllBytes(dump + ".edges", grid.EdgeBytes);
                File.WriteAllBytes(dump + ".areas", System.Runtime.InteropServices.MemoryMarshal.AsBytes(regions.AreaMap.AsSpan()).ToArray());
                File.WriteAllLines(dump + ".regions.txt", regions.Regions.Select((r, i) =>
                    $"{i}\t{r.Key}\t{r.IsSea}\t{r.Settlement}\t{r.Port}\t{string.Join(";", r.PrimarySlot)}\t{string.Join(";", r.PortSlot)}"));
            }
            var refPath = compare is null ? null : Path.Combine(compare, "spd_data.esf");
            var refSpd = refPath is not null && File.Exists(refPath) ? SpdData.Read(refPath) : null;
            var spd = SpdBuilder.Build(grid, refSpd?.Timestamp ?? ts, maxThreads: threads, layout: SpdLayoutOption(a));
            var bytes = spd.ToBytes();
            Console.WriteLine($"spd: {spd.Width}x{spd.Height} cells, {bytes.Length:N0} bytes in {t.Elapsed.TotalSeconds:F2} s");
            if (SpdBuilder.ExceedsSparseMap(grid))
                Console.WriteLine("note: " + AiPathfindingStep.LargeMapNote(ppd.Width, ppd.Height, spd, SpdLayoutOption(a)));
            if (outDir is not null) { Directory.CreateDirectory(outDir); File.WriteAllBytes(Path.Combine(outDir, "spd_data.esf"), bytes); }
            if (refPath is not null && File.Exists(refPath))
            {
                var same = File.ReadAllBytes(refPath).AsSpan().SequenceEqual(bytes);
                Console.WriteLine($"spd vs reference: {(same ? "byte-identical" : "DIFFERENT")}");
                if (!same) exit = 1;
            }
        }
        if (only is null or "hlp")
        {
            var t = Stopwatch.StartNew();
            var refPath = compare is null ? null : Path.Combine(compare, "hlp_data.esf");
            var refHlp = refPath is not null && File.Exists(refPath) ? HlpData.Read(refPath) : null;
            var opt = new HlpBuilder.Options
            {
                LegacyStlOrder = a.Contains("--legacy-stl"),
                CentrePathZero = !a.Contains("--centre-blocked"),
                RefineThreshold = float.Parse(Option(a, "--threshold") ?? "0", CultureInfo.InvariantCulture),
                MaxThreads = threads,
            };
            var hlp = HlpBuilder.Build(ppd, regions, settings, refHlp?.Timestamp ?? ts, Console.WriteLine, opt);
            var bytes = hlp.ToBytes();
            Console.WriteLine($"hlp: {hlp.Nodes.Count} nodes, {bytes.Length:N0} bytes in {t.Elapsed.TotalSeconds:F2} s");
            if (outDir is not null) { Directory.CreateDirectory(outDir); File.WriteAllBytes(Path.Combine(outDir, "hlp_data.esf"), bytes); }
            if (refHlp is not null)
            {
                var same = File.ReadAllBytes(refPath!).AsSpan().SequenceEqual(bytes);
                Console.WriteLine($"hlp vs reference: {(same ? "byte-identical" : "DIFFERENT")}");
                Console.WriteLine(HlpCompare.Report(hlp, refHlp, a.Contains("--verbose") ? 40 : 8));
                if (!same) exit = 1;
            }
        }
        return exit;
    }

    /// <summary>
    /// map-data-reencode &lt;map_data.esf&gt;: which layout the file is in. With &lt;out&gt; [--bits 10|9]: writes it in the
    /// other layout (<see cref="MapDataLayout"/>). --list prints every array with its record path, --dump &lt;dir&gt; writes
    /// them raw (research: does anything else hold area indices?).
    /// </summary>
    static int Reencode(string[] a)
    {
        var files = a.Where((x, i) => !x.StartsWith("--") && (i == 0 || a[i - 1] is not ("--bits" or "--dump"))).ToList();
        if (files.Count == 0) { Console.Error.WriteLine("map-data-reencode <map_data.esf> [<out>] [--bits 10|9]"); return 2; }
        var bytes = File.ReadAllBytes(files[0]);
        if (a.Contains("--list") || a.Contains("--dump")) return ListArrays(bytes, Option(a, "--dump"));
        try
        {
            if (files.Count == 1)
            {
                var m = MapDataRegions.Read(EsfTree.Read(bytes));
                Console.WriteLine($"{m.Regions.Count} regions, {m.RegionBits}-bit layout (room for {MapDataRegions.MaxRegions(m.RegionBits)}), " +
                                  $"most separate pieces in one region: {m.Regions.Max(r => r.Areas.Count)}");
                if (m.ExtendedNote is { } note) Console.WriteLine(note);
                if (m.Problem is { } problem) { Console.Error.WriteLine(problem); return 1; }
                return 0;
            }
            var r = MapDataLayout.Convert(bytes, int.Parse(Option(a, "--bits") ?? "10"));
            File.WriteAllBytes(files[1], r.Bytes);
            Console.WriteLine($"{r.Regions} regions, {r.FromBits} -> {r.ToBits} bits: {r.Values:N0} area numbers ({r.Changed:N0} changed), " +
                              $"{r.LinkArrays} link arrays -> {files[1]}");
            Console.WriteLine("hlp_data.esf holds area numbers too: rebuild it from this file (hlp-spd), and never mix files of both layouts");
            return 0;
        }
        catch (InvalidDataException e) { Console.Error.WriteLine(e.Message); return 1; }
    }

    static int ListArrays(byte[] bytes, string? dumpDir)
    {
        var tree = EsfTree.Read(bytes);
        var arrays = new List<(string Path, EsfArray Array)>();
        void Walk(EsfRecord r, string path)
        {
            foreach (var c in r.Groups.SelectMany(g => g))
                if (c is EsfRecord sub) Walk(sub, path + "/" + sub.Name);
                else if (c is EsfArray arr) arrays.Add((path, arr));
        }
        Walk(tree.Root, tree.Root.Name);
        if (dumpDir is not null)
        {
            Directory.CreateDirectory(dumpDir);
            for (var i = 0; i < arrays.Count; i++)
                File.WriteAllBytes(Path.Combine(dumpDir, $"{i:D5}_{arrays[i].Path.Replace('/', '.')}_{arrays[i].Array.Type:x2}.bin"), arrays[i].Array.Data);
            return 0;
        }
        foreach (var grp in arrays.GroupBy(x => (x.Path, x.Array.Type)))
            Console.WriteLine($"{grp.Key.Path}  type 0x{grp.Key.Type:x2}  {grp.Count()} arrays, {grp.Sum(x => x.Array.Data.Length):N0} bytes; first: " +
                              string.Join(" ", grp.First().Array.Data.Length % 2 == 0 ? grp.First().Array.U16s().Take(12) : []));
        return 0;
    }
}

/// <summary>Field-level comparison of two hlp_data.esf files.</summary>
public static class HlpCompare
{
    public static string Report(HlpData mine, HlpData reference, int examples)
    {
        var sb = new System.Text.StringBuilder();
        int nodes = 0, areas = 0, areaSame = 0, centre = 0, a = 0, b = 0, trTotal = 0, trPq = 0, trCost = 0, trAll = 0, order = 0, mat = 0, matTotal = 0;
        var refAreas = reference.Nodes.SelectMany(n => n.Areas).ToDictionary(x => x.AreaId);
        var shown = 0;
        var costDiffs = new List<string>();
        var flagDiffs = new List<string>();
        if (mine.Nodes.Count == reference.Nodes.Count) nodes = 1;
        foreach (var ma in mine.Nodes.SelectMany(n => n.Areas))
        {
            if (!refAreas.TryGetValue(ma.AreaId, out var ra)) continue;
            areas++;
            centre += ma.CentreX == ra.CentreX && ma.CentreY == ra.CentreY ? 1 : 0;
            a += ma.A == ra.A ? 1 : 0;
            b += ma.B == ra.B ? 1 : 0;
            trTotal += ra.Transitions.Count;
            var mineByPq = ma.Transitions.GroupBy(t => (t.X, t.Y, t.OtherX, t.OtherY, t.TargetArea)).ToDictionary(g => g.Key, g => g.First());
            foreach (var t in ra.Transitions)
                if (mineByPq.TryGetValue((t.X, t.Y, t.OtherX, t.OtherY, t.TargetArea), out var m))
                {
                    trPq++;
                    if (m.Cost == t.Cost) trCost++;
                    else if (costDiffs.Count < examples * 3) costDiffs.Add($"  cost area {ma.AreaId} ({t.X},{t.Y})->({t.OtherX},{t.OtherY}) to {t.TargetArea}: mine {m.Cost} ref {t.Cost} f{(t.Flag1 ? 1 : 0)}{(t.Flag2 ? 1 : 0)}");
                    if (m.Flag2 != t.Flag2 && flagDiffs.Count < examples * 3) flagDiffs.Add($"  f2 area {ma.AreaId} ({t.X},{t.Y})->({t.OtherX},{t.OtherY}) to {t.TargetArea}: mine {m.Flag2} ref {t.Flag2} cost {t.Cost}");
                    if (m == t) trAll++;
                }
            var sameList = ma.Transitions.SequenceEqual(ra.Transitions);
            order += sameList ? 1 : 0;
            if (sameList)
            {
                matTotal += ra.Costs.Count;
                mat += ma.Costs.Zip(ra.Costs).Count(z => z.First == z.Second);
            }
            var whole = sameList && ma.Costs.SequenceEqual(ra.Costs) && ma.B == ra.B && ma.A == ra.A && ma.CentreX == ra.CentreX && ma.CentreY == ra.CentreY;
            areaSame += whole ? 1 : 0;
            if (!whole && shown < examples)
            {
                shown++;
                sb.AppendLine($"  area {ma.AreaId}: centre ({ma.CentreX},{ma.CentreY}) ref ({ra.CentreX},{ra.CentreY}) a {ma.A}/{ra.A} b {ma.B}/{ra.B}");
                foreach (var t in ra.Transitions) sb.AppendLine($"    ref  {Fmt(t)}{(ma.Transitions.Contains(t) ? "" : "  <<")}");
                foreach (var t in ma.Transitions) sb.AppendLine($"    mine {Fmt(t)}{(ra.Transitions.Contains(t) ? "" : "  <<")}");
                if (sameList && !ma.Costs.SequenceEqual(ra.Costs))
                    sb.AppendLine($"    matrix mine [{string.Join(",", ma.Costs)}] ref [{string.Join(",", ra.Costs)}]");
            }
        }
        foreach (var l in costDiffs.Concat(flagDiffs)) sb.AppendLine(l);
        sb.Insert(0, $"hlp fields: nodes {(nodes == 1 ? "same count" : "DIFFERENT count")}, areas {areas}/{refAreas.Count}, identical areas {areaSame}, centre {centre}, a {a}, b {b}, " +
                     $"transitions {trTotal}: same hexes+target {trPq}, +cost {trCost}, all fields {trAll}; same transition list {order}; matrix values {mat}/{matTotal}\n");
        return sb.ToString();
    }

    private static string Fmt(HlpData.HlpTransition t) =>
        $"({t.X},{t.Y})->({t.OtherX},{t.OtherY}) cost {t.Cost} to {t.TargetArea} idx {t.Index} f {(t.Flag1 ? 1 : 0)}{(t.Flag2 ? 1 : 0)}";
}
