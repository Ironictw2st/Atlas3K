namespace Atlas3K.Core.Battle.Build.Bmd;

/// <summary>
/// warscape WS_SCENE_NODE_TERRAIN_EDITOR_V3::build_hf_influence_map (via qttoolutility QTU::height_alpha_map, built by
/// bob_vegetation's Prepare Generation Data): a ((tiles + 2) · density + 1)² field, one tile-cell border round the tile,
/// 1 inside and fading to 0 over the cells at the tile's edge: per pixel get_hf_influence_value blends the cell's
/// neighbour flags (FUN_1803e8e20 across the cell, completed corners and sides) into v and gives
/// (1 − e^(−4.41 v²)) · 1.0123. Procedural trees' heights are the height map times this field. Ported for tiles without
/// a cell mask and link points (all corpus tiles); bit-exact against BOB's map.
/// </summary>
public static class HfInfluenceMap
{
    public static float[] Build(int density, int tilesWide, int tilesHigh, out int size)
    {
        var w = (tilesWide + 2) * density + 1;
        var h = (tilesHigh + 2) * density + 1;
        size = w;
        var field = new float[w * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                field[y * w + x] = Value(x - density, y - density, density, tilesWide, tilesHigh);
        return field;
    }

    /// <summary>FUN_1803e8e20: across a cell, from the near side's neighbour value to 1 at the middle.</summary>
    private static float Edge(float coord, float lo, float hi, int d)
    {
        var f4 = (float)d * 0.5f + 0.25f;
        float t, nb;
        if (coord < (float)(d + 1) * 0.5f)
        {
            t = coord - 2f;
            nb = lo;
        }
        else
        {
            t = ((float)d - coord) - 2f;
            nb = hi;
        }
        t = !(0f <= t) ? 0f : 5000f < t ? 5000f : t;
        return t / f4 * (1f - nb) + nb;
    }

    public static float Value(int px, int py, int d, int w, int h) => Value(px, py, d, w, h, null);

    /// <param name="valid">masked tiles: whether a sub-tile (cell x, cell y in this map's rows) is valid; null = every
    /// cell of the tile. A pixel of an invalid cell is 0, and the neighbour flags are the neighbours' validity.</param>
    public static float Value(int px, int py, int d, int w, int h, Func<int, int, bool>? valid)
    {
        if (!(px >= 0 && px < d * w && py >= 0 && py < d * h)) return 0f;
        int ix = px / d, iy = py / d;
        var masked = valid is not null;
        valid ??= (cx, cy) => cx >= 0 && cy >= 0 && cx < w && cy < h;
        if (!valid(ix, iy)) return 0f;
        float V(int cx, int cy) => valid(cx, cy) ? 1f : 0f;
        float u = V(ix, iy - 1), dn = V(ix, iy + 1), l = V(ix - 1, iy), r = V(ix + 1, iy);
        float tl = V(ix - 1, iy - 1), tr = V(ix + 1, iy - 1);
        float bl = V(ix - 1, iy + 1), br = V(ix + 1, iy + 1);
        // masked tiles: BOB applies only the last four corner rules (river/junction2_a: meshes identical to BOB)
        if (!masked)
        {
            if (tl == 0f && l == 1f && u == 1f) tl = 1f;
            if (bl == 0f && l == 1f && dn == 1f) bl = 1f;
            if (tr == 0f && r == 1f && u == 1f) tr = 1f;
            if (br == 0f && r == 1f && dn == 1f) br = 1f;
        }
        // These six can only act next to a masked-out sub-tile (on an unmasked tile l, r, u, dn are 0 only on the tile
        // border, where the diagonals are 0 too); BOB's masked tiles match without them.
        if (!masked)
        {
            if (l == 1f && u == 1f && tr == 1f && r == 0f) r = 1f;
            else if (r == 1f && u == 1f && tl == 1f) { if (l == 0f) l = 1f; }
            else if (l == 0f && ix > 0 && (tl == 1f || bl == 1f)) l = 1f;
            if (r == 0f && ix < w - 1 && (tr == 1f || br == 1f)) r = 1f;
            if (u == 0f && iy > 0 && (tl == 1f || tr == 1f)) u = 1f;
            if (dn == 0f && iy < h - 1 && (bl == 1f || br == 1f)) dn = 1f;
        }
        {
            if (tl == 0f && l != u) tl = 1f;
            if (bl == 0f && l != dn) bl = 1f;
            if (tr == 0f && r != u) tr = 1f;
            if (br == 0f && r != dn) br = 1f;
        }
        float lx = px - ix * d, ly = py - iy * d;
        var a = Edge(lx, bl, br, d);
        var b = Edge(lx, tl, tr, d);
        var c = Edge(ly, b, a, d);
        var dv = Edge(lx, l, r, d);
        var ev = Edge(ly, u, dn, d);
        var v = c * (dv * ev);
        var p = MathF.Pow(2.71828175f, v * v * -4.40999937f);
        return (1f - p) * 1.01230478f;
    }
}
