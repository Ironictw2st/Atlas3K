using System.Buffers.Binary;
using System.Text;

namespace Atlas3K.Formats.Maps;

/// <summary>
/// A campaign tile database file (terrain\tiles\campaign\_tile_database\tiles\&lt;set&gt;_&lt;name&gt;.bin, FASTBIN0
/// TILE_DATABASE_TILE) with every field, so it can be written back byte for byte (research/tiles/TILEDB_FORMAT.md;
/// vanilla: TILE v6 / VARIATION v9 on 540 files, v5 / v8 on 4). Bools are kept as their raw byte (the "scalable"
/// byte holds uninitialised memory in 178 vanilla files), pre-v7 colours as their raw floats.
/// <see cref="CampaignTileDatabase"/> is the lighter reader tile matching uses.
/// </summary>
public sealed class CampaignTileRecord
{
    public ushort Version { get; set; } = 6;
    public string Name { get; set; } = "";
    public string TileSet { get; set; } = "";
    /// <summary>'0'/'1' per sub-tile, row-major, row 0 = north; empty = all valid.</summary>
    public string Mask { get; set; } = "";
    public string Nogo { get; set; } = "";
    public int Width { get; set; } = 1;
    public int Height { get; set; } = 1;
    public float[] Colour { get; set; } = [0, 0, 0];
    public byte RequiresInfieldLodding { get; set; }
    public byte RandomRotatable { get; set; } = 1;
    public string CustomAlphaBlendTexture { get; set; } = "";
    public byte Scalable { get; set; }
    public byte Encampable { get; set; }
    public string CustomBlendTile { get; set; } = "";
    public List<Variation> Variations { get; } = [];
    public List<LinkTarget> LinkTargets { get; } = [];
    public List<Link> Links { get; } = [];
    public byte Barbarian { get; set; }
    public byte UseAltLf { get; set; }

    public sealed class Variation
    {
        public ushort Version { get; set; } = 9;
        public ushort TextureSetVersion { get; set; } = 2;
        public string FactionKey { get; set; } = "";
        /// <summary>red0, green0, blue0, alpha0, red1, green1, blue1, alpha1: blend0/blend1 channel groups.</summary>
        public string[] TextureSet { get; set; } = ["climate", "", "", "", "", "", "", ""];
        /// <summary>The model folder, "terrain\tiles\campaign\&lt;set&gt;\&lt;tile&gt;\".</summary>
        public string Location { get; set; } = "";
        public string Name { get; set; } = "";
        public float MinHeight { get; set; }
        public float Scale { get; set; } = 150;
        public float NormalStrength { get; set; } = 2;
        public float OverlapBorderSize { get; set; } = 1;
        public uint RawDataTriDensity { get; set; } = 128;
        public string BlendCommon { get; set; } = "";
        public string IndexCommon { get; set; } = "";
        public string NormalCommon { get; set; } = "";
        public float[] Colour { get; set; } = [0, 0, 0];
        public byte RequiresSeaInInfield { get; set; }
        public float ShadowCameraDepth { get; set; }
        public byte EnableSeaWaterPlane { get; set; }
        public byte IsSubterranean { get; set; }
        public string FogMask { get; set; } = "";
    }

    public sealed record LinkTarget(string TileSet, int X, int Y, ushort Version = 1);

    public sealed record Link(string LinkSet, int X, int Y, int BaseX, int BaseY, byte IsEntry,
                              IReadOnlyList<(float X, float Y, float Z)> BlendQuad, uint BlendSize, byte NoOfflineBlend,
                              string Test, ushort Version = 1);

    /// <summary>The file name the database expects: "&lt;set&gt;_&lt;name&gt;.bin".</summary>
    public string FileName => $"{TileSet}_{Name}.bin";

