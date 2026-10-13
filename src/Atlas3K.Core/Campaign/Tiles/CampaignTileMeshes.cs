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
/// <item>material 96 "TerrainBase&lt;lod&gt;" with the field's extent in pixels (width − 1, height − 1), the field width, 1, 16 and the LOD's
/// main (non-skirt) index count.</item>
/// </list>
/// Masked tiles: <see cref="MaskedGrid"/> and the masked influence map (checked on river/junction2_a and
/// mountains_temperate/4x3, density 128 and 4). Not ported: link points in the influence map.
/// </summary>
public static class CampaignTileMeshes
{
    public static readonly float[] LodDistances = [70f, 170f, 1e6f];

    /// <summary>The influence-scaled height field BOB meshes.</summary>
    public static float[] Field(TerryTileProject project, out int w, out int h)
    {
        var field = project.HeightField(out w, out h);
        var d = project.TriangleDensity;
        int tw = project.TilesWide, th = project.TilesHigh;
        var mask = project.Mask;
        Func<int, int, bool>? valid = mask.Length != tw * th ? null
            : (cx, cy) => cx >= 0 && cy >= 0 && cx < tw && cy < th && mask[(th - 1 - cy) * tw + cx] == '1';
        for (var r = 0; r < h; r++)
            for (var c = 0; c < w; c++)
                field[r * w + c] *= HfInfluenceMap.Value(c + 1, r + 1, d, project.TilesWide, project.TilesHigh, valid);
        return field;
    }

    /// <summary>
    /// A LOD's step shift (power of two, field pixels): mesh log2(density) − 2 + lod, outfield (density == 128 ? 1 : 0)
    /// + 3 + lod (the battle outfield rule), both capped at one cell (log2 density): density 128 gives mesh 32/64/128 and
    /// outfield 16/32/64 pixels; density 4 gives mesh 1/2/4 and outfield 4/4/4 (BOB, mountains_temperate/4x3).
    /// </summary>
    public static int StepShift(BattleTileMeshBuilder.Mode mode, int density, int lod = 0)
    {
        var log = (int)Math.Round(Math.Log2(Math.Max(1, density)));
        var shift = mode == BattleTileMeshBuilder.Mode.Mesh ? log - 2 + lod : (density == 0x80 ? 1 : 0) + 3 + lod;
        return Math.Clamp(shift, 0, log);
    }

