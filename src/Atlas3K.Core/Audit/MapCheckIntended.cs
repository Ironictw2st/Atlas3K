using System.Text.Json;

namespace Atlas3K.Core.Audit;

/// <summary>
/// The findings the map maker marked as intended (a road closed on purpose, a town without trade): they are taken out of the
/// list, and "repair all" leaves their rules alone. Kept per map next to its undo journal. A mark is one hex of one rule
/// ("D1:415,234"), or a whole rule for the ones without places ("A3"), so a new mistake of the same kind still shows.
/// </summary>
public sealed class MapCheckIntended
{
    private readonly string _path;
    private readonly HashSet<string> _marks;

    public MapCheckIntended(string dir)
    {
        _path = Path.Combine(dir, "intended.json");
        _marks = File.Exists(_path) ? new(JsonSerializer.Deserialize<string[]>(File.ReadAllText(_path)) ?? [], StringComparer.Ordinal) : [];
    }

    public int Count => _marks.Count;

    /// <summary>Marks (or unmarks) the given hexes of a rule; no hexes = the whole rule, for a finding without places.</summary>
    public void Set(string code, IEnumerable<int> cells, int width, bool intended)
    {
        var keys = cells.Select(i => Key(code, i, width)).DefaultIfEmpty(code).ToList();
        if (intended) _marks.UnionWith(keys); else _marks.ExceptWith(keys);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, JsonSerializer.Serialize(_marks.Order(StringComparer.Ordinal), new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Takes the marked places out of the findings, and returns them as findings of their own.</summary>
    public (IReadOnlyList<MapCheck.Finding> Open, IReadOnlyList<MapCheck.Finding> Intended) Split(IReadOnlyList<MapCheck.Finding> found, int width)
    {
        if (_marks.Count == 0) return (found, []);
        var open = new List<MapCheck.Finding>();
        var intended = new List<MapCheck.Finding>();
        foreach (var f in found)
        {
            var marked = f.At.Where(a => _marks.Contains(Key(f.Code, a.Cell, width))).ToList();
            var whole = f.Count > 0 && f.At.Count == 0 && _marks.Contains(f.Code);
            if (marked.Count == 0 && !whole) { open.Add(f); continue; }
            intended.Add(f with { Count = whole ? f.Count : marked.Count, At = marked, CanFix = false, InFixAll = false });
            var left = whole ? [] : f.At.Except(marked).ToList();
            open.Add(f with { Count = left.Count, At = left, Level = left.Count > 0 ? f.Level : MapCheck.Level.Passed, CanFix = f.CanFix && left.Count > 0, InFixAll = false });
        }
        return (open, intended);
    }

    private static string Key(string code, int cell, int width) => $"{code}:{cell % width},{cell / width}";
}
