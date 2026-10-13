using System.Numerics;
using Atlas3K.Core.Assets;
using Atlas3K.Core.Rendering;
using Atlas3K.Formats.Dds;
using Atlas3K.Formats.Maps;

namespace Atlas3K.Core.Campaign.Tiles;

/// <summary>Which parts of a tile to show.</summary>
public sealed record TileSceneOptions(bool Ground = true, bool Props = true, bool CustomMesh = true, bool River = true,
                                      bool LandMesh = false, string Season = "summer", string? ClimateGroup = null,
                                      int GroundTexture = 512, int MaxGrid = 161);

/// <summary>
/// A tile's content as drawable meshes in tile space (<see cref="TileContent"/>): the hf ground textured by the
/// texture set mixed through blend0 (the "climate" slots get a stand-in climate ground), the bmd props, the custom
/// mesh and the river water. Shared by the software preview (CLI / MCP) and the app's tile browser.
/// </summary>
public static class TileScene
{
    /// <param name="ClipBelowY">tile-space height under which the mesh is hidden (mountain rocks reach far below the
    /// ground; in game the lf terrain around them hides that part)</param>
    public sealed record Mesh(RenderMesh Render, DdsTexture.Image? Texture, uint Colour, string Kind, string? Source = null,
                              float ClipBelowY = float.NegativeInfinity);

    /// <summary>texture_arrays.xml: the project map's, else any vanilla map's (first found).</summary>
    public static TextureArrays? LoadArrays(ProjectPaths paths, ModelLibrary lib)
    {
        var candidates = new List<string> { paths.TextureArraysXml };
        foreach (var map in new[] { paths.MapName, "3k_main_map", "3k_dlc07_main_map" })
        {
            var rel = Path.Combine("terrain", "campaigns", map, "global_map", "texture_arrays.xml");
            candidates.Add(Path.Combine(paths.AkWorkingDir, rel));
            candidates.Add(Path.Combine(paths.VanillaRoot, rel));
            candidates.Add(Path.Combine(Path.GetDirectoryName(paths.VanillaRoot) ?? "", rel));
        }
        foreach (var c in candidates)
            try { if (File.Exists(c)) return TextureArrays.Load(c); } catch (Exception) { }
        foreach (var map in new[] { paths.MapName, "3k_main_map" })
            try
            {
                if (lib.Source.TryRead($"terrain/campaigns/{map}/global_map/texture_arrays.xml") is { } b)
                {
                    var tmp = Path.Combine(Path.GetTempPath(), $"atlas3k_texture_arrays_{map}.xml");
                    File.WriteAllBytes(tmp, b);
                    return TextureArrays.Load(tmp);
                }
            }
            catch (Exception) { }
        return null;
    }

    /// <summary>The stand-in for "climate" slots: the named group, else the first temperate grass group, else group 0.</summary>
    public static TextureArrays.Group? ClimateGroup(TextureArrays? arrays, string? name)
    {
        if (arrays is null || arrays.Groups.Count == 0) return null;
        if (name is { Length: > 0 } && arrays.Groups.FirstOrDefault(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } named) return named;
        return arrays.Groups.FirstOrDefault(g => g.Name.Contains("temperate", StringComparison.OrdinalIgnoreCase))
               ?? arrays.Groups.FirstOrDefault(g => g.Name.Contains("grass", StringComparison.OrdinalIgnoreCase))
               ?? arrays.Groups[0];
    }

    private static string Seasonal(string path, string season)
    {
        var s = season.Length == 0 ? "summer" : season.Replace("season_", "");
        if (s == "harvest") s = "autumn";
        foreach (var token in new[] { "_spring_", "_summer_", "_autumn_", "_winter_", "_harvest_" })
            if (path.Contains(token, StringComparison.OrdinalIgnoreCase))
                return path.Replace(token, "_" + s + "_", StringComparison.OrdinalIgnoreCase);
        return path;
    }

