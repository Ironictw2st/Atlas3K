using SkiaSharp;

namespace Atlas3K.Core.Campaign.AiPathfinding;

/// <summary>PNG of one or more routes over a crop of the campaign tile_map.png (2×2 px per hex, row 0 at the
/// bottom), each step coloured by its kind (road red, terrain yellow, bridge cyan, beach blue, slot white).</summary>
public static class RouteRenderer
{
    public sealed record Layer(string Name, RouteFinder.Route Route, bool Dashed = false);

    public static readonly Dictionary<RouteFinder.StepKind, SKColor> Colours = new()
    {
        [RouteFinder.StepKind.Road] = new SKColor(0xFF, 0x20, 0x20),
        [RouteFinder.StepKind.Terrain] = new SKColor(0xFF, 0xE0, 0x00),
        [RouteFinder.StepKind.Bridge] = new SKColor(0x00, 0xE0, 0xFF),
        [RouteFinder.StepKind.Beach] = new SKColor(0x30, 0x60, 0xFF),
        [RouteFinder.StepKind.Slot] = SKColors.White,
    };

    /// <summary>Box (x0, x1, y0, y1) in hexes around the routes and marks, with a margin.</summary>
    public static (int X0, int X1, int Y0, int Y1) Box(int width, IEnumerable<Layer> layers, IEnumerable<int> marks, int margin = 12)
    {
        var hexes = layers.SelectMany(l => l.Route.Steps.SelectMany(s => new[] { s.From, s.To })).Concat(marks).ToList();
        if (hexes.Count == 0) return (0, 1, 0, 1);
        int x0 = hexes.Min(h => h % width), x1 = hexes.Max(h => h % width), y0 = hexes.Min(h => h / width), y1 = hexes.Max(h => h / width);
        return (Math.Max(0, x0 - margin), x1 + margin, Math.Max(0, y0 - margin), y1 + margin);
    }

    public static void Write(string outPng, string? tileMapPng, int width, int height, (int X0, int X1, int Y0, int Y1) box,
                             IReadOnlyList<Layer> layers, IReadOnlyList<(string Label, int Hex)> labels, int scale = 4)
    {
        var (x0, x1, y0, y1) = box;
        x1 = Math.Min(x1, width); y1 = Math.Min(y1, height);
        int pw = (x1 - x0) * 2 * scale, ph = (y1 - y0) * 2 * scale;
        using var bmp = new SKBitmap(pw, ph);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(new SKColor(0x60, 0x60, 0x60));
        if (tileMapPng is not null && File.Exists(tileMapPng))
        {
            using var tm = SKBitmap.Decode(tileMapPng);
            var src = new SKRect(2 * x0, tm.Height - 2 * y1, 2 * x1, tm.Height - 2 * y0);
            using var img = SKImage.FromBitmap(tm);
            canvas.DrawImage(img, src, new SKRect(0, 0, pw, ph), new SKSamplingOptions(SKFilterMode.Nearest), null);
        }
        // hex (x, y) centre in output pixels: tile map px column 2x+1, row from the bottom 2y+(x&1)+1
        SKPoint P(int h)
        {
            int x = h % width, y = h / width;
            return new SKPoint((2 * (x - x0) + 1) * scale, ph - (2 * (y - y0) + (x & 1) + 1) * scale);
        }
        using var font = new SKFont(SKTypeface.Default, 4.5f * scale);
        using var black = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        using var box2 = new SKPaint { Color = new SKColor(255, 255, 255, 220) };
        for (var li = 0; li < layers.Count; li++)
        {
            var layer = layers[li];
            using var pen = new SKPaint { StrokeWidth = (li == 0 ? 2.2f : 1.6f) * scale, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round };
            if (layer.Dashed) pen.PathEffect = SKPathEffect.CreateDash([3f * scale, 2f * scale], 0);
            foreach (var s in layer.Route.Steps)
            {
                pen.Color = Colours[s.Kind];
                canvas.DrawLine(P(s.From), P(s.To), pen);
            }
            if (layer.Route.Steps.Count == 0) continue;
            var mid = P(layer.Route.Steps[layer.Route.Steps.Count / 2].To);
            var text = $"{layer.Name}: cost {layer.Route.Total}";
            var tw = font.MeasureText(text);
            var mx = Math.Min(mid.X + 3 * scale, Math.Max(0, pw - tw - 3 * scale));
            canvas.DrawRect(mx, mid.Y - 6 * scale, tw + 2 * scale, 8 * scale, box2);
            canvas.DrawText(text, mx + scale, mid.Y, font, black);
        }
        using var lab = new SKPaint { Color = new SKColor(255, 255, 200, 230) };
        foreach (var (label, hex) in labels)
        {
            var p = P(hex);
            var tw = font.MeasureText(label);
            var lx = Math.Clamp(p.X - tw / 2, scale, Math.Max(scale, pw - tw - 2 * scale));
            canvas.DrawRect(lx - scale, p.Y - 14 * scale, tw + 2 * scale, 8 * scale, lab);
            canvas.DrawText(label, lx, p.Y - 8 * scale, font, black);
        }
        var ly = ph - 4 * scale;
        foreach (var (kind, col) in Colours.Reverse())
        {
            using var sw = new SKPaint { Color = col };
            canvas.DrawRect(3 * scale, ly - 6 * scale, 10 * scale, 5 * scale, sw);
            canvas.DrawRect(15 * scale, ly - 7 * scale, font.MeasureText(kind.ToString()) + 2 * scale, 8 * scale, box2);
            canvas.DrawText(kind.ToString(), 16 * scale, ly - scale, font, black);
            ly -= 9 * scale;
        }
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 90);
        using var fs = File.Create(outPng);
        data.SaveTo(fs);
    }
}
