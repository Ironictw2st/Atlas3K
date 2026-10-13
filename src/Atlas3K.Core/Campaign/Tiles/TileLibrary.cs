using Atlas3K.Core.Assets;
using Atlas3K.Core.Campaign.TileMapCheck;
using Atlas3K.Formats.Maps;

namespace Atlas3K.Core.Campaign.Tiles;

/// <summary>
/// The campaign tile library as the tile browser shows it: the game's tile database plus the kit's own entries
/// (working_data/terrain/tiles/campaign/_tile_database/tiles/*.bin: decompiled copies, new tiles, BOB builds), and the
/// assets from the game packs with the kit's working_data in front (so kit-built tiles show their new files).
/// </summary>
public sealed class TileLibrary
{
    public required CampaignTileDatabase Database { get; init; }
    public required ModelLibrary Models { get; init; }
    public required string KitRoot { get; init; }
    /// <summary>Database files that came from the kit (file names), overriding or adding to the game's.</summary>
    public IReadOnlySet<string> KitEntries { get; init; } = new HashSet<string>();

    public string KitDatabaseDir => Path.Combine(KitRoot, "working_data", "terrain", "tiles", "campaign", "_tile_database", "tiles");

    /// <summary>The kit's Terry project for a tile folder, if it has one.</summary>
    public string? ProjectFor(string folder)
    {
        var f = TileContent.NormaliseFolder(folder)[TileContent.Root.Length..];
        var parts = f.Split('/');
        if (parts.Length != 2) return null;
        var terry = Path.Combine(KitRoot, TileDecompiler.RawRoot, parts[0], parts[1], parts[1] + ".terry");
        return File.Exists(terry) ? terry : null;
    }

    public static TileLibrary Load(ProjectPaths paths, IEnumerable<string>? modPacks = null)
    {
        var kit = paths.AssemblyKitRoot;
        var kitWorking = Path.Combine(kit, "working_data");
        var models = ModelLibrary.ForGame(paths, Directory.Exists(kitWorking) ? [kitWorking] : null, modPacks);
        var game = TileMapValidator.LoadDatabase(paths);
        var kitDir = Path.Combine(kitWorking, "terrain", "tiles", "campaign", "_tile_database", "tiles");
        var kitFiles = Directory.Exists(kitDir) ? Directory.GetFiles(kitDir, "*.bin") : [];
        if (kitFiles.Length == 0)
            return new TileLibrary { Database = game, Models = models, KitRoot = kit };

        // Re-read the game's tiles as bytes so the kit's can override them by file name.
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var gameDir = TileMapValidator.DefaultDatabaseDir(paths);
        byte[]? settings = null;
        if (File.Exists(Path.Combine(gameDir, "_settings.bin")))
        {
            settings = File.ReadAllBytes(Path.Combine(gameDir, "_settings.bin"));
            foreach (var f in Directory.GetFiles(Path.Combine(gameDir, "tiles"), "*.bin")) files[Path.GetFileName(f)] = File.ReadAllBytes(f);
        }
        else
        {
            settings = models.Source.TryRead(CampaignTileDatabase.PackFolder + "_settings.bin");
            foreach (var t in game.Tiles)
                if (models.Source.TryRead(CampaignTileDatabase.PackFolder + "tiles/" + t.File) is { } b) files[t.File] = b;
        }
        var kitSettings = Path.Combine(kitWorking, "terrain", "tiles", "campaign", "_tile_database", "_settings.bin");
        if (File.Exists(kitSettings)) settings = File.ReadAllBytes(kitSettings);
        var kitNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in kitFiles)
        {
            files[Path.GetFileName(f)] = File.ReadAllBytes(f);
            kitNames.Add(Path.GetFileName(f));
        }
        var db = CampaignTileDatabase.Load(settings ?? throw new FileNotFoundException("campaign _settings.bin"), files.Select(kv => (kv.Key, kv.Value)));
        return new TileLibrary { Database = db, Models = models, KitRoot = kit, KitEntries = kitNames };
    }
}
