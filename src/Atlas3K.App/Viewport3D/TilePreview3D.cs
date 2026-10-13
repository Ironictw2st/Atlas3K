using System.Numerics;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Atlas3K.Core.Campaign.Tiles;

namespace Atlas3K.App.Viewport3D;

/// <summary>
/// 3D preview of one campaign tile (the tile library): the meshes of <see cref="TileScene.Build"/> in tile space,
/// plus the cell grid and the masked-out sub-tiles. Left or right drag orbits, middle drag (or Shift + drag) pans,
/// the wheel zooms, Home reframes.
/// </summary>
public sealed class TilePreview3D : Grid
{
    private readonly D3DHost _host = new();
    private Renderer3D? _r;
    private readonly Camera3D _cam = new();
    private readonly List<(GpuMesh Mesh, Vector4 Tint)> _meshes = [];
    private readonly List<GpuTexture> _textures = [];
    private List<TileScene.Mesh>? _pending;
    private TileContent? _tile;
    private (int X, int Y)? _orbitFrom, _panFrom;
    private bool _dirty = true;

    public bool ShowGrid { get; set; } = true;
    public bool ShowMask { get; set; } = true;
    public event Action<string>? Status;

    public TilePreview3D()
    {
        Children.Add(_host);
        _host.Created += (hwnd, w, h) =>
        {
            try
            {
                _r = new Renderer3D();
                _r.AttachWindow(hwnd, w, h);
                _dirty = true;
            }
            catch (Exception ex) { Status?.Invoke("3D unavailable: " + ex.Message); }
        };
        _host.Resized += (w, h) => { _r?.Resize(w, h); _dirty = true; };
        _host.MouseDownAt += (b, x, y) =>
        {
            if (b == MouseButton.Middle || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) _panFrom = (x, y);
            else _orbitFrom = (x, y);
        };
        _host.MouseUpAt += (_, _, _) => { _orbitFrom = null; _panFrom = null; };
        _host.FocusLost += () => { _orbitFrom = null; _panFrom = null; };
        _host.MouseMoveAt += (x, y) =>
        {
            if (_orbitFrom is var (ox, oy))
            {
                _cam.Orbit((x - ox) * 0.006f, (y - oy) * 0.006f);
                _orbitFrom = (x, y);
                _dirty = true;
            }
            else if (_panFrom is var (px, py))
            {
                _cam.Pan(x - px, y - py, _r?.Height ?? 1);
                _panFrom = (x, y);
                _dirty = true;
            }
        };
        _host.Wheel += (delta, _, _) => { _cam.Zoom(delta > 0 ? 0.85f : 1 / 0.85f); _dirty = true; };
        _host.KeyChanged += (key, down) => { if (down && key == Key.Home) Reframe(); };
        CompositionTarget.Rendering += (_, _) => Tick();
    }

    /// <summary>Shows a tile (meshes built off the UI thread by <see cref="TileScene.Build"/>).</summary>
    public void Show(TileContent tile, List<TileScene.Mesh> meshes, bool reframe)
    {
        var first = _tile is null;
        _tile = tile;
        _pending = meshes;
        // Bounds of what is shown above the clip heights (mountain rocks reach far below the ground).
        Vector3 min = new(0, 0, 0), max = new(tile.SizeX, 0, tile.SizeZ);
        foreach (var m in meshes)
            for (var i = 0; i + 2 < m.Render.Positions.Length; i += 3)
            {
                var v = new Vector3(m.Render.Positions[i], m.Render.Positions[i + 1], m.Render.Positions[i + 2]);
                if (v.Y < m.ClipBelowY) continue;
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }
        _bounds = (min, max);
        if (reframe || first) Reframe();
        _dirty = true;
    }

    private (Vector3 Min, Vector3 Max) _bounds;

    public void Reframe()
    {
        if (_tile is null) return;
        var (min, max) = _bounds;
        _cam.Frame(min, max);
        _cam.Distance *= 0.8f;
        _cam.Pitch = 0.7f;
        _cam.Yaw = -0.5f;
        _dirty = true;
    }

    public void Invalidate() => _dirty = true;

    private void Upload(Renderer3D r, List<TileScene.Mesh> meshes)
    {
        foreach (var (m, _) in _meshes) m.Dispose();
        foreach (var t in _textures) t.Dispose();
        _meshes.Clear();
        _textures.Clear();
        var textures = new Dictionary<Formats.Dds.DdsTexture.Image, GpuTexture>(ReferenceEqualityComparer.Instance);
        foreach (var m in meshes)
        {
            GpuTexture? tex = null;
            if (m.Texture is { } img && !textures.TryGetValue(img, out tex))
            {
                tex = r.CreateTexture(img.Width, img.Height, img.Rgba);
                textures[img] = tex;
                _textures.Add(tex);
            }
            var rm = m.Render;
            var indices = rm.Indices;
            if (m.ClipBelowY > float.NegativeInfinity)
            {
                // Drop the triangles wholly under the clip height; the opaque ground hides the rest from above.
                var kept = new List<ushort>(indices.Length);
                for (var t = 0; t + 2 < indices.Length; t += 3)
                {
                    if (rm.Positions[indices[t] * 3 + 1] < m.ClipBelowY && rm.Positions[indices[t + 1] * 3 + 1] < m.ClipBelowY
                        && rm.Positions[indices[t + 2] * 3 + 1] < m.ClipBelowY) continue;
                    kept.Add(indices[t]); kept.Add(indices[t + 1]); kept.Add(indices[t + 2]);
                }
                indices = [.. kept];
            }
            if (indices.Length == 0) continue;
            var gpu = r.CreateMesh(rm.Positions, rm.Normals, rm.Uvs, indices, tex, rm.AlphaTest);
            var tint = m.Kind switch
            {
                "river" => new Vector4(0.13f, 0.30f, 0.43f, 0.9f),
                "land_mesh" => new Vector4(0.75f, 0.62f, 0.45f, 0.6f),
                _ => Vector4.Zero,
            };
            _meshes.Add((gpu, tint));
        }
    }

