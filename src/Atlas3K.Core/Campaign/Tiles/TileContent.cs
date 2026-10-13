using System.Numerics;
using Atlas3K.Formats.Dds;
using Atlas3K.Formats.Maps;
using Atlas3K.Formats.Models;
using Atlas3K.Formats.Packs;
using Atlas3K.Formats.Props;
using Atlas3K.Formats.Terry;

namespace Atlas3K.Core.Campaign.Tiles;

/// <summary>A prop of a tile's bmd_data.bin in tile space (128 units per cell; bmd units are 32 per cell).</summary>
public sealed record TileProp(string Path, Matrix4x4 Local, string HeightMode, string Seasons, float Scale);

/// <summary>A file of the tile folder and its size (0 = missing).</summary>
public sealed record TileFile(string Name, int Bytes);

/// <summary>
/// Everything one compiled campaign tile folder (terrain/tiles/campaign/&lt;set&gt;/&lt;tile&gt;/) holds, read from
/// the game packs / linked packs / loose roots, in TILE SPACE: x (a) east 0..W·128, z (b) north 0..H·128, y up, the
/// frame warscape's get_tile_transform maps onto the map (see Viewport3DControl.TileMatrix).
/// <para>
/// Frames (checked against the data, docs/campaign_tile_frames): mesh / river meshes span z 0..H; custom meshes span
/// z −H..0 (b = z + H); bmd props are 32 units per cell with b = z; hf_height_map values are tile-space heights over
/// the tile's own ground (row 0 = the south edge, like blend0.dds).
/// </para>
/// </summary>
public sealed class TileContent
{
    public const string Root = "terrain/tiles/campaign/";
    public const float CellUnits = 128f;

    /// <summary>The files a compiled campaign tile folder can hold.</summary>
    public static readonly string[] KnownFiles =
    [
        "mesh.rigid_model_v2", "outfield_mesh.rigid_model_v2", "shadow_mesh.rigid_model_v2",
        "custom_mesh.wsmodel", "custom_mesh.rigid_model_v2",
        "river_mesh.wsmodel", "river_mesh.wsmodel.rigid_model_v2",
        "outfield_river_mesh.wsmodel", "outfield_river_mesh.wsmodel.rigid_model_v2",
        "hf_height_map.compressed_map", "hf_height_map.data", "blend0.dds", "blend1.dds", "normal.dds", "bmd_data.bin",
    ];

    public required string Folder { get; init; }
    public CampaignTile? Tile { get; init; }
    public TileVariation? Variation { get; init; }
    /// <summary>Size in cells (unturned).</summary>
    public int Width { get; init; } = 1;
    public int Height { get; init; } = 1;
    public IReadOnlyList<TileFile> Files { get; init; } = [];

    /// <summary>hf map as tile-space heights, row 0 = south; null when the tile has none (or it is all zero).</summary>
    public float[]? Hf { get; init; }
    public int HfWidth { get; init; }
    public int HfHeight { get; init; }

    public DdsTexture.Image? Blend0 { get; init; }
    public DdsTexture.Image? Normal { get; init; }
    /// <summary>The texture set's ground group per blend0 channel (R, G, B, A, ...); "climate" = the global ground.</summary>
    public IReadOnlyList<string> Layers { get; init; } = [];

    public IReadOnlyList<TileProp> Props { get; init; } = [];
    public int Vfx { get; init; }
    public int Lights { get; init; }
    public string? CustomMesh { get; init; }
    /// <summary>The land mesh (material 96) LOD 0: positions xyz in tile space, triangle indices.</summary>
    public (float[] Positions, int[] Indices)? LandMesh { get; init; }
    public (float[] Positions, int[] Indices)? RiverMesh { get; init; }
    public IReadOnlyList<string> Problems { get; init; } = [];

    public float SizeX => Width * CellUnits;
    public float SizeZ => Height * CellUnits;

    /// <summary>Normalises "terrain\tiles\campaign\set\tile\" or "set/tile" to "terrain/tiles/campaign/set/tile".</summary>
    public static string NormaliseFolder(string folder)
    {
        var f = folder.Replace('\\', '/').Trim().Trim('/');
        if (!f.StartsWith(Root, StringComparison.OrdinalIgnoreCase)) f = Root + f;
        return f;
    }

