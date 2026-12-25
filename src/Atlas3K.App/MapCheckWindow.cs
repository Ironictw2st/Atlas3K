using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Atlas3K.Core;
using Atlas3K.Core.Audit;
using Microsoft.Win32;

namespace Atlas3K.App;

/// <summary>
/// Checks map.hex with the rules of <see cref="MapCheck"/>: the list on the left, the selected rule's places on the map on
/// the right. A repair is shown first and written on Apply, through the file's journal, so "Undo last repair" takes it back.
/// </summary>
public sealed class MapCheckWindow : Window
{
    private const int MostPlaces = 20_000;

    private sealed record Row(MapCheck.Finding Finding, Brush Colour, bool Intended)
    {
        public string Code => Finding.Code;
        public string Level => Intended ? "Intended" : Finding.Level.ToString();
        public string Count => Finding.Count == 0 ? "" : Finding.Count.ToString("N0");
        public string Name => Finding.Name;
        public string Change { get; init; } = "";
        public string Repair => !Finding.CanFix ? "" : Finding.InFixAll ? "yes" : "on its own";
    }

    /// <summary>A repair worked out but not written yet.</summary>
    private sealed record Preview(LogicMap Map, string Summary, int Painted, List<(int Cell, string Note)> Changes, string Effect);

    private sealed record Place(int Cell, int Col, int Hex, string Note);