    private void Tick()
    {
        if (!_dirty || _r is null || !IsVisible) return;
        _dirty = false;
        var r = _r;
        if (_pending is { } p) { _pending = null; Upload(r, p); }
        _cam.Aspect = r.Width / (float)Math.Max(1, r.Height);
        r.Begin(_cam.ViewProjection, _cam.Eye, new Vector4(0.13f, 0.14f, 0.16f, 1));
        foreach (var (mesh, tint) in _meshes)
            r.DrawInstanced(mesh, [new InstanceData
            {
                Row0 = new Vector4(1, 0, 0, 0), Row1 = new Vector4(0, 1, 0, 0), Row2 = new Vector4(0, 0, 1, 0), Row3 = new Vector4(0, 0, 0, 1),
                Tint = tint,
            }]);
        if (_tile is { } t)
        {
            var lines = new List<LineVertex>();
            var grid = new Vector4(1, 1, 1, 0.35f);
            if (ShowGrid)
            {
                for (var i = 0; i <= t.Width; i++)
                    Polyline(lines, t, i * TileContent.CellUnits, 0, i * TileContent.CellUnits, t.SizeZ, grid);
                for (var j = 0; j <= t.Height; j++)
                    Polyline(lines, t, 0, j * TileContent.CellUnits, t.SizeX, j * TileContent.CellUnits, grid);
            }
            r.DrawLines(lines.ToArray());
            if (ShowMask && t.Tile is { Mask.Length: > 0 } tile)
            {
                var fill = new List<LineVertex>();
                var red = new Vector4(0.85f, 0.2f, 0.2f, 0.28f);
                for (var row = 0; row < tile.Height; row++)
                    for (var col = 0; col < tile.Width; col++)
                    {
                        if (tile.SubtileValid(col, tile.Height - 1 - row)) continue;
                        float x0 = col * TileContent.CellUnits, z0 = row * TileContent.CellUnits, x1 = x0 + TileContent.CellUnits, z1 = z0 + TileContent.CellUnits;
                        var a = new Vector3(x0, 0.2f, z0); var b = new Vector3(x1, 0.2f, z0);
                        var c = new Vector3(x1, 0.2f, z1); var d = new Vector3(x0, 0.2f, z1);
                        fill.AddRange([new(a, red), new(b, red), new(c, red), new(a, red), new(c, red), new(d, red)]);
                    }
                if (fill.Count > 0) r.DrawLines(fill.ToArray(), triangles: true);
            }
        }
        r.Present();
    }

    private static void Polyline(List<LineVertex> into, TileContent t, float x0, float z0, float x1, float z1, Vector4 colour)
    {
        const int steps = 32;
        var prev = new Vector3(x0, t.GroundY(x0, z0) + 0.3f, z0);
        for (var s = 1; s <= steps; s++)
        {
            float x = x0 + (x1 - x0) * s / steps, z = z0 + (z1 - z0) * s / steps;
            var p = new Vector3(x, t.GroundY(x, z) + 0.3f, z);
            into.Add(new LineVertex(prev, colour));
            into.Add(new LineVertex(p, colour));
            prev = p;
        }
    }

    /// <summary>The current view rendered offscreen: BGRA pixels, width × height.</summary>
    public byte[]? Snapshot(int width, int height)
    {
        if (_r is null) return null;
        var r = _r;
        if (_pending is { } p) { _pending = null; Upload(r, p); }
        var aspect = _cam.Aspect;
        _cam.Aspect = width / (float)height;
        var rgba = r.RenderOffscreen(width, height, (rtv, dsv) =>
        {
            r.Begin(_cam.ViewProjection, _cam.Eye, new Vector4(0.13f, 0.14f, 0.16f, 1), rtv, dsv, width, height);
            foreach (var (mesh, tint) in _meshes)
                r.DrawInstanced(mesh, [new InstanceData
                {
                    Row0 = new Vector4(1, 0, 0, 0), Row1 = new Vector4(0, 1, 0, 0), Row2 = new Vector4(0, 0, 1, 0), Row3 = new Vector4(0, 0, 0, 1),
                    Tint = tint,
                }]);
        });
        _cam.Aspect = aspect;
        _dirty = true;
        return rgba;
    }
}