    public static byte[] Build(TerryTileProject project, BattleTileMeshBuilder.Mode mode)
    {
        var field = Field(project, out var w, out var h);
        RigidModelV2? first = null;
        for (var lod = 0; lod < LodDistances.Length; lod++)
        {
            var r = Lod(project, field, w, h, mode, lod);
            // material block sizes: the field's extent in pixels (256 for a 2×2 at density 128, 16 × 12 for a 4×3 at 4)
            var m = Mesh(r, w - 1, h - 1, w, lod);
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
        var mesh = Lod(project, source, fw, fh, mode, lod);
        // uncovered pixels (masked-out sub-tiles) stay 0: BOB's hf of the flat masked mountains_temperate/4x3 is all 0
        // (the battle build starts from 1.0, but its tiles are fully covered)
        var field = new float[fw * fh];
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

    /// <summary>One LOD's grid: the battle builder's (unmerged) for unmasked tiles, <see cref="MaskedGrid"/> for masked ones.</summary>
    public static BattleTileMeshBuilder.Result Lod(TerryTileProject project, float[] field, int w, int h, BattleTileMeshBuilder.Mode mode, int lod)
    {
        var shift = StepShift(mode, project.TriangleDensity, lod);
        return project.Masked
            ? MaskedGrid(field, w, h, project.TriangleDensity, project.TilesWide, project.TilesHigh, project.Mask, shift)
            : BattleTileMeshBuilder.Build(field, w, h, project.TriangleDensity, project.TilesWide, project.TilesHigh,
                project.NormalStrength, mode, 0, optimise: false, stepShift: shift);
    }

    /// <summary>
    /// A masked tile's LOD (tooldatabuilder FUN_1800d9c60 + the masked branch of FUN_1800dcf00): grid quads at the step
    /// (the last of a row / column stretched to the edge), kept when any corner lies in a valid sub-tile (corner / cell
    /// size, rows from the south; mask rows north first); then per valid sub-tile (rows from the south, then columns) and
    /// per invalid neighbour (x − 1, x + 1, y − 1, y + 1) a skirt along that cell edge: a (top copy, 10-lower copy) pair per
    /// field pixel of the edge, joined at step min(2^shift, density) by two triangles; first-use renumbering, then the
    /// triangles touching a skirt vertex last.
    /// </summary>
    public static BattleTileMeshBuilder.Result MaskedGrid(float[] field, int w, int h, int d, int tilesW, int tilesH, string mask, int shift)
    {
        bool Valid(int cx, int cy) => cx >= 0 && cy >= 0 && cx < tilesW && cy < tilesH && mask.Length == tilesW * tilesH
                                       && mask[(tilesH - 1 - cy) * tilesW + cx] == '1';
        var f = 128f / d;
        var x = new List<float>(); var y = new List<float>(); var z = new List<float>(); var fringe = new List<bool>();
        for (var r = 0; r < h; r++)
            for (var c = 0; c < w; c++) { x.Add(c * f); y.Add(field[r * w + c]); z.Add(r * f); fringe.Add(false); }
        var step = Math.Min(Math.Min(1 << shift, w), h);
        // corner cell = (x / 128, (H·128 − z) / 128) floored, as a north-first mask row (BOB tests the vertex position
        // flipped): a corner on a row boundary belongs to the row south of it (checked on mountains_temperate/4x3)
        bool CornerValid(int r, int c)
        {
            int cx = (int)MathF.Floor(c * f / 128f), north = (int)MathF.Floor((tilesH * 128f - r * f) / 128f);
            return Valid(cx, tilesH - 1 - north);
        }
        var tris = new List<int[]>();
        if (h != step)
            for (var r = 0; r < h - step; r += step)
            {
                var vs = r + step < h - step ? step : h - r - 1;
                for (var c = 0; c < w - step; c += step)
                {
                    var hs = c + step < w - step ? step : w - c - 1;
                    if (!(CornerValid(r, c) || CornerValid(r + vs, c) || CornerValid(r, c + hs) || CornerValid(r + vs, c + hs))) continue;
                    int a = r * w + c, b = (r + vs) * w + c, cc = a + hs, dd = b + hs;
                    tris.Add([a, b, cc]);
                    tris.Add([b, dd, cc]);
                }
            }
        var s = Math.Min(1 << shift, d);
        (int T, int L) Pair(int r, int c)
        {
            var src = r * w + c;
            x.Add(x[src]); y.Add(y[src]); z.Add(z[src]); fringe.Add(true);
            x.Add(x[src]); y.Add(y[src] - BattleTileMeshBuilder.SkirtDepth); z.Add(z[src]); fringe.Add(true);
            return (x.Count - 2, x.Count - 1);
        }
        // BOB walks the sub-tiles and their edge pixels in north-based rows (row 0 = the north edge): mask order
        bool ValidN(int cx, int cyN) => cx >= 0 && cyN >= 0 && cx < tilesW && cyN < tilesH && mask.Length == tilesW * tilesH
                                         && mask[cyN * tilesW + cx] == '1';
        int Row(int rN) => h - 1 - rN;
        for (var cyN = 0; cyN < tilesH; cyN++)
            for (var cx = 0; cx < tilesW; cx++)
            {
                if (!ValidN(cx, cyN)) continue;
                void Edge(Func<int, (int RN, int C)> at, Func<(int T, int L)[], int, int, int[][]> triangles)
                {
                    var pairs = Enumerable.Range(0, d + 1).Select(k => at(k)).Select(p => Pair(Row(p.RN), p.C)).ToArray();
                    for (var k = 0; k < d; k += s) tris.AddRange(triangles(pairs, k, Math.Min(k + s, d)));
                }
                if (!ValidN(cx - 1, cyN)) Edge(k => (cyN * d + k, cx * d), (p, a, b) => [[p[b].T, p[a].L, p[a].T], [p[b].T, p[b].L, p[a].L]]);
                if (!ValidN(cx + 1, cyN)) Edge(k => (cyN * d + k, (cx + 1) * d), (p, a, b) => [[p[a].T, p[a].L, p[b].T], [p[a].L, p[b].L, p[b].T]]);
                if (!ValidN(cx, cyN - 1)) Edge(k => (cyN * d, cx * d + k), (p, a, b) => [[p[b].T, p[a].T, p[a].L], [p[b].T, p[a].L, p[b].L]]);
                if (!ValidN(cx, cyN + 1)) Edge(k => ((cyN + 1) * d, cx * d + k), (p, a, b) => [[p[b].T, p[a].L, p[a].T], [p[b].L, p[a].L, p[b].T]]);
            }
        var remap = new Dictionary<int, int>();
        var positions = new List<(float, float, float)>();
        var isFringe = new List<bool>();
        var indices = new List<int>();
        foreach (var t in tris)
            foreach (var q in t)
            {
                if (!remap.TryGetValue(q, out var id))
                {
                    id = remap.Count;
                    remap.Add(q, id);
                    positions.Add((x[q], y[q], z[q]));
                    isFringe.Add(fringe[q]);
                }
                indices.Add(id);
            }
        var main = new List<int>();
        var tail = new List<int>();
        for (var t = 0; t < indices.Count; t += 3)
        {
            var target = isFringe[indices[t]] || isFringe[indices[t + 1]] || isFringe[indices[t + 2]] ? tail : main;
            target.Add(indices[t]); target.Add(indices[t + 1]); target.Add(indices[t + 2]);
        }
        var mainCount = main.Count;
        main.AddRange(tail);
        return new BattleTileMeshBuilder.Result(positions, main, mainCount);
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
