using System.Buffers.Binary;
using Atlas3K.Core.Battle.Build.Bmd;
using Atlas3K.Core.Battle.Build.Meshes;
using Atlas3K.Core.Campaign.Rivers;
using Atlas3K.Formats.Models;

namespace Atlas3K.Core.Campaign.Tiles;

/// <summary>
/// The terrain meshes BOB's TerryTile writes for a campaign tile (database "campaign"), as observed on BOB's output:
/// mesh.rigid_model_v2 and outfield_mesh.rigid_model_v2, three LODs each (distances 70, 170, 1e6), every LOD a plain
/// fixed-step grid of the tile's height field (the battle builder's quads and skirts, no triangle merging):
/// <list type="bullet">
/// <item>height field = the Height TIF crop (<see cref="TerryTileProject.HeightField"/>) times the hf influence map
/// (warscape build_hf_influence_map, field (r, c) → <see cref="HfInfluenceMap.Value"/>(c + 1, r + 1)): 1 inside,
/// fading to 0 over the tile's outer cells;</item>
/// <item>steps (field pixels, density 128): mesh 32 / 64 / 128, outfield 16 / 32 / 64;</item>
/// <item>material 96 "TerrainBase&lt;lod&gt;" with the tile's world size (W·128, H·128), the field width, 1, 16 and the LOD's
/// main (non-skirt) index count.</item>
/// </list>
/// Not ported yet: masked tiles' skirts, link points in the influence map, densities other than 128.
/// </summary>
public static class CampaignTileMeshes
{
    public static readonly float[] LodDistances = [70f, 170f, 1e6f];

    /// <summary>The influence-scaled height field BOB meshes.</summary>
    public static float[] Field(TerryTileProject project, out int w, out int h)
    {
        var field = project.HeightField(out w, out h);
        var d = project.TriangleDensity;
        for (var r = 0; r < h; r++)
            for (var c = 0; c < w; c++)
                field[r * w + c] *= HfInfluenceMap.Value(c + 1, r + 1, d, project.TilesWide, project.TilesHigh);
        return field;
    }

    /// <summary>LOD 0's step shift for a mode (each further LOD doubles the step).</summary>
    public static int StepShift(BattleTileMeshBuilder.Mode mode, int density)
    {
        // density 128: mesh 32 (shift 5), outfield 16 (shift 4); scaled with the density
        var baseShift = (int)Math.Round(Math.Log2(Math.Max(1, density))) - 2;
        return Math.Max(0, mode == BattleTileMeshBuilder.Mode.Mesh ? baseShift : baseShift - 1);
    }

    public static byte[] Build(TerryTileProject project, BattleTileMeshBuilder.Mode mode)
    {
        var field = Field(project, out var w, out var h);
        var shift = StepShift(mode, project.TriangleDensity);
        RigidModelV2? first = null;
        for (var lod = 0; lod < LodDistances.Length; lod++)
        {
            var r = BattleTileMeshBuilder.Build(field, w, h, project.TriangleDensity, project.TilesWide, project.TilesHigh,
                project.NormalStrength, mode, 0, optimise: false, stepShift: shift + lod);
            var m = Mesh(r, project.TilesWide * 128, project.TilesHigh * 128, w, lod);
            m.LodDistance = LodDistances[lod];
            if (first is null) first = m;
            else
            {
                m.Bounds = (float[])first.Bounds.Clone(); // every LOD carries LOD 0's bounds
                first.ExtraLods.Add(m);
            }
        }
        return first!.ToBytes();
    }

    /// <summary>
    /// hf_height_map.compressed_map: like the battle hf step, a field of 1.0 with a tile mesh rasterised in
    /// (<see cref="Atlas3K.Core.Battle.Build.MeshRaster"/>), normalised to its min..max. <paramref name="mode"/> and
    /// <paramref name="lod"/> pick the mesh (research: which one BOB rasterises).
    /// </summary>
    /// <summary>Research switch: rasterise the half-quantised vertices.</summary>
    public static bool HalfPositions { get; set; }

