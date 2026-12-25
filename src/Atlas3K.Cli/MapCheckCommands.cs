using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas3K.Core;
using Atlas3K.Core.Audit;

/// <summary>map-check: the logic map (map.hex) rules of <see cref="MapCheck"/>, and their repairs.</summary>
static class MapCheckCommands
{
    /// <summary>map-check [map.hex] [--limit n] [--json] [--fix all|CODE,.. [--dry-run]] [--undo [--force]]
    /// [--intended CODE[:c,r];.. | --not-intended CODE[:c,r];..]. Exit code 1 when an error is left.</summary>
    public static int Run(ProjectPaths paths, string[] a)
    {
        string? Option(string name) => Array.IndexOf(a, name) is var i and >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        string Value(string name) => Option(name) is { } v && !v.StartsWith("--", StringComparison.Ordinal) ? v : throw new ArgumentException($"{name} needs a value");
        var limit = int.TryParse(Option("--limit"), out var n) ? n : 10;
        var json = a.Contains("--json");
        try
        {
            var file = new MapHexEditor(paths, a.Length > 0 && !a[0].StartsWith("--", StringComparison.Ordinal) ? a[0] : null);
            LogicMap? map = null;          // the repaired copy of a dry run
            if (a.Contains("--undo"))
            {
                var undone = file.Undo(a.Contains("--force"));
                Console.Error.WriteLine(undone is null ? "nothing to undo" : $"undone: {undone.Label}");
            }
            else if (a.Contains("--fix")) map = Repair(file, Value("--fix"), a.Contains("--dry-run"));
            if (a.Contains("--intended")) Mark(file, Value("--intended"), true);
            if (a.Contains("--not-intended")) Mark(file, Value("--not-intended"), false);

            var (found, intended) = file.Check(map);
            var changes = map is null ? file.Compare((found, intended)) : MapCheckHistory.Changes.None;
            if (json) Console.WriteLine(Json(file, found, intended, limit).ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            else
            {
                Print(file, found, intended, limit);
                if (changes.Any) Console.WriteLine($"since the last version: {changes.NewCount} new{List(changes.New.Select(x => (x.Key, x.Value.Count)))}, {changes.SolvedCount} solved{List(changes.Solved.Select(x => (x.Key, x.Value)))}");
            }
            return found.Any(f => f.Level == MapCheck.Level.Error) ? 1 : 0;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
    }

    private static LogicMap? Repair(MapHexEditor file, string what, bool dryRun)
    {
        var codes = what.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(c => c.ToUpperInvariant()).ToList();
        var (map, result) = file.TryRepair(codes is ["ALL"] ? null : codes);
        if (result.Repairs.Count == 0) { Console.Error.WriteLine("nothing to repair"); return null; }
        var summary = string.Join(", ", result.Repairs.Select(r => $"{r.Code} x{r.Count}"));
        Console.Error.WriteLine($"repaired {summary}");
        if (result.Painted.Count > 0) Console.Error.WriteLine($"{result.Painted.Count} hexes changed between land, sea, coast or river: tiles-sync --from map.hex repaints tile_map.png there");
        if (dryRun) { Console.Error.WriteLine("dry run: not written (the list is the map after the repair)"); return map; }
        file.Save("map-check: " + summary, map);
        Console.Error.WriteLine($"written to {file.Path} (map-check --undo takes it back). Build pathfinding, map data, lookup and startpos again.");
        return null;
    }

    /// <summary>"D1:415,234;D1:414,235;A3": hexes of a rule, or every place a rule has now.</summary>
    private static void Mark(MapHexEditor file, string what, bool intended)
    {
        var width = file.Map.W;
        var (open, marked) = file.Check();
        foreach (var part in what.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var code = part.Split(':')[0].ToUpperInvariant();
            var finding = (intended ? open : marked).FirstOrDefault(f => f.Code == code && f.Count > 0)
                          ?? throw new ArgumentException($"{code} has nothing to {(intended ? "mark" : "unmark")}");
            var cells = finding.At.Select(x => x.Cell).ToList();
            if (part.Contains(':'))
            {
                var at = part.Split(':')[1].Split(',').Select(int.Parse).ToArray();
                cells = at.Length == 2 && cells.Contains(at[1] * width + at[0]) ? [at[1] * width + at[0]] : throw new ArgumentException($"{code} is not at [{part.Split(':')[1]}]");
            }
            file.Intended.Set(code, cells, width, intended);
        }
    }

    private static string List(IEnumerable<(string Code, int Count)> codes) =>
        string.Join(", ", codes.Select(c => $"{c.Code} x{c.Count}")) is { Length: > 0 } s ? $" ({s})" : "";

    private static void Print(MapHexEditor file, IReadOnlyList<MapCheck.Finding> found, IReadOnlyList<MapCheck.Finding> intended, int limit)
    {
        Console.WriteLine($"{file.Map.MapName}  {file.Map.W} x {file.Map.H} hexes  {file.Path}");
        foreach (var f in found.Where(f => f.Level != MapCheck.Level.Passed))
        {
            Console.WriteLine($"{f.Code,-4}{f.Level.ToString().ToLowerInvariant(),-8}{f.Count,8}  {f.Name}{(f.Detail.Length > 0 ? $" ({f.Detail})" : "")}");
            Console.WriteLine($"{"",22}{f.Effect} {f.HowTo}");
            foreach (var (cell, note) in f.At.Take(limit)) Console.WriteLine($"{"",22}[{cell % file.Map.W},{cell / file.Map.W}] {note}");
            if (f.At.Count > limit) Console.WriteLine($"{"",22}... {f.At.Count - limit} more (--limit)");
        }
        if (intended.Count > 0) Console.WriteLine("marked as intended: " + string.Join(", ", intended.Select(f => $"{f.Code} x{f.Count}")));
        Console.WriteLine(string.Join(", ", found.GroupBy(f => f.Level).OrderByDescending(g => g.Key).Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}")));
    }

    private static JsonObject Json(MapHexEditor file, IReadOnlyList<MapCheck.Finding> found, IReadOnlyList<MapCheck.Finding> intended, int limit) => new()
    {
        ["map"] = file.Map.MapName, ["file"] = file.Path, ["hexes"] = new JsonArray(file.Map.W, file.Map.H),
        ["errors"] = found.Count(f => f.Level == MapCheck.Level.Error), ["warnings"] = found.Count(f => f.Level == MapCheck.Level.Warning),
        ["intended"] = new JsonObject(intended.Select(f => KeyValuePair.Create(f.Code, (JsonNode?)f.Count))),
        ["findings"] = new JsonArray(found.Where(f => f.Count > 0).Select(f => (JsonNode)new JsonObject
        {
            ["code"] = f.Code, ["level"] = f.Level.ToString().ToLowerInvariant(), ["count"] = f.Count, ["name"] = f.Name, ["detail"] = f.Detail,
            ["effect"] = f.Effect, ["how_to"] = f.HowTo, ["can_fix"] = f.CanFix, ["in_fix_all"] = f.InFixAll,
            ["hexes"] = new JsonArray(f.At.Take(limit).Select(x => (JsonNode)new JsonArray(x.Cell % file.Map.W, x.Cell / file.Map.W, x.Note)).ToArray()),
        }).ToArray()),
    };
}
