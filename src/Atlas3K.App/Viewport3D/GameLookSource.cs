using System.Collections.Concurrent;
using System.Numerics;
using Atlas3K.Formats.Environment;
using Atlas3K.Formats.Packs;

namespace Atlas3K.App.Viewport3D;

/// <summary>
/// Where the viewport's game look comes from: the map's environment_collection.xml (else 3k_main_map's, which the
/// DLC maps point at too), its global lighting group for the season and the climate spheres around the camera,
/// interpolated to the time of day. Groups are read once from the asset source (packs, linked packs, loose roots).
/// </summary>
public sealed class GameLookSource(AssetSource source, string mapName)
{
    private readonly ConcurrentDictionary<string, EnvironmentGroup?> _groups = new(StringComparer.OrdinalIgnoreCase);
    private EnvironmentCollection? _collection;
    private bool _collectionRead;

    public string? Error { get; private set; }
    /// <summary>The collection file used ("terrain/campaigns/…/environment_collection.xml").</summary>
    public string? CollectionPath { get; private set; }

    private EnvironmentCollection? Collection()
    {
        if (_collectionRead) return _collection;
        _collectionRead = true;
        foreach (var map in new[] { mapName, "3k_main_map" })
        {
            var path = $"terrain/campaigns/{map}/environment_collection.xml";
            try
            {
                if (source.TryRead(path) is { } bytes)
                {
                    _collection = EnvironmentCollection.Parse(bytes);
                    CollectionPath = path;
                    return _collection;
                }
            }
            catch (Exception e) { Error = $"{path}: {e.Message}"; }
        }
        Error ??= "no environment_collection.xml in the packs";
        return null;
    }

    private EnvironmentGroup? Group(string path) => _groups.GetOrAdd(path.Replace('\\', '/'), p =>
    {
        try { return source.TryRead(p) is { } b ? EnvironmentGroup.Parse(b) : null; }
        catch (Exception e) { Error = $"{p}: {e.Message}"; return null; }
    });

    /// <summary>The environment at a point: the season's global group, overridden by the climate spheres around
    /// <paramref name="at"/> (their weights, inner→outer radius), at <paramref name="timeOfDay"/> hours.</summary>
    public EnvironmentKey? At(Vector3 at, string season, float timeOfDay)
    {
        if (Collection() is not { } c) return null;
        var global = Group(EnvironmentCollection.ForSeason(c.GlobalLighting, season))?.At(timeOfDay)
                     ?? Group(c.GlobalLighting)?.At(timeOfDay);
        if (global is null) return null;
        var key = global;
        foreach (var s in c.Spheres)
        {
            var w = s.Weight(at);
            if (w <= 0) continue;
            var g = Group(EnvironmentCollection.ForSeason(s.Lighting, season)) ?? Group(s.Lighting);
            if (g is null) continue;
            key = EnvironmentGroup.Lerp(key, g.At(timeOfDay), w, timeOfDay);
        }
        return key;
    }
}