    public static byte[] HfMap(TerryTileProject project, BattleTileMeshBuilder.Mode mode, int lod)
    {
        var source = Field(project, out var fw, out var fh);
        var mesh = BattleTileMeshBuilder.Build(source, fw, fh, project.TriangleDensity, project.TilesWide, project.TilesHigh,
            project.NormalStrength, mode, 0, optimise: false, stepShift: StepShift(mode, project.TriangleDensity) + lod);
        var field = new float[fw * fh];
        Array.Fill(field, 1f);
        var positions = HalfPositions ? mesh.Positions.Select(p => (p.X, (float)(Half)p.Y, p.Z)).ToList() : mesh.Positions;
        Atlas3K.Core.Battle.Build.MeshRaster.Rasterise(field, fw, fh, positions, mesh.Indices, 1f / (128f / project.TriangleDensity));
        float lo = float.MaxValue, hi = float.MinValue;
        foreach (var x in field) { if (x < lo) lo = x; if (x > hi) hi = x; }
        var raster = new Atlas3K.Formats.Maps.Raster<ushort>(fw, fh);
        if (hi > lo)
        {
            var inv = 1f / (hi - lo);
            for (var i = 0; i < field.Length; i++) raster.Data[i] = (ushort)((field[i] - lo) * inv * 65535f);
        }
        else lo = hi = 0;
        return Atlas3K.Formats.Maps.CompressedMap.Encode(raster, [0, lo, 0, 0, hi, 0]);
    }

    private static RigidModelV2 Mesh(BattleTileMeshBuilder.Result r, int sizeX, int sizeZ, int fieldWidth, int lod)
    {
        var verts = new byte[r.Positions.Count * 8];
        float[] bounds = [float.MaxValue, float.MaxValue, float.MaxValue, float.MinValue, float.MinValue, float.MinValue];
        for (var i = 0; i < r.Positions.Count; i++)
        {
            var (x, y, z) = r.Positions[i];
            var s = verts.AsSpan(i * 8);
            BinaryPrimitives.WriteUInt16LittleEndian(s, BobRiver.HalfBits(x));
            BinaryPrimitives.WriteUInt16LittleEndian(s[2..], BobRiver.HalfBits(y));
            BinaryPrimitives.WriteUInt16LittleEndian(s[4..], BobRiver.HalfBits(z));
            bounds[0] = Math.Min(bounds[0], x); bounds[1] = Math.Min(bounds[1], y); bounds[2] = Math.Min(bounds[2], z);
            bounds[3] = Math.Max(bounds[3], x); bounds[4] = Math.Max(bounds[4], y); bounds[5] = Math.Max(bounds[5], z);
        }
        var idx = new ushort[r.Indices.Count];
        for (var t = 0; t < idx.Length; t += 3)
        {
            idx[t] = checked((ushort)r.Indices[t + 1]);
            idx[t + 1] = checked((ushort)r.Indices[t]);
            idx[t + 2] = checked((ushort)r.Indices[t + 2]);
        }
        var shader = new byte[32];
        "rigid_default"u8.CopyTo(shader);
        shader[15] = 0x8D;
        shader[24] = 0x9E;
        shader[25] = 0xD4;
        var material = new byte[88];
        System.Text.Encoding.ASCII.GetBytes("TerrainBase" + lod).CopyTo(material, 0); // TerrainBase0, 1, 2 per LOD
        var ms = material.AsSpan(64);
        BinaryPrimitives.WriteUInt32LittleEndian(ms, (uint)sizeX);
        BinaryPrimitives.WriteUInt32LittleEndian(ms[4..], (uint)sizeZ);
        BinaryPrimitives.WriteUInt32LittleEndian(ms[8..], (uint)fieldWidth);
        BinaryPrimitives.WriteUInt32LittleEndian(ms[12..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ms[16..], 16);
        BinaryPrimitives.WriteUInt32LittleEndian(ms[20..], (uint)r.MainIndexCount);
        return new RigidModelV2
        {
            Material = 96, LodQuality = new byte[4], Shader = shader, MaterialBlock = material, VertexStride = 8,
            Vertices = verts, Indices = idx, Bounds = bounds,
        };
    }
}
