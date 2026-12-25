using System.Security.Cryptography;
using System.Text;
using Atlas3K.Core.Editing;

namespace Atlas3K.Core.Audit;

/// <summary>A map.hex on disk, opened for checking and repairing. Saves go through a journal, so each can be undone.</summary>
public sealed class MapHexEditor
{
    private string _hash;

    public string Path { get; }
    public LogicMap Map { get; private set; }
    /// <summary>output\hex_edits\&lt;map&gt;, plus custom_&lt;hash&gt; for any file other than the kit's.</summary>
    public FileJournal Journal { get; }

    public static string KitPath(ProjectPaths paths) => System.IO.Path.Combine(paths.AkDesignCampaignMapDir, "map.hex");

    /// <summary>The findings marked as intended on this map.</summary>
    public MapCheckIntended Intended { get; }

    /// <summary>Checks the map: what is open, and what is marked as intended.</summary>
    public (IReadOnlyList<MapCheck.Finding> Open, IReadOnlyList<MapCheck.Finding> Intended) Check(LogicMap? map = null) =>
        Intended.Split(new MapCheck(map ?? Map).Check(), Map.W);

    /// <summary>What is new and what is solved since the file was last another one.</summary>
    public MapCheckHistory.Changes Compare((IReadOnlyList<MapCheck.Finding> Open, IReadOnlyList<MapCheck.Finding> Intended) found) =>
        new MapCheckHistory(Journal.Dir).Update(_hash, [.. found.Open, .. found.Intended], Map.W);

    /// <summary>The map after a repair, on a copy: nothing is written until <see cref="Save"/> gets it.</summary>
    /// <param name="codes">The rules to repair; null = every repair marked for it, except rules with intended places.</param>
    public (LogicMap Map, MapCheck.FixResult Result) TryRepair(IReadOnlyList<string>? codes)
    {
        var map = new LogicMap(Map.ToBytes());
        var check = new MapCheck(map) { Skip = Check().Intended.Select(f => f.Code).ToHashSet() };
        if (codes is null) return (map, check.FixAll());
        var results = codes.Select(check.Fix).ToList();
        return (map, new MapCheck.FixResult(results.SelectMany(r => r.Repairs).ToList(), results.SelectMany(r => r.Painted).Distinct().Order().ToList()));
    }

    public MapHexEditor(ProjectPaths paths, string? path = null)
    {
        Path = System.IO.Path.GetFullPath(path ?? KitPath(paths));
        var dir = FileJournal.EditDir(paths, "hex_edits");
        if (!Path.Equals(System.IO.Path.GetFullPath(KitPath(paths)), StringComparison.OrdinalIgnoreCase))
            dir = System.IO.Path.Combine(dir, "custom_" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(Path.ToLowerInvariant())))[..8].ToLowerInvariant());
        Journal = new FileJournal(dir);
        Intended = new MapCheckIntended(dir);
        (Map, _hash) = Read();
    }

    /// <summary>Reads the file again, dropping unsaved changes.</summary>
    public void Reload() => (Map, _hash) = Read();

    /// <summary>Writes the map (<paramref name="edited"/>: an edited copy that takes its place). Refuses when another program
    /// changed the file since it was read.</summary>
    public int Save(string label, LogicMap? edited = null)
    {
        if (FileJournal.Hash(File.ReadAllBytes(Path)) != _hash)
            throw new InvalidOperationException("map.hex was changed by another program since it was read. Check it again first.");
        var bytes = (edited ?? Map).ToBytes();
        var seq = Journal.Commit([(Path, p =>
        {
            var temp = p + ".tmp";          // CAIME never sees half a file
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, p, overwrite: true);
        })], label);
        _hash = FileJournal.Hash(bytes);
        if (edited is not null) Map = edited;
        return seq;
    }

    /// <summary>Takes back the last save and reads the file again.</summary>
    public FileJournal.HistoryEntry? Undo(bool force = false)
    {
        var undone = Journal.Undo(1, force);
        Reload();
        return undone.FirstOrDefault();
    }

    private (LogicMap, string) Read()
    {
        var bytes = File.ReadAllBytes(Path);
        return (new LogicMap(bytes), FileJournal.Hash(bytes));
    }
}
