using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Atlas3K.Core.Operations;
using Atlas3K.Formats.Maps;
using Atlas3K.Formats.Terry;
using Atlas3K.Formats.Trees;

namespace Atlas3K.Core.Editing;

/// <summary>
/// The terrain painter's work in progress, so edits survive closing the window without an AK export and a BOB rebuild.
/// One .a3kpaint file (a zip): session.json (map, sizes, world size, pending expansion, tree edit log) plus the raw
/// rasters (land height, sea height, blend group, blend extra) and the compiled tree list. Saves are atomic, and the
/// previous save is kept as &lt;file&gt;.bak.
/// </summary>
public static class PainterSession
{
    public const string Extension = ".a3kpaint";
    public const int Format = 1;

    public sealed record Pending(int Left, int Top, int Right, int Bottom, double ShiftX, double ShiftZ, float NewWorldWidth, float NewWorldHeight);

    public sealed record Header(int Format, string MapName, DateTime Saved, int Width, int Height, int SeaWidth, int SeaHeight,
                                float WorldWidth, float WorldHeight, Pending Pending, float[][] TreeLog, bool HasTrees);

    public sealed record Loaded(Header Header, TerrainData Terrain, CampaignTreeList? Trees);

    /// <summary>output\painter\&lt;map&gt;\&lt;map&gt;.a3kpaint (with a kit-root hash when the kit isn't the default one).</summary>
    public static string DefaultPath(ProjectPaths paths) =>
        Path.Combine(FileJournal.EditDir(paths, "painter"), paths.MapName + Extension);

    public static string BackupPath(string path) => path + ".bak";

    public static void Save(string path, string mapName, TerrainData terrain, CampaignTreeList? trees, TreeEditLog log, PendingExpansion pending)
    {
        var header = new Header(Format, mapName, DateTime.Now, terrain.Width, terrain.HeightPx, terrain.SeaHeight.Width, terrain.SeaHeight.Height,
            terrain.Coords.WorldWidth, terrain.Coords.WorldHeight,
            new Pending(pending.Padding.Left, pending.Padding.Top, pending.Padding.Right, pending.Padding.Bottom,
                        pending.ShiftX, pending.ShiftZ, pending.NewWorldWidth, pending.NewWorldHeight),
            log.Points.Select(p => new[] { p.X, p.Z }).ToArray(), trees != null);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            Entry(zip, "session.json", s => JsonSerializer.Serialize(s, header, new JsonSerializerOptions { WriteIndented = true }));
            Entry(zip, "height.u16", s => s.Write(MemoryMarshal.AsBytes(terrain.Height.Data.AsSpan())));
            Entry(zip, "sea_height.u16", s => s.Write(MemoryMarshal.AsBytes(terrain.SeaHeight.Data.AsSpan())));
            Entry(zip, "blend_group.u8", s => s.Write(terrain.BlendGroup.Data));
            Entry(zip, "blend_extra.u8", s => s.Write(terrain.BlendExtra.Data));
            if (trees != null) Entry(zip, "trees.campaign_tree_list", s => s.Write(trees.ToBytes()));
        }
        // swap in atomically; the previous save becomes the .bak
        if (File.Exists(path)) File.Replace(tmp, path, BackupPath(path), ignoreMetadataErrors: true);
        else File.Move(tmp, path);
    }

    public static Header ReadHeader(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return ReadHeader(zip, path);
    }

    public static Loaded Load(string path, TextureArrays textureArrays)
    {
        using var zip = ZipFile.OpenRead(path);
        var h = ReadHeader(zip, path);
        var height = new Raster<ushort>(h.Width, h.Height, ReadArray<ushort>(zip, "height.u16", h.Width * h.Height));
        var sea = new Raster<ushort>(h.SeaWidth, h.SeaHeight, ReadArray<ushort>(zip, "sea_height.u16", h.SeaWidth * h.SeaHeight));
        var group = new Raster<byte>(h.Width, h.Height, ReadArray<byte>(zip, "blend_group.u8", h.Width * h.Height));
        var extra = new Raster<byte>(h.Width, h.Height, ReadArray<byte>(zip, "blend_extra.u8", h.Width * h.Height));
        var trees = h.HasTrees ? CampaignTreeList.Read(ReadBytes(zip, "trees.campaign_tree_list")) : null;
        var terrain = new TerrainData(height, sea, group, extra, textureArrays, new WorldCoords(h.WorldWidth, h.WorldHeight));
        return new Loaded(h, terrain, trees);
    }

    /// <summary>Puts a loaded session's tree log and pending expansion into the editor's own objects.</summary>
    public static void Restore(Header header, TreeEditLog log, PendingExpansion pending)
    {
        log.Clear();
        foreach (var p in header.TreeLog) log.Add(p[0], p[1]);
        var pd = header.Pending;
        pending.Restore(new HexPadding(pd.Left, pd.Top, pd.Right, pd.Bottom), pd.ShiftX, pd.ShiftZ, pd.NewWorldWidth, pd.NewWorldHeight);
    }

    /// <summary>
    /// Land height, sea height and blend groups from an Assembly Kit terrain folder, such as one written by
    /// <see cref="Exporters.AkExporter"/> (the kit itself or a test export folder): the .terry's LowFrequencyHeight,
    /// LowFrequencyHeightSea and BlendCampaign TIFs. The blend TIF's palette indices are the texture groups.
    /// </summary>
    public static (Raster<ushort> Height, Raster<ushort> Sea, Raster<byte> BlendGroup) ReadAkTerrain(string akDir, string mapName)
    {
        var terry = Path.Combine(akDir, mapName + ".terry");
        if (!File.Exists(terry)) throw new FileNotFoundException($"No {mapName}.terry in {akDir}.", terry);
        var project = TerryProject.Load(terry);
        string Tif(string type) => project.Find(type) is { } map ? project.LayerTifPath(map)
            : throw new InvalidDataException($"No {type} map in {terry}.");
        var height = TiffMap.ReadGray16(Tif("LowFrequencyHeight"));
        var sea = TiffMap.ReadGray16(Tif("LowFrequencyHeightSea"));
        var (group, _) = TiffMap.ReadPalette8(Tif("BlendCampaign"));
        return (height, sea, group);
    }

    private static Header ReadHeader(ZipArchive zip, string path)
    {
        using var s = (zip.GetEntry("session.json") ?? throw new InvalidDataException($"{path} is not a painter session (no session.json).")).Open();
        var h = JsonSerializer.Deserialize<Header>(s) ?? throw new InvalidDataException($"{path}: empty session.json.");
        if (h.Format > Format) throw new InvalidDataException($"{path} was saved by a newer Atlas3K (session format {h.Format}).");
        return h;
    }

    private static void Entry(ZipArchive zip, string name, Action<Stream> write)
    {
        using var s = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        write(s);
    }

    private static byte[] ReadBytes(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"Painter session has no {name}.");
        using var s = entry.Open();
        var bytes = new byte[entry.Length];
        s.ReadExactly(bytes);
        return bytes;
    }

    private static T[] ReadArray<T>(ZipArchive zip, string name, int count) where T : unmanaged
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"Painter session has no {name}.");
        if (entry.Length != (long)count * Marshal.SizeOf<T>())
            throw new InvalidDataException($"Painter session {name} is {entry.Length:N0} bytes, expected {(long)count * Marshal.SizeOf<T>():N0}.");
        var data = new T[count];
        using var s = entry.Open();
        s.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));
        return data;
    }
}
