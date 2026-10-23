using Atlas3K.Formats.Maps;

namespace Atlas3K.Core.Editing;

public enum PainterHeightTarget { Land, Sea }

/// <summary>
/// The terrain painter's height brush on the land or the sea-surface raster, through the scene editor's
/// <see cref="KitHeightBrush"/> (which adds Set-to-value). Like the other painter brushes it works in lf pixels; the sea
/// raster is half resolution (<see cref="TerrainData.SeaAt"/>), so centre and radius are scaled to it.
/// </summary>
public sealed class RasterHeightBrush : TerrainBrush
{
    public KitHeightBrush Inner { get; } = new();
    public PainterHeightTarget Target { get; set; } = PainterHeightTarget.Sea;
    public KitHeightMode Mode { get => Inner.Mode; set => Inner.Mode = value; }
    /// <summary>Target of Set-to-value (raw u16).</summary>
    public ushort Value { get => Inner.Value; set => Inner.Value = value; }

    private double _sx = 1, _sy = 1;
    private int _w, _h;

    public override string Name => $"{Target}: {Inner.Name}";

    public static Raster<ushort> RasterOf(TerrainData terrain, PainterHeightTarget target) =>
        target == PainterHeightTarget.Sea ? terrain.SeaHeight : terrain.Height;

    public override void Begin(TerrainData terrain, double mx, double my)
    {
        base.Begin(terrain, mx, my);
        var raster = RasterOf(terrain, Target);
        _sx = (double)raster.Width / terrain.Width;
        _sy = (double)raster.Height / terrain.HeightPx;
        (_w, _h) = (terrain.Width, terrain.HeightPx);
        Inner.Radius = Math.Max(0.5, Radius * _sx);
        Inner.Strength = Strength;
        Inner.Softness = Softness;
        Inner.Begin(raster, mx * _sx, my * _sy);
    }

    /// <returns>The changed area in lf pixels.</returns>
    public override PixelRect Dab(double mx, double my)
    {
        var r = Inner.Dab(mx * _sx, my * _sy);
        if (r.IsEmpty) return r;
        return new PixelRect(Math.Max(0, (int)Math.Floor(r.X0 / _sx)), Math.Max(0, (int)Math.Floor(r.Y0 / _sy)),
                             Math.Min(_w - 1, (int)Math.Ceiling((r.X1 + 1) / _sx) - 1), Math.Min(_h - 1, (int)Math.Ceiling((r.Y1 + 1) / _sy) - 1));
    }

    public override IUndoable? End() => Inner.End();
}
