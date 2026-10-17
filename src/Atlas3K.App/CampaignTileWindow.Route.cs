using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using System.Windows.Media;
using Atlas3K.Core.Campaign.AiPathfinding;
using Atlas3K.Formats.Maps;

namespace Atlas3K.App;

/// <summary>
/// Army route overlay: the game's cheapest route between two settlements (or x,y hexes) on the built movement grid
/// (kit working_data pathfinding.ppd + map_data.esf), drawn over the tile map with each step coloured by kind
/// (road red, terrain yellow, bridge cyan, beach blue, slot white). "Roads from map.hex" previews unbuilt road edits:
/// the ppd roads are replaced by the roads CAIME would trace from a map.hex (the kit's, or any staged copy).
/// </summary>
public sealed partial class CampaignTileWindow
{
    private string _routeFrom = "", _routeTo = "";
    private bool _routeRoadsFromHex;
    private string _routeRoadsHex = "";
    private Task? _firstLoad;

    private void ShowRouteDialog()
    {
        var hexPath = Path.Combine(_paths.AkDesignCampaignMapDir, "map.hex");
        var ppdPath = Path.Combine(_paths.AkWorkingCampaignMapDir, "pathfinding.ppd");
        if (!File.Exists(hexPath) || !File.Exists(ppdPath))
        {
            MessageBox.Show(this, $"Needs the map.hex and a built pathfinding.ppd:\n{hexPath}\n{ppdPath}", "Army route");
            return;
        }
        var hex = MapHexFile.Read(hexPath);
        var keys = new SortedSet<string>();
        for (var y = 0; y < hex.Height; y++)
        for (var x = 0; x < hex.Width; x++)
            if (hex.SlotAt(x, y) == 0 && hex.RegionAt(x, y) is { } k) keys.Add(k);
        ComboBox Box(string text) => new() { IsEditable = true, ItemsSource = keys, Text = text, Margin = new Thickness(0, 2, 0, 8), MinWidth = 340 };
        var from = Box(_routeFrom);
        var to = Box(_routeTo);
        var roads = new CheckBox { Content = "Roads from map.hex (preview road edits not built yet)", IsChecked = _routeRoadsFromHex, Foreground = Theme.Brush("Text") };
        var roadsFile = new TextBox { Text = _routeRoadsHex.Length > 0 ? _routeRoadsHex : hexPath, MinWidth = 300, Margin = new Thickness(0, 0, 6, 0) };
        var browse = new Button { Content = "…", Padding = new Thickness(8, 0, 8, 0) };
        browse.Click += (_, _) =>
        {
            var ofd = new Microsoft.Win32.OpenFileDialog { Filter = "map.hex|*.hex|All files|*.*", FileName = roadsFile.Text };
            if (ofd.ShowDialog(this) == true) roadsFile.Text = ofd.FileName;
        };
        var roadsRow = new DockPanel { Margin = new Thickness(20, 4, 0, 0) };
        DockPanel.SetDock(browse, Dock.Right);
        roadsRow.Children.Add(browse);
        roadsRow.Children.Add(roadsFile);
        roadsRow.IsEnabled = roads.IsChecked == true;
        roads.Checked += (_, _) => roadsRow.IsEnabled = true;
        roads.Unchecked += (_, _) => roadsRow.IsEnabled = false;
        var ok = new Button { Content = "Show route", IsDefault = true, Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(10, 3, 10, 3), HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock { Text = "From (region key or x,y)" });
        panel.Children.Add(from);
        panel.Children.Add(new TextBlock { Text = "To (region key or x,y)" });
        panel.Children.Add(to);
        panel.Children.Add(roads);
        panel.Children.Add(roadsRow);
        panel.Children.Add(ok);
        var dlg = new Window
        {
            Title = "Army route", Owner = this, Content = panel, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            Background = Theme.Brush("Bg"), Foreground = Theme.Brush("Text"), WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        ok.Click += (_, _) => dlg.DialogResult = true;
        if (dlg.ShowDialog() != true) return;
        _routeFrom = from.Text.Trim();
        _routeTo = to.Text.Trim();
        _routeRoadsFromHex = roads.IsChecked == true;
        _routeRoadsHex = roadsFile.Text.Trim();
        _ = ComputeRouteAsync(hex, hexPath, ppdPath);
    }

    /// <summary>Automation (--route): the same route as the dialog, optionally with roads from a staged map.hex, then a PNG.</summary>
    public async Task RouteForAutomationAsync(string from, string to, string? roadsHex, string? shot)
    {
        var hexPath = Path.Combine(_paths.AkDesignCampaignMapDir, "map.hex");
        var ppdPath = Path.Combine(_paths.AkWorkingCampaignMapDir, "pathfinding.ppd");
        while (_firstLoad is null) await Task.Delay(100);           // the tile map loads on Loaded; route over the loaded map
        await _firstLoad;
        _routeFrom = from; _routeTo = to;
        _routeRoadsFromHex = roadsHex is not null; _routeRoadsHex = roadsHex ?? "";
        await ComputeRouteAsync(MapHexFile.Read(hexPath), hexPath, ppdPath);
        if (shot is null) return;
        await Task.Delay(1500);                                  // let the view repaint (it renders continuously, so no idle wait)
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
        var root = (FrameworkElement)Content;
        var dpi = VisualTreeHelper.GetDpi(this);
        var bmp = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(shot))!);
        using var f = File.Create(shot);
        enc.Save(f);
    }

    private async Task ComputeRouteAsync(MapHexFile hex, string hexPath, string ppdPath)
    {
        _status.Text = $"Route {_routeFrom} -> {_routeTo}: computing…";
        try
        {
            string a = _routeFrom, b = _routeTo;
            var roadsFromHex = _routeRoadsFromHex;
            var roadsHex = _routeRoadsHex.Length > 0 ? _routeRoadsHex : hexPath;
            var route = await Task.Run(() =>
            {
                HashSet<int> Hexes(string s)
                {
                    if (s.Contains(','))
                    {
                        var v = s.Split(',').Select(int.Parse).ToArray();
                        return [v[1] * hex.Width + v[0]];
                    }
                    var set = new HashSet<int>();
                    for (var y = 0; y < hex.Height; y++)
                    for (var x = 0; x < hex.Width; x++)
                        if (hex.SlotAt(x, y) == 0 && hex.RegionAt(x, y) == s) set.Add(y * hex.Width + x);
                    return set.Count > 0 ? set : throw new ArgumentException($"{s}: no settlement main slot in the map.hex");
                }
                var ppd = PathfindingPpd.Read(ppdPath);
                if (roadsFromHex) RoadTracer.ApplyRoads(ppd, roadsHex == hexPath ? hex : MapHexFile.Read(roadsHex));
                var md = Path.Combine(Path.GetDirectoryName(ppdPath)!, "map_data.esf");
                var regions = File.Exists(md) ? MapDataRegions.Read(md) : null;
                IEnumerable<int>? slots = null;
                if (regions is null)
                {
                    var s = new List<int>();
                    for (var y = 0; y < hex.Height; y++)
                    for (var x = 0; x < hex.Width; x++)
                        if (hex.SlotAt(x, y) >= 0) s.Add(y * hex.Width + x);
                    slots = s;
                }
                return new RouteFinder(new CampaignPathGrid(ppd, regions), slots).Find(Hexes(a), Hexes(b));
            });
            _view.Route.Clear();
            _view.RouteSummary = "";
            if (route is null) { _status.Text = $"Route {a} -> {b}: no path"; _view.InvalidateVisual(); return; }
            var W = hex.Width;
            foreach (var s in route.Steps)
            {
                var c = RouteRenderer.Colours[s.Kind];
                _view.Route.Add((s.From % W, s.From / W, s.To % W, s.To / W, Color.FromRgb(c.Red, c.Green, c.Blue)));
            }
            var kinds = Enum.GetValues<RouteFinder.StepKind>().Where(k => route.Count(k) > 0);
            _status.Text = $"Route {a} -> {b}: cost {route.Total}, {route.Steps.Count} steps — " +
                           string.Join(", ", kinds.Select(k => $"{k.ToString().ToLowerInvariant()} {route.Count(k)} / {route.Cost(k)}")) +
                           (roadsFromHex ? $"  (roads from {Path.GetFileName(roadsHex)})" : "");
            _view.RouteSummary = _status.Text.Replace(" — ", "\n").Replace("  (roads", "\n(roads") +
                                 "\nred road · yellow terrain · cyan bridge · blue beach · white slot";
            var mid = route.Steps.Count > 0 ? route.Steps[route.Steps.Count / 2].To : 0;
            _view.CentreOn(mid % W, mid / W, 6);
            _view.InvalidateVisual();
        }
        catch (Exception e)
        {
            _status.Text = $"Route failed: {e.Message}";
        }
    }
}