    /// <summary>The tile and variation whose model folder is <paramref name="folder"/>.</summary>
    public static (CampaignTile? Tile, TileVariation? Variation) Find(CampaignTileDatabase db, string folder)
    {
        var key = NormaliseFolder(folder).ToLowerInvariant();
        foreach (var t in db.Tiles)
            foreach (var v in t.Variations)
                if (NormaliseFolder(v.Location).ToLowerInvariant() == key) return (t, v);
        return (null, null);
    }

    /// <summary>Tile-space ground height at (x, z): the hf map, bilinear; 0 without one.</summary>
    public float GroundY(float x, float z)
    {
        if (Hf is null) return 0;
        var fx = Math.Clamp(x / SizeX, 0, 1) * (HfWidth - 1);
        var fy = Math.Clamp(z / SizeZ, 0, 1) * (HfHeight - 1);
        int x0 = (int)fx, y0 = (int)fy, x1 = Math.Min(x0 + 1, HfWidth - 1), y1 = Math.Min(y0 + 1, HfHeight - 1);
        float tx = fx - x0, ty = fy - y0;
        float H(int c, int r) => Hf[r * HfWidth + c];
        var top = H(x0, y0) + (H(x1, y0) - H(x0, y0)) * tx;
        var bot = H(x0, y1) + (H(x1, y1) - H(x0, y1)) * tx;
        return top + (bot - top) * ty;
    }

    /// <summary>Reads the tile folder. <paramref name="db"/> supplies size, mask and texture set (optional).</summary>
    public static TileContent Load(AssetSource source, string folder, CampaignTileDatabase? db = null, int textureSize = 512)
    {
        var f = NormaliseFolder(folder);
        var (tile, variation) = db is null ? (null, null) : Find(db, f);
        var problems = new List<string>();
        byte[]? Read(string name)
        {
            try { return source.TryRead(f + "/" + name); }
            catch (Exception e) { problems.Add($"{name}: {e.Message}"); return null; }
        }
        var files = KnownFiles.Select(n => new TileFile(n, Read(n)?.Length ?? 0)).ToList();

        var land = ReadMesh(Read("mesh.rigid_model_v2"), "mesh.rigid_model_v2", problems);
        int w = tile?.Width ?? 0, h = tile?.Height ?? 0;
        if ((w <= 0 || h <= 0) && land is var (lp, _) && lp.Length >= 3)
        {
            float maxX = 0, maxZ = 0;
            for (var i = 0; i < lp.Length; i += 3) { maxX = Math.Max(maxX, lp[i]); maxZ = Math.Max(maxZ, lp[i + 2]); }
            w = Math.Max(1, (int)MathF.Round(maxX / CellUnits));
            h = Math.Max(1, (int)MathF.Round(maxZ / CellUnits));
        }
        w = Math.Max(1, w);
        h = Math.Max(1, h);

        float[]? hf = null;
        int hw = 0, hh = 0;
        if (Read("hf_height_map.compressed_map") is { } hb)
        {
            try
            {
                var m = CompressedMap.Decode(hb);
                float lo = m.Header[1], hi = m.Header[4];
                if (lo != 0 || hi != 0)
                {
                    (hw, hh) = (m.Raster.Width, m.Raster.Height);
                    hf = new float[hw * hh];
                    for (var i = 0; i < hf.Length; i++) hf[i] = m.Raster.Data[i] / 65535f * (hi - lo) + lo;
                }
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException)
            {
                problems.Add($"hf_height_map.compressed_map: {e.Message}");
            }
        }
        else if (files.Any(x => x.Name == "hf_height_map.data" && x.Bytes > 0))
            problems.Add("hf_height_map.data (CHMF) is not read yet: ground shown flat");

        DdsTexture.Image? Dds(string name)
        {
            try { return Read(name) is { } b ? DdsTexture.DecodeMip(b, textureSize) : null; }
            catch (Exception e) { problems.Add($"{name}: {e.Message}"); return null; }
        }

        var props = new List<TileProp>();
        int vfx = 0, lights = 0;
        if (Read("bmd_data.bin") is { } bmd)
        {
            try
            {
                var body = GlobalProps.ReadBody(bmd);
                for (var k = 0; k < body.Props.Count; k++)
                {
                    var p = body.Props[k];
                    var tr = p.Transform;
                    // The stored 3x3 columns are exact (the Euler form rounds); column i = row i of a row-vector matrix.
                    var local = (k < body.PropMatrices.Count && body.PropMatrices[k] is { Length: >= 9 } c
                        ? new Matrix4x4(c[0], c[1], c[2], 0, c[3], c[4], c[5], 0, c[6], c[7], c[8], 0, tr.X, tr.Y, tr.Z, 1)
                        : Matrix(new TerryTransform([tr.X, tr.Y, tr.Z], [tr.RotX, tr.RotY, tr.RotZ], [tr.ScaleX, tr.ScaleY, tr.ScaleZ])))
                                * Matrix4x4.CreateScale(4);
                    props.Add(new TileProp(p.Path.Replace('\\', '/'), local, p.HeightMode, p.Seasons,
                        (float)Math.Max(tr.ScaleX, Math.Max(tr.ScaleY, tr.ScaleZ)) * 4));
                }
                vfx = body.Vfx.Count;
                lights = body.PointLights.Count;
            }
            catch (Exception e) { problems.Add($"bmd_data.bin: {e.Message}"); }
        }

        var custom = files.Any(x => x.Name == "custom_mesh.wsmodel" && x.Bytes > 0) ? f + "/custom_mesh.wsmodel"
            : files.Any(x => x.Name == "custom_mesh.rigid_model_v2" && x.Bytes > 0) ? f + "/custom_mesh.rigid_model_v2" : null;
        var riverBytes = Read("river_mesh.wsmodel.rigid_model_v2");
        var river = riverBytes is { Length: > 200 } ? ReadMesh(riverBytes, "river_mesh", problems) : null;

        return new TileContent
        {
            Folder = f, Tile = tile, Variation = variation, Width = w, Height = h, Files = files,
            Hf = hf, HfWidth = hw, HfHeight = hh, Blend0 = Dds("blend0.dds"), Normal = Dds("normal.dds"),
            Layers = variation?.TextureLayers ?? [], Props = props, Vfx = vfx, Lights = lights, CustomMesh = custom,
            LandMesh = land, RiverMesh = river, Problems = problems,
        };
    }

