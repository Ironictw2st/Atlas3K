using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Path = System.IO.Path;
using Atlas3K.Core.Editing;
using Atlas3K.Formats.Maps;
using Atlas3K.Formats.Terry;

namespace Atlas3K.App;

/// <summary>
/// Scripted check of the painter's sea-height tools and sessions, in-process: sea raise / set-to-value / Sea level with
/// undo and redo, a land edit, Save (twice, keeping a .bak), Open restoring the saved rasters, then an Assembly Kit
/// export into a test folder and Open from that export. Start with: Atlas3K.App --painter --painter-selftest &lt;out dir&gt;
/// (developer mode). Sessions and the export are written only under &lt;out dir&gt;; the kit is only read.
/// </summary>
public partial class MainWindow
{
    private readonly TaskCompletionSource _loaded = new();

    internal async Task SelfTestAsync(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var steps = new JsonArray();
        var report = new JsonObject { ["map"] = _paths.MapName, ["steps"] = steps };
        void Step(string name, bool ok, string? detail = null) =>
            steps.Add(new JsonObject { ["step"] = name, ["ok"] = ok, ["detail"] = detail, ["status"] = StatusText.Text, ["title"] = Title });
        static string Hash<T>(T[] data) where T : unmanaged =>
            Convert.ToHexString(SHA1.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(data.AsSpan())))[..12];
        try
        {
            await _loaded.Task;
            var t = _terrain!;

            // A low coast: land a little above the water surface with open water 48 px away.
            (int X, int Y)? coast = null;
            var best = double.MaxValue;
            for (var y = 64; y < t.HeightPx - 64; y += 8)
                for (var x = 64; x < t.Width - 64; x += 8)
                {
                    int h = t.Height[x, y], s = t.SeaAt(x, y);
                    if (h <= s || h - s > 600) continue;
                    if (!new[] { (48, 0), (-48, 0), (0, 48), (0, -48) }.Any(d => t.SeaAt(x + d.Item1, y + d.Item2) > t.Height[x + d.Item1, y + d.Item2] + 400)) continue;
                    var dc = Math.Abs(x - t.Width / 2.0) + Math.Abs(y - t.HeightPx / 2.0);
                    if (dc < best) (best, coast) = (dc, (x, y));
                }
            Step("find coast", coast is not null, coast is { } c0 ? $"lf ({c0.X}, {c0.Y}) land {t.Height[c0.X, c0.Y]} sea {t.SeaAt(c0.X, c0.Y)}" : "no low coast");
            if (coast is not var (cx, cy)) return;
            Map.FitTo(cx - 420, cy - 260, cx + 420, cy + 260);
            Map.Focus();
            await Shot(outDir, "p00_loaded");

            void Stroke(double x0, double y0, double x1, double y1)
            {
                var b = Map.ActiveBrush!;
                b.Begin(t, x0, y0);
                for (var i = 0; i <= 8; i++) b.Dab(x0 + (x1 - x0) * i / 8, y0 + (y1 - y0) * i / 8);
                if (b.End() is { } u) Map.Undo.Push(u);
                Map.Invalidate();
            }
            var landHash = Hash(t.Height.Data);
            var seaBefore = Hash(t.SeaHeight.Data);
            var (sx, sy) = (cx * t.SeaHeight.Width / t.Width, cy * t.SeaHeight.Height / t.HeightPx);
            var s0 = t.SeaHeight[sx, sy];

            // sea raise
            TargetSea.IsChecked = true;
            ToolRaise.IsChecked = true;
            RadiusSlider.Value = 40;
            StrengthSlider.Value = 1;
            SoftnessSlider.Value = 0.5;
            Stroke(cx - 10, cy, cx + 10, cy);
            Step("sea raise", t.SeaHeight[sx, sy] > s0 && Hash(t.Height.Data) == landHash && IsDirty && Title.EndsWith(" *"),
                 $"sea ({sx}, {sy}) {s0} -> {t.SeaHeight[sx, sy]}; land unchanged {Hash(t.Height.Data) == landHash}; dirty {IsDirty}");
            var seaRaised = Hash(t.SeaHeight.Data);

            // set to value: flood the low coast 1500 above its water surface
            var flood = (ushort)Math.Min(65535, s0 + 1500);
            SetValueBox.Text = flood.ToString();
            ToolSetValue.IsChecked = true;
            RadiusSlider.Value = 90;
            Stroke(cx - 30, cy, cx + 30, cy);
            var floodedPx = 0;
            for (var y = cy - 60; y <= cy + 60; y++)
                for (var x = cx - 60; x <= cx + 60; x++)
                    if (t.SeaAt(x, y) > t.Height[x, y]) floodedPx++;
            Step("sea set to value", t.SeaHeight[sx, sy] == flood, $"sea ({sx}, {sy}) = {t.SeaHeight[sx, sy]} (want {flood}); {floodedPx} of 14641 px around it under water");
            await Shot(outDir, "p01_sea_flooded");

            // Sea level button: back to 14219 at the centre
            SeaLevel_Click(this, new RoutedEventArgs());
            RadiusSlider.Value = 30;
            Stroke(cx, cy, cx, cy);
            Step("sea level preset", t.SeaHeight[sx, sy] == KitTerrainEditSession.SeaLevel && SetValueBox.Text == "14219" && ToolSetValue.IsChecked == true,
                 $"sea ({sx}, {sy}) = {t.SeaHeight[sx, sy]}");
            var seaEdited = Hash(t.SeaHeight.Data);

            // undo / redo
            Map.Undo.Undo(); Map.Undo.Undo(); Map.Undo.Undo();
            var undone = Hash(t.SeaHeight.Data);
            Map.Undo.Redo();
            var redone1 = Hash(t.SeaHeight.Data);
            Map.Undo.Redo(); Map.Undo.Redo();
            Step("sea undo / redo", undone == seaBefore && redone1 == seaRaised && Hash(t.SeaHeight.Data) == seaEdited,
                 $"undo x3 = original {undone == seaBefore}, redo x1 = raised {redone1 == seaRaised}, redo x3 = edited {Hash(t.SeaHeight.Data) == seaEdited}");

            // land: Raise on the land target still uses the painter's own brush and leaves the sea alone
            TargetLand.IsChecked = true;
            ToolRaise.IsChecked = true;
            RadiusSlider.Value = 40;
            var lx = cx + 200;
            var l0 = t.Height[lx, cy];
            Stroke(lx, cy, lx + 10, cy);
            Step("land raise", t.Height[lx, cy] > l0 && Hash(t.SeaHeight.Data) == seaEdited && Map.ActiveBrush is HeightBrush,
                 $"land ({lx}, {cy}) {l0} -> {t.Height[lx, cy]}; sea unchanged {Hash(t.SeaHeight.Data) == seaEdited}");

            // save, edit, save again (.bak), edit, open
            var session = Path.Combine(outDir, "selftest" + PainterSession.Extension);
            foreach (var f in new[] { session, PainterSession.BackupPath(session) }) File.Delete(f);
            var saved1 = await SaveSessionAsync(session);
            Step("save", saved1 && !IsDirty && !Title.EndsWith(" *") && File.Exists(session), $"{new FileInfo(session).Length:N0} bytes");
            ToolLower.IsChecked = true;
            Stroke(lx, cy + 40, lx + 10, cy + 40);
            Step("dirty after edit", IsDirty && Title.EndsWith(" *"));
            var saved2 = await SaveSessionAsync(session);
            var want = (Land: Hash(_terrain!.Height.Data), Sea: Hash(_terrain.SeaHeight.Data), Group: Hash(_terrain.BlendGroup.Data), Trees: _trees!.TotalInstances);
            Step("save again keeps a backup", saved2 && File.Exists(PainterSession.BackupPath(session)), Path.GetFileName(PainterSession.BackupPath(session)));
            ToolRaise.IsChecked = true;
            Stroke(lx, cy - 40, lx + 10, cy - 40);
            TargetSea.IsChecked = true;
            Stroke(cx, cy, cx + 5, cy);
            var opened = await OpenSessionAsync(session, ask: false);
            var got = (Land: Hash(_terrain!.Height.Data), Sea: Hash(_terrain.SeaHeight.Data), Group: Hash(_terrain.BlendGroup.Data), Trees: _trees!.TotalInstances);
            Step("open restores the save", opened && got == want && !IsDirty && Map.Undo.Count == 0, $"saved {want}, opened {got}");
            Map.FitTo(cx - 420, cy - 260, cx + 420, cy + 260);
            await Shot(outDir, "p02_session_opened");

            // Assembly Kit export into a test folder, then open from that export
            var export = Path.Combine(outDir, "ak_export");
            if (Directory.Exists(export)) Directory.Delete(export, recursive: true);
            var kit = Path.GetFullPath(_paths.AkTerrainDir).TrimEnd('\\');
            if (Path.GetFullPath(export).TrimEnd('\\').Equals(kit, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("test export must not be the kit");
            var terrain = _terrain;
            var result = await Task.Run(() => new Core.Exporters.AkExporter(_paths).Export(terrain, _pending, export));
            var project = TerryProject.Load(Path.Combine(export, _paths.MapName + ".terry"));
            var seaTif = TiffMap.ReadGray16(project.LayerTifPath(project.Find("LowFrequencyHeightSea")!));
            Step("export writes the edited sea", Hash(seaTif.Data) == want.Sea, $"{result.Written.Count} files; sea TIF {Hash(seaTif.Data)} vs painter {want.Sea}");
            ToolRaise.IsChecked = true;
            Stroke(cx, cy, cx + 5, cy);
            var akOpened = await OpenAkAsync(export);
            Step("open from the export", akOpened && Hash(_terrain!.Height.Data) == want.Land && Hash(_terrain.SeaHeight.Data) == want.Sea
                                         && Hash(_terrain.BlendGroup.Data) == want.Group && !IsDirty,
                 $"land {Hash(_terrain!.Height.Data) == want.Land}, sea {Hash(_terrain.SeaHeight.Data) == want.Sea}, textures {Hash(_terrain.BlendGroup.Data) == want.Group}");
            TargetSea.IsChecked = true;
            ToolSetValue.IsChecked = true;
            Map.FitTo(cx - 420, cy - 260, cx + 420, cy + 260);
            await Shot(outDir, "p03_kit_opened_sea_tools");
        }
        catch (Exception ex)
        {
            Step("exception", false, ex.ToString());
        }
        finally
        {
            report["passed"] = steps.All(s => (bool?)s!["ok"] == true);
            await File.WriteAllTextAsync(Path.Combine(outDir, "painter_selftest.json"), report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            _closeAnswered = true; // the test leaves no unsaved work of the user's
            Application.Current.Shutdown();
        }
    }

    private async Task Shot(string dir, string name)
    {
        Map.Invalidate();
        await Task.Delay(500);
        var root = (FrameworkElement)Content;
        var dpi = VisualTreeHelper.GetDpi(this);
        var bmp = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        await using var f = File.Create(Path.Combine(dir, name + ".png"));
        enc.Save(f);
    }
}
