using System.Text.Json;

namespace Atlas3K.Core.Audit;

/// <summary>
/// Remembers what the check found, so the next check of a changed map.hex can say what is new and what is solved. Two states
/// are kept (last_check.json next to the undo journal): the file as it is, and as it was before. Checking the same file
/// again therefore keeps showing the same comparison.
/// </summary>
public sealed class MapCheckHistory(string dir)
{
    /// <param name="New">Per rule, the hexes that were not there before.</param>
    /// <param name="Solved">Per rule, how many places are gone.</param>
    public sealed record Changes(IReadOnlyDictionary<string, HashSet<int>> New, IReadOnlyDictionary<string, int> Solved)
    {
        public static readonly Changes None = new(new Dictionary<string, HashSet<int>>(), new Dictionary<string, int>());
        public int NewCount => New.Values.Sum(s => s.Count);
        public int SolvedCount => Solved.Values.Sum();
        public bool Any => NewCount + SolvedCount > 0;
    }

    private sealed record State(string Hash, int Width, Dictionary<string, int[]> Places);
    private sealed record Saved(State? Before, State Now);

    private string FilePath => Path.Combine(dir, "last_check.json");

    /// <summary>Compares with the state before the file last changed, and remembers this one.</summary>
    /// <param name="hash">The checked file's content hash.</param>
    public Changes Update(string hash, IReadOnlyList<MapCheck.Finding> found, int width)
    {
        Saved? saved = null;
        try { if (File.Exists(FilePath)) saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(FilePath)); }
        catch (JsonException) { }          // unreadable: start again
        var now = new State(hash, width, found.Where(f => f.At.Count > 0).GroupBy(f => f.Code).ToDictionary(g => g.Key, g => g.SelectMany(f => f.At).Select(a => a.Cell).Distinct().ToArray()));
        var before = saved?.Now.Hash == hash ? saved.Before : saved?.Now;
        if (saved?.Now.Hash != hash)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(new Saved(before, now)));
        }
        if (before is null || before.Width != width) return Changes.None;      // a padded map: every hex has another number

        var fresh = new Dictionary<string, HashSet<int>>();
        var solved = new Dictionary<string, int>();
        foreach (var code in now.Places.Keys.Union(before.Places.Keys))
        {
            var (a, b) = (before.Places.GetValueOrDefault(code, []), now.Places.GetValueOrDefault(code, []));
            if (b.Except(a).ToHashSet() is { Count: > 0 } added) fresh[code] = added;
            if (a.Except(b).Count() is > 0 and var gone) solved[code] = gone;
        }
        return new Changes(fresh, solved);
    }
}