    private static (float[] Positions, int[] Indices)? ReadMesh(byte[]? bytes, string name, List<string> problems)
    {
        if (bytes is not { Length: > 140 }) return null;
        try
        {
            var lod = RigidModel.Read(bytes).Lods.FirstOrDefault();
            if (lod is null || lod.Meshes.Count == 0) return null;
            var pos = new List<float>();
            var idx = new List<int>();
            foreach (var m in lod.Meshes)
            {
                var b0 = pos.Count / 3;
                pos.AddRange(m.Positions);
                foreach (var i in m.Indices) idx.Add(b0 + i);
            }
            return pos.Count == 0 ? null : ([.. pos], [.. idx]);
        }
        catch (Exception e) { problems.Add($"{name}: {e.Message}"); return null; }
    }

    /// <summary>Row-vector matrix of a Terry transform (R·S then translation).</summary>
    public static Matrix4x4 Matrix(TerryTransform t)
    {
        var m = t.Matrix();
        return new Matrix4x4(
            (float)m[0], (float)m[3], (float)m[6], 0,
            (float)m[1], (float)m[4], (float)m[7], 0,
            (float)m[2], (float)m[5], (float)m[8], 0,
            (float)t.Position[0], (float)t.Position[1], (float)t.Position[2], 1);
    }

    private static readonly string[] SeasonSuffixes = ["_spring", "_summer", "_harvest", "_autumn", "_winter"];

    /// <summary>False for a season-variant model (…_winter) of another season than <paramref name="season"/>
    /// ("summer", "winter"...; empty = summer).</summary>
    public static bool InSeason(string path, string season)
    {
        var want = "_" + (season.Length == 0 ? "summer" : season.Replace("season_", ""));
        var stem = Path.GetFileNameWithoutExtension(path);
        var suffix = SeasonSuffixes.FirstOrDefault(s => stem.EndsWith(s, StringComparison.OrdinalIgnoreCase));
        return suffix is null || suffix.Equals(want, StringComparison.OrdinalIgnoreCase);
    }
}