    private readonly ProjectPaths _paths;
    private readonly TextBox _path = new() { VerticalContentAlignment = VerticalAlignment.Center };
    private readonly DataGrid _rules = Grid(("Code", nameof(Row.Code), 48), ("Result", nameof(Row.Level), 64), ("Places", nameof(Row.Count), 56),
        ("Change", nameof(Row.Change), 62), ("Problem", nameof(Row.Name), 270), ("Repair", nameof(Row.Repair), 74));
    private readonly DataGrid _places = Grid(("Column", nameof(Place.Col), 64), ("Row", nameof(Place.Hex), 64), ("Note", nameof(Place.Note), 380));
    private readonly TextBlock _info = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 2, 8), Text = "Press Check." };
    private readonly TextBlock _status = new() { Margin = new Thickness(10, 4, 10, 6), Foreground = Theme.Brush("DimText") };
    private readonly CheckBox _showPassed = new() { Content = "Show passed rules", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private readonly CheckBox _showIntended = new() { Content = "Show intended", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private readonly HexPicture _picture = new();
    private readonly Button _check, _browse, _fixAll, _fixOne, _undo, _report, _intend, _apply, _cancel;
    private readonly StackPanel _previewBar;
    private Preview? _preview;
    private MapCheckHistory.Changes _changes = MapCheckHistory.Changes.None;
    private readonly TextBox _go = new() { Width = 90, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Go to a hex: column,row (Enter)" };
    private readonly Button _toTiles, _build;
    private MapHexEditor? _file;
    private IReadOnlyList<MapCheck.Finding> _found = [], _intended = [];
    private bool _busy;

    public MapCheckWindow(ProjectPaths paths, string? hex = null)
    {
        _paths = paths;
        Title = AppInfo.Title($"Map check — {paths.MapName}");
        Width = 1400;
        Height = 860;
        Background = Theme.Brush("Bg");
        Foreground = Theme.Brush("Text");
        _path.Text = hex ?? MapHexEditor.KitPath(paths);

        _check = Theme.IconButton(Theme.Glyph.Play, "Check", async (_, _) => await CheckAsync(), "Read this map.hex and run every rule. Changes nothing");
        _browse = Theme.IconButton(Theme.Glyph.Open, "Browse…", async (_, _) => await BrowseAsync(), "Check another map.hex");
        _fixAll = Theme.IconButton(Theme.Glyph.Build, "Repair all", async (_, _) => await RepairAsync(null),
            "Show what every repair marked \"yes\" would change. Those marked \"on its own\" need a look first");
        _fixOne = Theme.IconButton(Theme.Glyph.Build, "Repair selected", async (_, _) =>
        {
            if (_rules.SelectedItem is Row r) await RepairAsync(r.Code);
        }, "Show what the selected rule's repair would change");
        _undo = Theme.IconButton(Theme.Glyph.Cancelled, "Undo last repair", async (_, _) => await UndoAsync(), "Put back the map.hex from before the last repair");
        _report = Theme.IconButton(Theme.Glyph.Copy, "Export list…", (_, _) => Export(), "Save the problems and their hexes as a table (.csv)");
        _intend = Theme.IconButton(Theme.Glyph.Check, "Mark as intended", (_, _) => Intend(),
            "Take the places selected in the list below (none selected: all of them) out of the check. \"Repair all\" then leaves this rule alone");
        _apply = Theme.IconButton(Theme.Glyph.Check, "Apply", async (_, _) => await ApplyAsync(), "Write the repaired map.hex", (Style)FindResource("AccentButton"));
        _cancel = Theme.IconButton(Theme.Glyph.Cancelled, "Cancel", (_, _) => { _preview = null; ShowFound(); }, "Leave map.hex as it is");
        _toTiles = Theme.IconButton(Theme.Glyph.Map, "Show in tile map", async (_, _) => { if (_picture.Current is { } c) await CampaignTileWindow.ShowAtAsync(_paths, c.Col, c.Row); },
            "Open the tile map at the hex ringed in white");
        _build = Theme.IconButton(Theme.Glyph.Play, "Open Build", (_, _) => BuildWindow.Show(this, _paths).TickOnly(["lookup", "hlp_spd"]),
            "Open the Build window with the steps that read map.hex's files ticked (lookup, hlp_spd)");
        _build.Visibility = Visibility.Collapsed;
        _previewBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8), Children = { _apply, _cancel } };
        _places.SelectionMode = DataGridSelectionMode.Extended;
        Content = Layout();
        Buttons();

        _showPassed.Click += (_, _) => Fill();
        _showIntended.Click += (_, _) => Fill();
        _path.TextChanged += (_, _) => Buttons();
        _rules.SelectionChanged += (_, _) => ShowSelected();
        _places.SelectionChanged += (_, _) => { if (!_picking && _places.SelectedItem is Place p) _picture.Go(p.Cell); };
        _picture.Clicked += PlaceAt;
        _picture.CurrentChanged += Buttons;
        _go.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) GoTo(); };
        _picture.Hover += text => { if (!_busy) _status.Text = text; };
        Closing += (_, e) =>
        {
            if (!_busy) return;
            e.Cancel = true;
            _status.Text = "Still working: close the window when it is done.";
        };
        Placement.Track(this, "mapcheck");
        Walkthrough.Enable(this, "mapcheck");
        InputBindings.Add(new System.Windows.Input.KeyBinding(new RelayCommand(() => Walkthrough.Start(this)), System.Windows.Input.Key.F1, System.Windows.Input.ModifierKeys.None));
    }

    private DockPanel Layout()
    {
        var file = new DockPanel { Margin = new Thickness(10, 10, 10, 6) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0), Children = { _browse, _check } };
        DockPanel.SetDock(buttons, Dock.Right);
        file.Children.Add(buttons);
        file.Children.Add(_path);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 10, 8), Children = { _fixAll, _fixOne, _undo, _intend, _report, _build, _showPassed, _showIntended } }.Spot("mapcheck.tools");
        var goBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6),
            Children = { new TextBlock { Text = "Go to hex", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) }, _go, _toTiles } }.Spot("mapcheck.go");
        _toTiles.Margin = new Thickness(8, 0, 0, 0);
        var mapSide = new DockPanel();
        DockPanel.SetDock(goBar, Dock.Top);
        mapSide.Children.Add(goBar);
        mapSide.Children.Add(_picture.Spot("mapcheck.map"));
        _rules.Spot("mapcheck.rules");
        _places.Spot("mapcheck.places");

        var style = new Style(typeof(DataGridCell), (Style)FindResource(typeof(DataGridCell)));
        style.Setters.Add(new Setter(ForegroundProperty, new Binding(nameof(Row.Colour))));
        _rules.CellStyle = style;
        var left = new Grid();
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star) });
        System.Windows.Controls.Grid.SetRow(_info, 1);
        System.Windows.Controls.Grid.SetRow(_previewBar, 2);
        System.Windows.Controls.Grid.SetRow(_places, 3);
        left.Children.Add(_previewBar);
        left.Children.Add(_rules);
        left.Children.Add(_info);
        left.Children.Add(_places);

        var body = new Grid { Margin = new Thickness(10, 0, 10, 0) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(590) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        var splitter = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent };
        System.Windows.Controls.Grid.SetColumn(splitter, 1);
        System.Windows.Controls.Grid.SetColumn(mapSide, 2);
        body.Children.Add(left);
        body.Children.Add(splitter);
        body.Children.Add(mapSide);

        var root = new DockPanel { Background = Theme.Brush("Bg") };
        DockPanel.SetDock(file, Dock.Top);
        DockPanel.SetDock(tools, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(file);
        root.Children.Add(tools);
        root.Children.Add(_status);
        root.Children.Add(body);
        return root;
    }

    private static DataGrid Grid(params (string Header, string Path, double Width)[] columns)
    {
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, HeadersVisibility = DataGridHeadersVisibility.Column, SelectionMode = DataGridSelectionMode.Single,
            CanUserAddRows = false, CanUserResizeRows = false, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
        };
        foreach (var (header, path, width) in columns)
            grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(path) { Mode = BindingMode.OneTime }, Width = width });
        return grid;
    }

    private void Buttons()
    {
        // a path typed but not checked yet is another file: the list and the repairs are still the old one's
        var ready = !_busy && _preview is null && _file is not null && _file.Path.Equals(FullPath(), StringComparison.OrdinalIgnoreCase);
        foreach (UIElement e in new UIElement[] { _check, _browse, _path, _rules, _showPassed, _showIntended }) e.IsEnabled = !_busy && _preview is null;
        _previewBar.Visibility = _preview is null ? Visibility.Collapsed : Visibility.Visible;
        _previewBar.IsEnabled = !_busy;
        _intend.IsEnabled = ready && _rules.SelectedItem is Row { Finding.Count: > 0 };
        _intend.ToolTip = _rules.SelectedItem is Row { Intended: true } ? "Put the selected places (none selected: all of them) back into the check"
            : "Take the places selected in the list below (none selected: all of them) out of the check. \"Repair all\" then leaves this rule alone";
        _fixAll.IsEnabled = ready && _found.Any(f => f.InFixAll);
        _fixOne.IsEnabled = ready && _rules.SelectedItem is Row { Finding.CanFix: true };
        _undo.IsEnabled = ready && _file!.Journal.Top > 0;
        _report.IsEnabled = ready;
        _toTiles.IsEnabled = _picture.Current is not null;
        _go.IsEnabled = _file is not null;
    }

    // ---------------------------------------------------------------- check and repair

    private string FullPath()
    {
        var text = _path.Text.Trim().Trim('"');
        try { return Path.GetFullPath(text); }
        catch (ArgumentException) { return text; }
    }

    public Task CheckAsync()
    {
        var path = FullPath();
        return WorkAsync("Checking…", () => { _file = new MapHexEditor(_paths, path); return ""; });
    }

    private async Task BrowseAsync()
    {
        var folder = Path.GetDirectoryName(_path.Text);
        var dialog = new OpenFileDialog { Filter = "map.hex|*.hex|All files|*.*", Title = "Choose a map.hex", InitialDirectory = Directory.Exists(folder) ? folder : "" };
        if (dialog.ShowDialog(this) != true) return;
        _path.Text = dialog.FileName;
        await CheckAsync();
    }

    /// <summary>Works out one rule's repair (null: all of them) on a copy and shows it. Nothing is written.</summary>
    private async Task RepairAsync(string? code)
    {
        Preview? preview = null;
        await WorkAsync("Working out the repair…", () =>
        {
            var file = _file!;
            var (map, result) = file.TryRepair(code is null ? null : [code]);
            if (result.Repairs.Count == 0) return "Nothing to repair: what is left needs a change by hand.";
            var (before, after) = (file.Check().Open, file.Check(map).Open);
            preview = new Preview(map, string.Join(", ", result.Repairs.Select(r => $"{r.Code} ×{r.Count:N0}")), result.Painted.Count, map.ChangesSince(file.Map),
                $"Errors {Number(before, MapCheck.Level.Error)} → {Number(after, MapCheck.Level.Error)}, warnings {Number(before, MapCheck.Level.Warning)} → {Number(after, MapCheck.Level.Warning)}.");
            return "";
        });
        if (preview is null) return;
        _preview = preview;
        _picture.Show(preview.Map);
        _picture.Mark(preview.Changes.Select(c => c.Cell).ToList());
        _places.ItemsSource = preview.Changes.Take(MostPlaces).Select(c => new Place(c.Cell, c.Cell % preview.Map.W, c.Cell / preview.Map.W, c.Note)).ToList();
        _info.Text = $"The repair would change {preview.Changes.Count:N0} hexes: {preview.Summary}.\n{preview.Effect}" +
                     (preview.Painted > 0 ? $"\n{preview.Painted:N0} of them change between land, sea, coast or river: the tile map has to follow there." : "") +
                     "\nThe changes are listed below and ringed on the map. Nothing is written yet.";
        _status.Text = "Look at the repair, then press Apply or Cancel.";
        Buttons();
    }

    private Task ApplyAsync()
    {
        if (_preview is not { } preview) return Task.CompletedTask;
        return WorkAsync("Writing…", () =>
        {
            _file!.Save("Map check: " + preview.Summary, preview.Map);
            return $"Repaired {preview.Summary}.\n" +
                   (preview.Painted > 0 ? "The tile map has to follow: open it, Errors tab, filter \"Differences from map.hex\", then Use map.hex.\n" : "") +
                   "Open the map again if CAIME has it open. " + Rebuild;
        }, written: true);
    }

    private Task UndoAsync() => WorkAsync("Undoing…", () => _file!.Undo() is { } entry ? $"Undone: {entry.Label}" : "Nothing to undo.", written: true);

    /// <summary>Does the work and checks the map again, off the UI thread; then shows the result, with the work's message.</summary>
    private async Task WorkAsync(string status, Func<string> work, bool written = false)
    {
        if (_busy) return;
        _busy = true;
        _preview = null;
        Buttons();
        _status.Text = status;
        var selected = (_rules.SelectedItem as Row)?.Code;
        try
        {
            var (message, found) = await Task.Run(() =>
            {
                var m = work();
                var check = _file!.Check();
                _changes = _file.Compare(check);
                return (m, check);
            });
            (_found, _intended) = found;
            ShowFound(selected);
            if (message.Length > 0) _info.Text = message;
            if (written) _build.Visibility = Visibility.Visible;
        }
        catch (Exception e)
        {
            _status.Text = e.Message;
            ErrorDialog.Show(this, "The map check failed.", e);
        }
        finally
        {
            _busy = false;
            Buttons();
        }
    }

    /// <summary>Shows the map as it is on disk and what was found on it.</summary>
    private void ShowFound(string? select = null)
    {
        var map = _file!.Map;
        _picture.Show(map);
        Fill(select);
        var intended = _intended.Sum(f => f.Count);
        _status.Text = $"{map.MapName}, {map.W} × {map.H} hexes: {Number(_found, MapCheck.Level.Error)} errors, {Number(_found, MapCheck.Level.Warning)} warnings, " +
                       $"{Number(_found, MapCheck.Level.Passed)} rules passed{(_changes.Any ? $"; since the last version {_changes.NewCount:N0} new, {_changes.SolvedCount:N0} solved" : "")}{(intended > 0 ? $", {intended:N0} places marked as intended" : "")}";
    }

    private static int Number(IReadOnlyList<MapCheck.Finding> found, MapCheck.Level level) => found.Count(f => f.Level == level);

    // ---------------------------------------------------------------- lists

    private void Fill(string? select = null)
    {
        select ??= (_rules.SelectedItem as Row)?.Code;
        var wasIntended = _rules.SelectedItem is Row { Intended: true };
        var rows = _found.Where(f => _showPassed.IsChecked == true || f.Count > 0).OrderByDescending(f => f.Level).Select(f => new Row(f, Theme.Brush(f.Level switch
        {
            MapCheck.Level.Error => "Error", MapCheck.Level.Warning => "Warn", _ => "DimText",
        }), false) { Change = ChangeOf(f.Code) }).ToList();
        if (_showIntended.IsChecked == true) rows.AddRange(_intended.Select(f => new Row(f, Theme.Brush("DimText"), true)));
        _rules.ItemsSource = rows;
        _rules.SelectedItem = rows.FirstOrDefault(r => r.Code == select && r.Intended == wasIntended) ?? rows.FirstOrDefault(r => r.Code == select) ?? rows.FirstOrDefault();
        if (rows.Count == 0) _info.Text = "No problems found.";
        ShowSelected();
    }

    private string ChangeOf(string code)
    {
        var (added, solved) = (_changes.New.GetValueOrDefault(code)?.Count ?? 0, _changes.Solved.GetValueOrDefault(code));
        return (added > 0 ? $"+{added:N0} " : "") + (solved > 0 ? $"−{solved:N0}" : "");
    }

    /// <summary>What has to be built again after map.hex changed.</summary>
    internal const string Rebuild = "Build again: pathfinding, map data, trade routes and lookup in CAIME, then the steps lookup and hlp_spd here, then the startpos.";

    /// <summary>Opens the check of the map's map.hex (or brings its window up) at a hex.</summary>
    public static async Task ShowAtAsync(ProjectPaths paths, int col, int row)
    {
        var hex = MapHexEditor.KitPath(paths);
        var window = Application.Current.Windows.OfType<MapCheckWindow>().FirstOrDefault(w => w._file?.Path.Equals(Path.GetFullPath(hex), StringComparison.OrdinalIgnoreCase) == true);
        if (window is null)
        {
            (window = new MapCheckWindow(paths)).Show();
            await window.CheckAsync();
        }
        else window.Activate();
        if (window._file is not { } file || col >= file.Map.W || row >= file.Map.H) return;
        window.PlaceAt(row * file.Map.W + col);
        window._picture.Go(row * file.Map.W + col);
    }

    private void GoTo()
    {
        var parts = _go.Text.Trim(' ', '[', ']').Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries);
        if (_file is not { Map: var map } || parts.Length != 2 || !int.TryParse(parts[0], out var c) || !int.TryParse(parts[1], out var r) || c < 0 || r < 0 || c >= map.W || r >= map.H)
        {
            _status.Text = "Type a hex as column,row, for example 415,234.";
            return;
        }
        _picture.Go(r * map.W + c);
    }

    /// <summary>Selects the place at (or right next to) a hex: of the selected rule if it has one there, else of any rule.</summary>
    private void PlaceAt(int cell)
    {
        if (_file is null || _busy) return;
        var near = Enumerable.Range(0, 6).Select(d => _file.Map.Nb[cell * 6 + d]).Prepend(cell).Where(i => i >= 0).ToList();
        if (Select() || _preview is not null) return;
        foreach (var row in _rules.Items.OfType<Row>().OrderByDescending(r => r.Finding.At.Any(a => a.Cell == cell)))
            if (row.Finding.At.Any(a => near.Contains(a.Cell)))
            {
                _rules.SelectedItem = row;
                _rules.ScrollIntoView(row);
                Select();
                return;
            }
        _picture.SetCurrent(cell);

        bool Select()
        {
            foreach (var i in near)
                if (_places.Items.OfType<Place>().FirstOrDefault(p => p.Cell == i) is { } place)
                {
                    _picking = true;
                    _places.SelectedItem = place;
                    _picking = false;
                    _places.ScrollIntoView(place);
                    _picture.SetCurrent(i);
                    return true;
                }
            return false;
        }
    }

    private bool _picking;      // a place chosen on the map: do not move the map under the mouse

    private void Intend()
    {
        if (_rules.SelectedItem is not Row { Finding: var f, Intended: var marked } || _file is null) return;
        var cells = _places.SelectedItems.OfType<Place>().Select(p => p.Cell).ToList();
        if (cells.Count == 0) cells = f.At.Select(a => a.Cell).ToList();
        try { _file.Intended.Set(f.Code, cells, _file.Map.W, !marked); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ErrorDialog.Show(this, "The mark was not saved.", e); return; }
        _ = WorkAsync("Checking…", () => "");
    }

    private void ShowSelected()
    {
        Buttons();
        if (_rules.SelectedItem is not Row { Finding: var f } || _file is null)
        {
            _places.ItemsSource = null;
            _picture.Mark([]);
            return;
        }
        _info.Text = $"{f.Code}  {f.Name}{(f.Detail.Length > 0 ? $" ({f.Detail})" : "")}\n" + (f.Count == 0 ? "Passed." : $"In game: {f.Effect}\nWhat to do: {f.HowTo}");
        _places.ItemsSource = f.At.Take(MostPlaces).Select(a => new Place(a.Cell, a.Cell % _file.Map.W, a.Cell / _file.Map.W, _changes.New.GetValueOrDefault(f.Code)?.Contains(a.Cell) == true ? (a.Note.Length > 0 ? "new: " + a.Note : "new") : a.Note)).ToList();
        _picture.Mark(f.At.Select(a => a.Cell).ToList());
    }

    private void Export()
    {
        var map = _file!.Map;
        var dialog = new SaveFileDialog { Filter = "Table (*.csv)|*.csv", FileName = $"{map.MapName}_map_check.csv", Title = "Export the list" };
        if (dialog.ShowDialog(this) != true) return;
        var text = new StringBuilder("code,result,problem,in game,what to do,column,row,note\r\n");
        foreach (var f in _found.Where(f => f.Count > 0))
        {
            var start = $"{f.Code},{f.Level},{Quote(f.Name)},{Quote(f.Effect)},{Quote(f.HowTo)}";
            if (f.At.Count == 0) text.Append($"{start},,,{Quote(f.Detail)}\r\n");
            foreach (var (cell, note) in f.At) text.Append($"{start},{cell % map.W},{cell / map.W},{Quote(note)}\r\n");
        }
        try
        {
            File.WriteAllText(dialog.FileName, text.ToString(), new UTF8Encoding(true));
            _status.Text = "Saved " + dialog.FileName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ErrorDialog.Show(this, "The list was not saved.", e); }

        static string Quote(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>Checks the map, then saves a picture of the window.</summary>
    public async Task ShotAsync(string png)
    {
        await CheckAsync();
        await Task.Delay(500);
        var root = (FrameworkElement)Content;
        var dpi = VisualTreeHelper.GetDpi(this);
        var bitmap = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(bitmap) } };
        using var file = File.Create(png);
        encoder.Save(file);
    }

    // ---------------------------------------------------------------- map

    /// <summary>map.hex from above, one pixel per hex (north up): drag to move, wheel to zoom, rings around the marked hexes.</summary>
    private sealed class HexPicture : FrameworkElement
    {
        private static readonly Pen Ring = Frozen(new SolidColorBrush(Color.FromRgb(255, 60, 200)), 1.6), CurrentRing = Frozen(Brushes.White, 2.4);

        private LogicMap? _map;
        private BitmapSource? _bitmap;
        private IReadOnlyList<int> _marks = [];
        private int _current = -1;
        private double _zoom = 1;
        private Point _origin;
        private Point? _drag;

        private Point _down;

        public event Action<string>? Hover;
        public event Action<int>? Clicked;
        public event Action? CurrentChanged;
        public (int Col, int Row)? Current => _map is null || _current < 0 ? null : (_current % _map.W, _current / _map.W);

        public void SetCurrent(int cell)
        {
            _current = cell;
            InvalidateVisual();
            CurrentChanged?.Invoke();
        }

        public HexPicture()
        {
            ClipToBounds = true;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
            SizeChanged += (_, e) => { if (e.PreviousSize.Width == 0) Fit(); };
        }

        public void Show(LogicMap map)
        {
            var sameSize = _map is { } old && old.W == map.W && old.H == map.H;
            _map = map;
            var pixels = new int[map.N];
            for (var i = 0; i < map.N; i++) pixels[(map.H - 1 - i / map.W) * map.W + i % map.W] = ColourOf(map, i);
            _bitmap = BitmapSource.Create(map.W, map.H, 96, 96, PixelFormats.Bgr32, null, pixels, map.W * 4);
            _bitmap.Freeze();
            if (!sameSize) Fit();
            InvalidateVisual();
        }

        private static int ColourOf(LogicMap m, int i) =>
            m.Slot[i] == LogicMap.PortSlot ? 0xff9a3c : m.Slot[i] >= 0 ? 0xe8413a : m.Bridge[i] > 0 ? 0xfff07a : m.Road[i] > 0 ? 0xc79a5b : m.River[i] > 0 ? 0x6fb4e8
            : m.Terr[i] switch { LogicMap.Sea => 0x2c5c86, LogicMap.Beach => 0xdccb8f, LogicMap.Cliff => 0x8a7f76, _ => m.Imp[i] > 0 ? 0x4c5247 : 0x7f9a62 };

        public void Mark(IReadOnlyList<int> cells)
        {
            _marks = cells;
            SetCurrent(-1);
        }

        /// <summary>Centres a hex.</summary>
        public void Go(int cell)
        {
            if (_map is null) return;
            SetCurrent(cell);
            _zoom = Math.Max(_zoom, 8);
            _origin = default;
            var p = At(cell);
            _origin = new Point(ActualWidth / 2 - p.X, ActualHeight / 2 - p.Y);
            InvalidateVisual();
        }

        private void Fit()
        {
            if (_map is null || ActualWidth < 1) return;
            _zoom = Math.Min(ActualWidth / _map.W, ActualHeight / _map.H);
            _origin = new Point((ActualWidth - _map.W * _zoom) / 2, (ActualHeight - _map.H * _zoom) / 2);
            InvalidateVisual();
        }

        private Point At(int cell) => new(_origin.X + (cell % _map!.W + 0.5) * _zoom, _origin.Y + (_map.H - cell / _map.W - 0.5) * _zoom);

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(RenderSize));
            if (_map is null || _bitmap is null) return;
            dc.DrawImage(_bitmap, new Rect(_origin.X, _origin.Y, _map.W * _zoom, _map.H * _zoom));
            var radius = Math.Max(4, _zoom * 1.1);
            var view = new Rect(-radius, -radius, ActualWidth + 2 * radius, ActualHeight + 2 * radius);
            var drawn = new HashSet<(int, int)>();        // one ring per 3 pixels is enough
            foreach (var cell in _marks)
            {
                var p = At(cell);
                if (view.Contains(p) && drawn.Add(((int)p.X / 3, (int)p.Y / 3))) dc.DrawEllipse(null, Ring, p, radius, radius);
                if (drawn.Count > 6000) break;
            }
            if (_current >= 0) dc.DrawEllipse(null, CurrentRing, At(_current), radius + 5, radius + 5);
        }

        protected override void OnMouseWheel(System.Windows.Input.MouseWheelEventArgs e)
        {
            var p = e.GetPosition(this);
            var factor = e.Delta > 0 ? 1.25 : 0.8;
            if (_zoom * factor is < 0.1 or > 60) return;
            _origin = new Point(p.X - (p.X - _origin.X) * factor, p.Y - (p.Y - _origin.Y) * factor);
            _zoom *= factor;
            InvalidateVisual();
        }

        protected override void OnMouseDown(System.Windows.Input.MouseButtonEventArgs e)
        {
            _drag = _down = e.GetPosition(this);
            CaptureMouse();
        }

        protected override void OnMouseUp(System.Windows.Input.MouseButtonEventArgs e)
        {
            _drag = null;
            ReleaseMouseCapture();
            if ((e.GetPosition(this) - _down).Length < 4 && HexAt(_down) is { } cell) Clicked?.Invoke(cell);
        }

        protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
        {
            var p = e.GetPosition(this);
            if (_drag is { } from)
            {
                _origin.Offset(p.X - from.X, p.Y - from.Y);
                _drag = p;
                InvalidateVisual();
                return;
            }
            if (HexAt(p) is { } i) Hover?.Invoke(Describe(_map!, i));
        }

        private int? HexAt(Point p)
        {
            if (_map is null) return null;
            int c = (int)Math.Floor((p.X - _origin.X) / _zoom), r = _map.H - 1 - (int)Math.Floor((p.Y - _origin.Y) / _zoom);
            return c >= 0 && r >= 0 && c < _map.W && r < _map.H ? r * _map.W + c : null;
        }

        private static string Describe(LogicMap m, int i)
        {
            var text = new StringBuilder($"hex [{i % m.W},{i / m.W}]  ").Append(m.Terr[i] switch { LogicMap.Sea => "sea", LogicMap.Beach => "beach", LogicMap.Cliff => "cliff", _ => "land" });
            void Add(bool on, string what) { if (on) text.Append(", ").Append(what); }
            Add(m.Imp[i] > 0, "impassable");
            Add(m.Slot[i] >= 0, m.Slot[i] == LogicMap.PortSlot ? "port" : "town");
            Add(m.Road[i] > 0, "road");
            Add(m.River[i] > 0, "river");
            Add(m.Bridge[i] > 0, "bridge");
            Add(m.Trade[i] > 0, "trade route");
            Add(m.Ground[i] >= 0 && m.Ground[i] < m.Grounds.Count, m.Ground[i] >= 0 && m.Ground[i] < m.Grounds.Count ? m.Grounds[m.Ground[i]] : "");
            return text.Append("   ").Append(m.RegionName(m.Region[i])).ToString();
        }

        private static Pen Frozen(Brush brush, double width)
        {
            var pen = new Pen(brush, width);
            pen.Freeze();
            return pen;
        }
    }
}
