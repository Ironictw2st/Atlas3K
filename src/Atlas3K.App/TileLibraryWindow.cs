using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Atlas3K.App.Viewport3D;
using Atlas3K.Core;
using Atlas3K.Core.Assets;
using Atlas3K.Core.Campaign.Tiles;
using Atlas3K.Core.Campaign.TileMapCheck;
using Atlas3K.Formats.Maps;

namespace Atlas3K.App;

/// <summary>
/// The campaign tile library: every tile of the tile database (by tile set) with a 3D preview of what its compiled
/// folder holds (ground mixed by blend0, bmd props, custom mesh, river water, mask) and its database record (size,
/// mask, variations and texture sets, links). Reads the game packs plus the linked mod packs, like the 3D viewport.
/// </summary>
public sealed class TileLibraryWindow : Window
{
    private readonly ProjectPaths _paths;
    private readonly TilePreview3D _view = new();
    private readonly ListBox _list = new();
    private readonly TextBox _filter = new() { Margin = new Thickness(0, 0, 0, 4) };
    private readonly ComboBox _sets = new() { Margin = new Thickness(0, 0, 0, 4) };
    private readonly ComboBox _season = new() { Width = 96, Margin = new Thickness(0, 0, 8, 0) };
    private readonly ComboBox _climate = new() { Width = 170, Margin = new Thickness(0, 0, 8, 0) };
    private readonly CheckBox _ground = Check("Ground", true), _props = Check("Props", true), _custom = Check("Custom mesh", true),
        _river = Check("River", true), _land = Check("Land mesh", false), _grid = Check("Grid", true), _mask = Check("Mask", true);
    private readonly StackPanel _info = new() { Margin = new Thickness(10, 4, 10, 10) };
    private readonly TextBlock _status = new() { Margin = new Thickness(8, 2, 8, 4), Foreground = Theme.Brush("DimText") };
    private ModelLibrary? _lib;
    private CampaignTileDatabase? _db;
    private TileLibrary? _library;
    private readonly Button _copyToKit, _build, _buildNative, _openFolder;
    private TextureArrays? _arrays;
    private TileContent? _current;
    private int _loadSeq;

    private sealed record Entry(CampaignTile Tile, TileVariation Variation, string Folder, bool KitProject)
    {
        public override string ToString() =>
            $"{Tile.Name}   {Tile.Width}×{Tile.Height}{(Tile.Mask.Length > 0 ? " · masked" : "")}{(KitProject ? " · kit project" : "")}";
    }

    private List<Entry> _entries = [];