    /// <summary>
    /// The ground colour texture, row 0 = the tile's south edge (as blend0): per pixel the blend0 channels (R, G, B,
    /// A = texture-set slots 0–3) weight their groups' base colours, each repeating twice per cell.
    /// </summary>
    public static DdsTexture.Image ComposeGround(TileContent tile, ModelLibrary lib, TextureArrays? arrays, TileSceneOptions o)
    {
        var size = Math.Clamp(o.GroundTexture, 16, 2048);
        int w = size, h = Math.Max(1, (int)Math.Round(size * (double)tile.Height / tile.Width));
        if (h > 2048) { h = 2048; w = Math.Max(1, (int)Math.Round(2048.0 * tile.Width / tile.Height)); }
        DdsTexture.Image? Tex(TextureArrays.Group? g)
        {
            if (g is null || g.BaseColour.Length == 0) return null;
            return lib.Texture(Seasonal(g.BaseColour, o.Season), 256) ?? lib.Texture(g.BaseColour, 256);
        }
        var climate = Tex(ClimateGroup(arrays, o.ClimateGroup));
        var slots = new DdsTexture.Image?[4];
        var isClimate = new bool[4];
        for (var k = 0; k < 4; k++)
        {
            var name = k < tile.Layers.Count ? tile.Layers[k] : "";
            isClimate[k] = name.Length == 0 || name.Equals("climate", StringComparison.OrdinalIgnoreCase);
            slots[k] = isClimate[k] ? climate
                : Tex(arrays?.Groups.FirstOrDefault(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
        }
        var rgba = new byte[w * h * 4];
        var blend = tile.Blend0;
        var repeatX = tile.Width * 2.0;
        var repeatZ = tile.Height * 2.0;
        static (float R, float G, float B) Sample(DdsTexture.Image? t, double u, double v, (float, float, float) fallback)
        {
            if (t is null) return fallback;
            var x = (int)(((u % 1) + 1) % 1 * t.Width);
            var y = (int)(((v % 1) + 1) % 1 * t.Height);
            var i = (Math.Min(y, t.Height - 1) * t.Width + Math.Min(x, t.Width - 1)) * 4;
            return (t.Rgba[i], t.Rgba[i + 1], t.Rgba[i + 2]);
        }
        (float, float, float) grass = (96, 112, 70), road = (140, 120, 95);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                double u = (x + 0.5) / w, v = (y + 0.5) / h;
                float w0 = 1, w1 = 0, w2 = 0, w3 = 0;
                if (blend is not null)
                {
                    var bx = Math.Min(blend.Width - 1, (int)(u * blend.Width));
                    var by = Math.Min(blend.Height - 1, (int)(v * blend.Height));
                    var bi = (by * blend.Width + bx) * 4;
                    (w0, w1, w2, w3) = (blend.Rgba[bi], blend.Rgba[bi + 1], blend.Rgba[bi + 2], blend.Rgba[bi + 3]);
                    if (w0 + w1 + w2 + w3 < 1) (w0, w1, w2, w3) = (1, 0, 0, 0);
                }
                var total = w0 + w1 + w2 + w3;
                float r = 0, g = 0, b = 0;
                Span<float> ws = [w0, w1, w2, w3];
                for (var k = 0; k < 4; k++)
                {
                    if (ws[k] <= 0) continue;
                    var c = Sample(slots[k], u * repeatX, v * repeatZ, isClimate[k] ? grass : road);
                    r += c.R * ws[k]; g += c.G * ws[k]; b += c.B * ws[k];
                }
                var o4 = (y * w + x) * 4;
                rgba[o4] = (byte)Math.Clamp(r / total, 0, 255);
                rgba[o4 + 1] = (byte)Math.Clamp(g / total, 0, 255);
                rgba[o4 + 2] = (byte)Math.Clamp(b / total, 0, 255);
                rgba[o4 + 3] = 255;
            }
        return new DdsTexture.Image(w, h, rgba);
    }

    /// <summary>The ground grid over the hf map (or flat): positions, normals, uvs (u = x / W, v = z / H).</summary>
    public static RenderMesh GroundMesh(TileContent tile, int maxGrid = 161, bool masked = true)
    {
        int nx = Math.Clamp(tile.HfWidth > 1 ? tile.HfWidth : tile.Width * 8 + 1, 2, maxGrid);
        int nz = Math.Clamp(tile.HfHeight > 1 ? tile.HfHeight : tile.Height * 8 + 1, 2, maxGrid);
        var pos = new float[nx * nz * 3];
        var nrm = new float[nx * nz * 3];
        var uv = new float[nx * nz * 2];
        float dx = tile.SizeX / (nx - 1), dz = tile.SizeZ / (nz - 1);
        for (var j = 0; j < nz; j++)
            for (var i = 0; i < nx; i++)
            {
                float x = i * dx, z = j * dz;
                var k = j * nx + i;
                pos[k * 3] = x; pos[k * 3 + 1] = tile.GroundY(x, z); pos[k * 3 + 2] = z;
                var gx = (tile.GroundY(x + dx, z) - tile.GroundY(x - dx, z)) / (2 * dx);
                var gz = (tile.GroundY(x, z + dz) - tile.GroundY(x, z - dz)) / (2 * dz);
                var n = Vector3.Normalize(new Vector3(-gx, 1, -gz));
                nrm[k * 3] = n.X; nrm[k * 3 + 1] = n.Y; nrm[k * 3 + 2] = n.Z;
                uv[k * 2] = x / tile.SizeX; uv[k * 2 + 1] = z / tile.SizeZ;
            }
        var idx = new ushort[(nx - 1) * (nz - 1) * 6];
        var o = 0;
        for (var j = 0; j < nz - 1; j++)
            for (var i = 0; i < nx - 1; i++)
            {
                // Masked tiles only own their valid sub-tiles (mask rows are north first).
                if (masked && tile.Tile is { } t)
                {
                    var col = (int)((i + 0.5f) * dx / TileContent.CellUnits);
                    var row = (int)((j + 0.5f) * dz / TileContent.CellUnits);
                    if (!t.SubtileValid(col, t.Height - 1 - row)) continue;
                }
                ushort q = (ushort)(j * nx + i), q1 = (ushort)(q + 1), q2 = (ushort)(q + nx), q3 = (ushort)(q2 + 1);
                idx[o++] = q; idx[o++] = q2; idx[o++] = q1;
                idx[o++] = q1; idx[o++] = q2; idx[o++] = q3;
            }
        return new RenderMesh(pos, nrm, uv, idx[..o], null, false, null, "tile_ground");
    }

    /// <summary>Every drawable part of the tile, in tile space.</summary>
    public static List<Mesh> Build(TileContent tile, ModelLibrary lib, TextureArrays? arrays, TileSceneOptions? options = null)
    {
        var o = options ?? new TileSceneOptions();
        var result = new List<Mesh>();
        if (o.Ground)
            result.Add(new Mesh(GroundMesh(tile, o.MaxGrid), ComposeGround(tile, lib, arrays, o), 0xFF808080, "ground"));
        if (o.LandMesh && tile.LandMesh is var (lp, li))
            result.Add(new Mesh(Flat(lp, li), null, 0xFFB0A080, "land_mesh", tile.Folder + "/mesh.rigid_model_v2"));
        if (o.River && tile.RiverMesh is var (rp, ri))
        {
            // On the tile's ground, a hair above it (the land mesh carves the channel; the hf ground is what we draw).
            var p = (float[])rp.Clone();
            for (var i = 0; i < p.Length; i += 3) p[i + 1] = Math.Max(p[i + 1], tile.GroundY(p[i], p[i + 2])) + 0.05f;
            result.Add(new Mesh(Flat(p, ri), null, 0xFF2E5470, "river", tile.Folder + "/river_mesh.wsmodel.rigid_model_v2"));
        }
        if (o.CustomMesh && tile.CustomMesh is { } custom && lib.Load(custom) is { } cm)
            AddModel(result, cm, Matrix4x4.CreateTranslation(0, 0, tile.SizeZ), lib, "custom_mesh", null);
        if (o.Props)
            foreach (var p in tile.Props)
            {
                if (!TileContent.InSeason(p.Path, o.Season) || lib.Load(p.Path) is not { } model) continue;
                var at = p.Local.Translation;
                var world = p.Local;
                world.M42 += tile.GroundY(at.X, at.Z);
                AddModel(result, model, world, lib, "prop", tile);
            }
        return result;
    }

    private static void AddModel(List<Mesh> into, RenderModel model, Matrix4x4 world, ModelLibrary lib, string kind, TileContent? drapeOn)
    {
        if (model.Lods.FirstOrDefault() is not { } lod) return;
        foreach (var m in lod)
        {
            var vc = m.Positions.Length / 3;
            var p = new float[vc * 3];
            var n = new float[m.Normals.Length];
            for (var i = 0; i < vc; i++)
            {
                var v = Vector3.Transform(new Vector3(m.Positions[i * 3], m.Positions[i * 3 + 1], m.Positions[i * 3 + 2]), world);
                if (drapeOn is not null && m.TerrainOffset > 0) v.Y += drapeOn.GroundY(v.X, v.Z) * m.TerrainOffset;
                p[i * 3] = v.X; p[i * 3 + 1] = v.Y; p[i * 3 + 2] = v.Z;
                if (n.Length >= (i + 1) * 3)
                {
                    var nn = Vector3.Normalize(Vector3.TransformNormal(new Vector3(m.Normals[i * 3], m.Normals[i * 3 + 1], m.Normals[i * 3 + 2]), world));
                    n[i * 3] = nn.X; n[i * 3 + 1] = nn.Y; n[i * 3 + 2] = nn.Z;
                }
            }
            var tex = m.BaseColour is { } path ? lib.Texture(path, 256) : null;
            // LF-offset models (mountain rocks) and props are cut at the tile's lowest ground, as the terrain hides them.
            var clip = drapeOn is null ? float.NegativeInfinity : (drapeOn.Hf is { Length: > 0 } hf ? hf.Min() : 0) - 0.5f;
            into.Add(new Mesh(m with { Positions = p, Normals = n }, tex, 0xFFAAAAAA, kind, model.Path, clip));
        }
    }

    private static RenderMesh Flat(float[] positions, int[] indices)
    {
        var normals = new float[positions.Length];
        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            int a = indices[t], b = indices[t + 1], c = indices[t + 2];
            var pa = new Vector3(positions[a * 3], positions[a * 3 + 1], positions[a * 3 + 2]);
            var pb = new Vector3(positions[b * 3], positions[b * 3 + 1], positions[b * 3 + 2]);
            var pc = new Vector3(positions[c * 3], positions[c * 3 + 1], positions[c * 3 + 2]);
            var fn = Vector3.Cross(pb - pa, pc - pa);
            foreach (var k in new[] { a, b, c })
            {
                normals[k * 3] += fn.X; normals[k * 3 + 1] += fn.Y; normals[k * 3 + 2] += fn.Z;
            }
        }
        for (var i = 0; i < normals.Length; i += 3)
        {
            var v = new Vector3(normals[i], normals[i + 1], normals[i + 2]);
            v = v.LengthSquared() > 0 ? Vector3.Normalize(v) : Vector3.UnitY;
            if (v.Y < 0) v = -v;
            normals[i] = v.X; normals[i + 1] = v.Y; normals[i + 2] = v.Z;
        }
        return new RenderMesh(positions, normals, [], indices.Select(i => (ushort)i).ToArray(), null, false, null, "tile_flat");
    }

    /// <summary>Software render of the tile (PNG).</summary>
    public static byte[] PreviewPng(IReadOnlyList<Mesh> meshes, ModelPreview.Options options) =>
        ModelPreview.EncodePng(ModelPreview.Render(meshes.Select(m => new ModelPreview.Item(m.Render, m.Texture, m.Colour, m.ClipBelowY)).ToList(), options), options.Size);
}