    public static CampaignTileRecord Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < 10 || !data[..8].SequenceEqual("FASTBIN0"u8)) throw new InvalidDataException("not FASTBIN0");
        var r = new R(data.ToArray(), 8);
        var t = new CampaignTileRecord { Version = r.U16() };
        if (t.Version < 4 || t.Version > 7) throw new InvalidDataException($"tile version {t.Version} not supported");
        t.Name = r.Str();
        t.TileSet = r.Str();
        t.Mask = r.Str();
        if (t.Version > 5) t.Nogo = r.Str();
        t.Width = r.I32();
        t.Height = r.I32();
        t.Colour = t.Version < 7 ? [r.F32(), r.F32(), r.F32()] : [r.U8(), r.U8(), r.U8()];
        t.RequiresInfieldLodding = r.U8();
        t.RandomRotatable = r.U8();
        t.CustomAlphaBlendTexture = r.Str();
        t.Scalable = r.U8();
        t.Encampable = r.U8();
        t.CustomBlendTile = r.Str();
        var nv = r.I32();
        for (var i = 0; i < nv; i++) t.Variations.Add(ReadVariation(r));
        var nt = r.I32();
        for (var i = 0; i < nt; i++)
        {
            var v = r.U16();
            t.LinkTargets.Add(new LinkTarget(r.Str(), r.I32(), r.I32(), v));
        }
        var nl = r.I32();
        for (var i = 0; i < nl; i++)
        {
            var v = r.U16();
            var set = r.Str();
            int x = r.I32(), y = r.I32(), bx = r.I32(), by = r.I32();
            var entry = r.U8();
            var nq = r.I32();
            var quad = new List<(float, float, float)>();
            for (var q = 0; q < nq; q++) quad.Add((r.F32(), r.F32(), r.F32()));
            var blendSize = (uint)r.I32();
            var noOffline = r.U8();
            t.Links.Add(new Link(set, x, y, bx, by, entry, quad, blendSize, noOffline, r.Str(), v));
        }
        if (t.Version > 2) t.Barbarian = r.U8();
        if (t.Version > 4) t.UseAltLf = r.U8();
        if (r.O != data.Length) throw new InvalidDataException($"{data.Length - r.O} bytes left over");
        return t;
    }

    private static Variation ReadVariation(R r)
    {
        var v = new Variation { Version = r.U16() };
        if (v.Version < 5) throw new InvalidDataException($"variation version {v.Version} not supported");
        v.TextureSetVersion = r.U16();
        if (v.TextureSetVersion > 1) v.FactionKey = r.Str();
        v.TextureSet = Enumerable.Range(0, 8).Select(_ => r.Str()).ToArray();
        v.Location = r.Str();
        v.Name = r.Str();
        v.MinHeight = r.F32();
        v.Scale = r.F32();
        v.NormalStrength = r.F32();
        v.OverlapBorderSize = r.F32();
        v.RawDataTriDensity = (uint)r.I32();
        v.BlendCommon = r.Str();
        v.IndexCommon = r.Str();
        v.NormalCommon = r.Str();
        v.Colour = v.Version < 10 ? [r.F32(), r.F32(), r.F32()] : [r.U8(), r.U8(), r.U8()];
        v.RequiresSeaInInfield = r.U8();
        if (v.Version > 5) v.ShadowCameraDepth = r.F32();
        if (v.Version > 6) v.EnableSeaWaterPlane = r.U8();
        if (v.Version > 7) v.IsSubterranean = r.U8();
        if (v.Version > 8) v.FogMask = r.Str();
        return v;
    }

    public byte[] ToBytes()
    {
        var w = new W();
        w.Raw("FASTBIN0"u8);
        w.U16(Version);
        w.Str(Name);
        w.Str(TileSet);
        w.Str(Mask);
        if (Version > 5) w.Str(Nogo);
        w.I32(Width);
        w.I32(Height);
        Col(w, Colour, Version < 7);
        w.U8(RequiresInfieldLodding);
        w.U8(RandomRotatable);
        w.Str(CustomAlphaBlendTexture);
        w.U8(Scalable);
        w.U8(Encampable);
        w.Str(CustomBlendTile);
        w.I32(Variations.Count);
        foreach (var v in Variations)
        {
            w.U16(v.Version);
            w.U16(v.TextureSetVersion);
            if (v.TextureSetVersion > 1) w.Str(v.FactionKey);
            for (var i = 0; i < 8; i++) w.Str(i < v.TextureSet.Length ? v.TextureSet[i] : "");
            w.Str(v.Location);
            w.Str(v.Name);
            w.F32(v.MinHeight);
            w.F32(v.Scale);
            w.F32(v.NormalStrength);
            w.F32(v.OverlapBorderSize);
            w.I32((int)v.RawDataTriDensity);
            w.Str(v.BlendCommon);
            w.Str(v.IndexCommon);
            w.Str(v.NormalCommon);
            Col(w, v.Colour, v.Version < 10);
            w.U8(v.RequiresSeaInInfield);
            if (v.Version > 5) w.F32(v.ShadowCameraDepth);
            if (v.Version > 6) w.U8(v.EnableSeaWaterPlane);
            if (v.Version > 7) w.U8(v.IsSubterranean);
            if (v.Version > 8) w.Str(v.FogMask);
        }
        w.I32(LinkTargets.Count);
        foreach (var t in LinkTargets)
        {
            w.U16(t.Version);
            w.Str(t.TileSet);
            w.I32(t.X);
            w.I32(t.Y);
        }
        w.I32(Links.Count);
        foreach (var l in Links)
        {
            w.U16(l.Version);
            w.Str(l.LinkSet);
            w.I32(l.X); w.I32(l.Y); w.I32(l.BaseX); w.I32(l.BaseY);
            w.U8(l.IsEntry);
            w.I32(l.BlendQuad.Count);
            foreach (var (x, y, z) in l.BlendQuad) { w.F32(x); w.F32(y); w.F32(z); }
            w.I32((int)l.BlendSize);
            w.U8(l.NoOfflineBlend);
            w.Str(l.Test);
        }
        if (Version > 2) w.U8(Barbarian);
        if (Version > 4) w.U8(UseAltLf);
        return w.ToArray();
    }

    private static void Col(W w, float[] c, bool asFloat)
    {
        for (var i = 0; i < 3; i++)
        {
            var v = i < c.Length ? c[i] : 0;
            if (asFloat) w.F32(v); else w.U8((byte)Math.Clamp(MathF.Round(v), 0, 255));
        }
    }

    private sealed class R(byte[] b, int o)
    {
        public int O = o;
        public ushort U16() { var v = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(O)); O += 2; return v; }
        public int I32() { var v = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(O)); O += 4; return v; }
        public float F32() { var v = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(O)); O += 4; return v; }
        public byte U8() => b[O++];
        public string Str()
        {
            var n = U16();
            var s = Encoding.Latin1.GetString(b, O, n);
            O += n;
            return s;
        }
    }

    private sealed class W
    {
        private readonly MemoryStream _s = new();
        public void Raw(ReadOnlySpan<byte> b) => _s.Write(b);
        public void U8(byte v) => _s.WriteByte(v);
        public void U16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); _s.Write(b); }
        public void I32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); _s.Write(b); }
        public void F32(float v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteSingleLittleEndian(b, v); _s.Write(b); }
        public void Str(string s)
        {
            var b = Encoding.Latin1.GetBytes(s);
            U16((ushort)b.Length);
            _s.Write(b);
        }
        public byte[] ToArray() => _s.ToArray();
    }
}