    public TileLibraryWindow(ProjectPaths paths, string? select = null)
    {
        _paths = paths;
        Title = AppInfo.Title("Campaign tile library");
        Width = 1500;
        Height = 900;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Theme.Brush("Panel");
        Foreground = Theme.Brush("Text");

        var left = new DockPanel { Margin = new Thickness(8, 8, 4, 8) };
        var head = new StackPanel();
        head.Children.Add(new TextBlock { Text = "Tile set", Foreground = Theme.Brush("DimText") });
        head.Children.Add(_sets);
        head.Children.Add(new TextBlock { Text = "Filter", Foreground = Theme.Brush("DimText") });
        head.Children.Add(_filter);
        DockPanel.SetDock(head, Dock.Top);
        left.Children.Add(head);
        left.Children.Add(_list);

        var toolbar = new WrapPanel { Margin = new Thickness(4, 6, 4, 4) };
        foreach (var s in new[] { "spring", "summer", "harvest", "autumn", "winter" }) _season.Items.Add(s);
        _season.SelectedItem = "summer";
        toolbar.Children.Add(Label("Season"));
        toolbar.Children.Add(_season);
        toolbar.Children.Add(Label("\"climate\" ground"));
        toolbar.Children.Add(_climate);
        foreach (var c in new[] { _ground, _props, _custom, _river, _land, _grid, _mask }) toolbar.Children.Add(c);
        toolbar.Children.Add(Theme.IconButton(Theme.Glyph.Save, "Save PNG", (_, _) => SavePng(), "Save the 3D view as a PNG"));
        toolbar.Children.Add(Theme.IconButton(Theme.Glyph.Copy, "Copy folder", (_, _) =>
        {
            if (_current is not null) Clipboard.SetText(_current.Folder);
        }, "Copy the tile's pack folder"));
        _copyToKit = Theme.IconButton(Theme.Glyph.New, "Copy to kit as new tile…", (_, _) => CopyToKit(),
            "Decompile this tile into an editable Terry tile project in the kit (raw_data/terrain/tiles/campaign/<set>/<name>) plus its tile database entry");
        _build = Theme.IconButton(Theme.Glyph.Build, "Build with BOB", async (_, _) => await BuildAsync(),
            "Compile the tile's kit project with the kit's BOB (TerryTile) into working_data, then show the result");
        _buildNative = Theme.IconButton(Theme.Glyph.Build, "Build (native)", async (_, _) => await BuildNativeAsync(),
            "Compile the tile's kit project with Atlas3K's own campaign tile build (no BOB) into the kit's working_data");
        _openFolder = Theme.IconButton(Theme.Glyph.Folder, "Open project folder", (_, _) =>
        {
            if (_current is not null && _library?.ProjectFor(_current.Folder) is { } terry)
                System.Diagnostics.Process.Start("explorer.exe", Path.GetDirectoryName(terry)!);
        }, "Open the tile's Terry project folder in Explorer");
        _build.IsEnabled = _buildNative.IsEnabled = _openFolder.IsEnabled = false;
        toolbar.Children.Add(_copyToKit);
        toolbar.Children.Add(_build);
        toolbar.Children.Add(_buildNative);
        toolbar.Children.Add(_openFolder);

        var centre = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        centre.Children.Add(toolbar);
        DockPanel.SetDock(_status, Dock.Bottom);
        centre.Children.Add(_status);
        centre.Children.Add(new Border { BorderBrush = Theme.Brush("BorderBrush"), BorderThickness = new Thickness(1), Child = _view });

        var grid = new Grid { Background = Theme.Brush("Panel") };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(360) });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(centre, 1);
        var infoScroll = new ScrollViewer { Content = _info, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(infoScroll, 2);
        grid.Children.Add(left);
        grid.Children.Add(centre);
        grid.Children.Add(infoScroll);
        Content = grid;

        _view.Status += s => _status.Text = s;
        _sets.SelectionChanged += (_, _) => Fill();
        _filter.TextChanged += (_, _) => Fill();
        _list.SelectionChanged += (_, _) => LoadSelected(reframe: true);
        _season.SelectionChanged += (_, _) => LoadSelected(reframe: false);
        _climate.SelectionChanged += (_, _) => LoadSelected(reframe: false);
        foreach (var c in new[] { _ground, _props, _custom, _river, _land })
        {
            c.Checked += (_, _) => LoadSelected(reframe: false);
            c.Unchecked += (_, _) => LoadSelected(reframe: false);
        }
        _grid.Checked += (_, _) => { _view.ShowGrid = true; _view.Invalidate(); };
        _grid.Unchecked += (_, _) => { _view.ShowGrid = false; _view.Invalidate(); };
        _mask.Checked += (_, _) => { _view.ShowMask = true; _view.Invalidate(); };
        _mask.Unchecked += (_, _) => { _view.ShowMask = false; _view.Invalidate(); };

        Loaded += async (_, _) => await LoadLibraryAsync(select);
    }

    private static CheckBox Check(string text, bool on) => new()
    {
        Content = text, IsChecked = on, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
    };

    private static TextBlock Label(string text) => new()
    {
        Text = text, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = Theme.Brush("DimText"),
    };

    /// <summary>Completes when the selected tile is on screen (for screenshots).</summary>
    public TaskCompletionSource Ready { get; } = new();

    private async Task LoadLibraryAsync(string? select)
    {
        _status.Text = "Reading the campaign tile database…";
        try
        {
            (_library, _arrays) = await Task.Run(() =>
            {
                var library = TileLibrary.Load(_paths, _paths.ModPacks);
                return (library, TileScene.LoadArrays(_paths, library.Models));
            });
            (_lib, _db) = (_library.Models, _library.Database);
        }
        catch (Exception ex)
        {
            _status.Text = "Could not read the tile database: " + ex.Message;
            Ready.TrySetResult();
            return;
        }
        _entries = _db.Tiles
            .SelectMany(t => t.Variations.Select(v => new Entry(t, v, TileContent.NormaliseFolder(v.Location),
                _library.ProjectFor(v.Location) is not null)))
            .GroupBy(e => e.Folder, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .OrderBy(e => e.Tile.TileSet, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Tile.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _sets.Items.Clear();
        _climate.Items.Clear();
        _sets.Items.Add("(all tile sets)");
        foreach (var s in _entries.Select(e => e.Tile.TileSet).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            _sets.Items.Add(s);
        _climate.Items.Add("(default)");
        foreach (var g in _arrays?.Groups ?? []) _climate.Items.Add(g.Name);
        _climate.SelectedIndex = 0;

        Entry? want = null;
        if (select is { Length: > 0 })
        {
            var f = TileContent.NormaliseFolder(select);
            want = _entries.FirstOrDefault(e => e.Folder.Equals(f, StringComparison.OrdinalIgnoreCase));
        }
        _sets.SelectedItem = want?.Tile.TileSet ?? (object)"(all tile sets)";
        Fill();
        if (want is not null) { _list.SelectedItem = want; _list.ScrollIntoView(want); }
        else if (_list.Items.Count > 0) _list.SelectedIndex = 0;
        _status.Text = $"{_entries.Count} tile folders in {_db.TileSets.Count} tile sets · drag to orbit, Shift/middle drag to pan, wheel to zoom";
    }

    private void Fill()
    {
        var set = _sets.SelectedItem as string;
        var filter = _filter.Text.Trim();
        var keep = _list.SelectedItem;
        _list.Items.Clear();
        foreach (var e in _entries)
        {
            if (set is not null && set != "(all tile sets)" && !e.Tile.TileSet.Equals(set, StringComparison.OrdinalIgnoreCase)) continue;
            if (filter.Length > 0 && !e.Folder.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            _list.Items.Add(e);
        }
        if (keep is not null && _list.Items.Contains(keep)) _list.SelectedItem = keep;
    }

    private async void LoadSelected(bool reframe)
    {
        if (_list.SelectedItem is not Entry e || _lib is null || _db is null) return;
        var seq = ++_loadSeq;
        var options = new TileSceneOptions(_ground.IsChecked == true, _props.IsChecked == true, _custom.IsChecked == true,
            _river.IsChecked == true, _land.IsChecked == true, (string)_season.SelectedItem,
            _climate.SelectedIndex > 0 ? _climate.SelectedItem as string : null, GroundTexture: 1024);
        _status.Text = $"Loading {e.Folder}…";
        var (lib, db, arrays) = (_lib, _db, _arrays);
        try
        {
            var (tile, meshes) = await Task.Run(() =>
            {
                var t = TileContent.Load(lib.Source, e.Folder, db, 1024);
                return (t, TileScene.Build(t, lib, arrays, options));
            });
            if (seq != _loadSeq) return;
            _current = tile;
            _build.IsEnabled = _buildNative.IsEnabled = _openFolder.IsEnabled = _library?.ProjectFor(tile.Folder) is not null;
            _view.Show(tile, meshes, reframe);
            ShowInfo(tile);
            _status.Text = $"{tile.Folder} · {meshes.Count} meshes · {tile.Props.Count} props" +
                           (tile.Problems.Count > 0 ? " · " + string.Join("; ", tile.Problems) : "");
        }
        catch (Exception ex) { _status.Text = $"{e.Folder}: {ex.Message}"; }
        Ready.TrySetResult();
    }

    private void ShowInfo(TileContent t)
    {
        _info.Children.Clear();
        TextBlock Line(string text, string brush = "Text", bool mono = false)
        {
            var line = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Theme.Brush(brush), Margin = new Thickness(0, 1, 0, 1) };
            if (mono) { line.FontFamily = Theme.MonoFont; line.FontSize = 11; }
            return line;
        }
        void Row(string key, string value)
        {
            var p = new DockPanel { Margin = new Thickness(0, 1, 0, 1) };
            var k = new TextBlock { Text = key, Width = 120, Foreground = Theme.Brush("DimText") };
            DockPanel.SetDock(k, Dock.Left);
            p.Children.Add(k);
            p.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap });
            _info.Children.Add(p);
        }
        var tile = t.Tile;
        _info.Children.Add(Theme.Header(tile?.Name ?? Path.GetFileName(t.Folder), 4));
        _info.Children.Add(Line(t.Folder, "DimText", mono: true));
        Row("Tile set", tile?.TileSet ?? "(not in the database)");
        Row("Size", $"{t.Width} × {t.Height} cells");
        if (tile is not null)
        {
            Row("Colour", $"#{tile.Rgb:X6}");
            Row("Random rotation", tile.RandomRotatable ? "yes" : "no");
            Row("Alt lf", tile.UseAltLf ? "yes" : "no");
            Row("Database file", $"{tile.File} (v{tile.Version})");
        }
        Row("Texture set", t.Layers.Count == 0 ? "—" : string.Join(", ", t.Layers.Take(4).Select((l, i) => $"{"RGBA"[i]}: {(l.Length == 0 ? "—" : l)}")));
        Row("Props", $"{t.Props.Count} (+ {t.Vfx} VFX, {t.Lights} lights)");
        Row("Custom mesh", t.CustomMesh is null ? "—" : Path.GetFileName(t.CustomMesh));
        Row("River water", t.RiverMesh is null ? "—" : "yes");
        Row("hf map", t.Hf is null ? "—" : $"{t.HfWidth}×{t.HfHeight}, {t.Hf.Min():0.##} … {t.Hf.Max():0.##}");

        if (tile is { Mask.Length: > 0 })
        {
            _info.Children.Add(Theme.Header("Mask (north up)"));
            for (var r = 0; r < tile.Height; r++)
                _info.Children.Add(Line(string.Concat(Enumerable.Range(0, tile.Width).Select(c => tile.SubtileValid(c, r) ? "■ " : "· ")), mono: true));
        }
        if (tile is not null && tile.Variations.Count > 0)
        {
            _info.Children.Add(Theme.Header($"Variations ({tile.Variations.Count})"));
            foreach (var v in tile.Variations)
                _info.Children.Add(Line($"{v.Name}  ·  {(v.Climate.Length == 0 ? "any climate" : v.Climate)}  ·  {TileContent.NormaliseFolder(v.Location)[TileContent.Root.Length..]}"));
        }
        if (tile is not null && tile.Links.Count > 0)
        {
            _info.Children.Add(Theme.Header($"Links ({tile.Links.Count})"));
            foreach (var l in tile.Links)
                _info.Children.Add(Line($"({l.X}, {l.Y}) {(l.TestEquals ? "=" : "≠")} {l.LinkSet}{(l.IsEntry ? "  entry" : "")}", mono: true));
        }
        if (t.Props.Count > 0)
        {
            _info.Children.Add(Theme.Header("Prop models"));
            foreach (var g in t.Props.GroupBy(p => p.Path, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()))
                _info.Children.Add(Line($"{g.Count()} × {g.Key}", mono: true));
        }
        _info.Children.Add(Theme.Header("Files"));
        foreach (var f in t.Files.Where(f => f.Bytes > 0))
            _info.Children.Add(Line($"{f.Name}  {f.Bytes:N0} B", mono: true));
        if (t.Problems.Count > 0)
        {
            _info.Children.Add(Theme.Header("Problems"));
            foreach (var p in t.Problems) _info.Children.Add(Line(p, "Warn"));
        }
    }

    /// <summary>Decompiles the shown tile into the kit as a new tile (set + name asked), then selects the copy.</summary>
    private async void CopyToKit()
    {
        if (_current?.Tile is not { } tile || _library is null || _db is null) return;
        var kit = _library.KitRoot;
        if (!Directory.Exists(Path.Combine(kit, "raw_data")))
        {
            MessageBox.Show(this, $"No assembly kit at {kit} (Settings > folders).", Title);
            return;
        }
        var dialog = new Window
        {
            Title = "Copy tile to the kit", Width = 520, SizeToContent = SizeToContent.Height, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Theme.Brush("Panel"), Foreground = Theme.Brush("Text"),
            ResizeMode = ResizeMode.NoResize,
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock
        {
            Text = $"Decompiles {_current.Folder} into a Terry tile project under\n{Path.Combine(kit, TileDecompiler.RawRoot)}\\<set>\\<name>\nand writes its tile database entry to working_data. Edit it in Terry or Atlas3K, then Build with BOB.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
        });
        panel.Children.Add(Label("Tile set (must be in _settings.bin)"));
        var setBox = new ComboBox { Margin = new Thickness(0, 2, 0, 8) };
        foreach (var ts in _db.TileSets) setBox.Items.Add(ts.Name);
        setBox.SelectedItem = tile.TileSet;
        panel.Children.Add(setBox);
        panel.Children.Add(Label("New tile name"));
        var nameBox = new TextBox { Text = tile.Name + "_copy", Margin = new Thickness(0, 2, 0, 10) };
        panel.Children.Add(nameBox);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "Copy", IsDefault = true, Padding = new Thickness(14, 3, 14, 3), Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 3, 14, 3) };
        ok.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        if (dialog.ShowDialog() != true) return;
        var set = setBox.SelectedItem as string ?? tile.TileSet;
        var name = nameBox.Text.Trim();
        if (name.Length == 0 || name.Any(c => !(char.IsLetterOrDigit(c) || c == '_')))
        {
            MessageBox.Show(this, "Use letters, digits and _ only.", Title);
            return;
        }
        var folder = _current.Folder;
        var (source, db) = (_library.Models.Source, _db);
        _status.Text = $"Decompiling {folder} → {set}/{name}…";
        try
        {
            var result = await Task.Run(() =>
            {
                BobTileBuild.EnsureSettings(kit, () => source.TryRead(CampaignTileDatabase.PackFolder + "_settings.bin"));
                return TileDecompiler.Decompile(source, folder, kit, db, set, name);
            });
            _status.Text = $"Wrote {result.ProjectDir}" + (result.Notes.Count > 0 ? " · " + string.Join("; ", result.Notes) : "");
            await LoadLibraryAsync($"{set}/{name}");
        }
        catch (Exception ex) { _status.Text = "Copy failed: " + ex.Message; }
    }

    /// <summary>Builds the shown tile's kit project with BOB, then reloads it (the kit's working_data shows first).</summary>
    private async Task BuildAsync()
    {
        if (_current is null || _library is null) return;
        var parts = _current.Folder[TileContent.Root.Length..].Split('/');
        if (parts.Length != 2) return;
        var kit = _library.KitRoot;
        if (Atlas3K.Core.Battle.BobBattleBuild.RunningBob(kit).Any(p => p.SameKit))
        {
            _status.Text = "BOB is already running for this kit: close it first.";
            return;
        }
        _build.IsEnabled = false;
        _status.Text = $"Building {parts[0]}/{parts[1]} with BOB…";
        try
        {
            var r = await BobTileBuild.RunAsync(kit, parts[0], parts[1], TimeSpan.FromMinutes(5));
            _status.Text = r.Ok
                ? $"Built in {r.Duration.TotalSeconds:0.0}s: {string.Join(", ", r.Written.Distinct())}" + (r.Restored.Count > 0 ? $" · restored {r.Restored.Count} database flags" : "")
                : r.TimedOut ? "BOB timed out (and was stopped)." : "BOB failed: " + (r.ErrorLog.Trim().Length > 0 ? r.ErrorLog.Trim() : r.Log[^Math.Min(400, r.Log.Length)..]);
            if (r.Ok) await LoadLibraryAsync(_current.Folder);
        }
        catch (Exception ex) { _status.Text = "Build failed: " + ex.Message; }
        finally { _build.IsEnabled = true; }
    }

    /// <summary>The native campaign tile build (CampaignTileBuild) into the kit's working_data, then reload.</summary>
    private async Task BuildNativeAsync()
    {
        if (_current is null || _library is null) return;
        var parts = _current.Folder[TileContent.Root.Length..].Split('/');
        if (parts.Length != 2) return;
        var kit = _library.KitRoot;
        _buildNative.IsEnabled = false;
        _status.Text = $"Building {parts[0]}/{parts[1]} natively…";
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var gameData = _paths.GameDataDir;
            var models = _library.Models;
            var r = await Task.Run(() => CampaignTileBuild.Build(kit, parts[0], parts[1], Path.Combine(kit, "working_data"), gameData, models));
            _status.Text = $"Built natively in {sw.Elapsed.TotalSeconds:0.0}s: {r.Files.Count} files" + (r.Notes.Count > 0 ? " · " + string.Join("; ", r.Notes) : "");
            await LoadLibraryAsync(_current.Folder);
        }
        catch (Exception ex) { _status.Text = "Native build failed: " + ex.Message; }
        finally { _buildNative.IsEnabled = true; }
    }

    private void SavePng()
    {
        if (_current is null) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "PNG|*.png", FileName = _current.Folder[TileContent.Root.Length..].Replace('/', '_') + ".png",
        };
        if (dialog.ShowDialog(this) != true) return;
        SaveSnapshot(dialog.FileName);
    }

    /// <summary>Writes the 3D view (1280 × 800) to a PNG.</summary>
    public bool SaveSnapshot(string path, int w = 1280, int h = 800)
    {
        if (_view.Snapshot(w, h) is not { } bgra) return false;
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, w * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path);
        enc.Save(f);
        return true;
    }

    /// <summary>The whole window (without the hosted 3D view, which RenderTargetBitmap cannot see) as a PNG.</summary>
    public void SaveWindow(string path)
    {
        var root = (FrameworkElement)Content;
        var dpi = VisualTreeHelper.GetDpi(this);
        var bmp = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path);
        enc.Save(f);
    }
}
