using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.IO.Path;
using Atlas3K.Core;
using Atlas3K.Core.Editing;
using Atlas3K.Core.Rendering;
using Atlas3K.Formats.Trees;

namespace Atlas3K.App;

public partial class MainWindow : Window
{
    public static readonly RoutedCommand UndoCommand = new();
    public static readonly RoutedCommand RedoCommand = new();
    public static readonly RoutedCommand SaveCommand = new();

    private readonly ProjectPaths _paths;
    private TerrainData? _terrain;
    private TerrainRenderer? _renderer;
    private CampaignTreeList? _trees;
    private TreeDatabase? _treeDb;
    private TreeOverlay? _treeOverlay;
    private TerrainTextureSet? _textures;

    private readonly HeightBrush _heightBrush = new();
    private readonly BlendBrush _blendBrush = new();
    private readonly Core.Operations.PendingExpansion _pending = new();
    private readonly TreeEditLog _treeLog = new();
    private TreeBrush? _treeBrush;
    private readonly RasterHeightBrush _rasterBrush = new();

    /// <summary>The painter session file last saved or opened (null: none yet, Ctrl+S uses the default path).</summary>
    private string? _sessionPath;
    /// <summary>Undo step at the last save or open; any other top means unsaved edits.</summary>
    private IUndoable? _savedTop;
    /// <summary>A change outside the undo stack (canvas expansion) since the last save.</summary>
    private bool _unsavedOther;
    private bool _closeAnswered;

    public MainWindow() : this(ProjectPaths.FromArgs(Environment.GetCommandLineArgs().Skip(1).ToArray(), out _)) { }

    public MainWindow(ProjectPaths paths)
    {
        _paths = paths;
        InitializeComponent();
        Title = AppInfo.Title($"Terrain painter — {paths.MapName}");
        StandardMenus.AddTo(MainMenu, this, paths);
        Walkthrough.Enable(this, "painter");
        Placement.Track(this, "painter");
        LaunchBobItem.Visibility = AppSettings.Current.DeveloperMode ? Visibility.Visible : Visibility.Collapsed;
        CommandBindings.Add(new CommandBinding(UndoCommand, (_, _) => Map.Undo.Undo(), (_, e) => e.CanExecute = Map.Undo.CanUndo));
        CommandBindings.Add(new CommandBinding(RedoCommand, (_, _) => Map.Undo.Redo(), (_, e) => e.CanExecute = Map.Undo.CanRedo));
        CommandBindings.Add(new CommandBinding(SaveCommand, async (_, _) => await SaveSessionAsync(_sessionPath ?? PainterSession.DefaultPath(_paths)),
            (_, e) => e.CanExecute = _terrain != null && IsEnabled));
        Map.Undo.Changed += UpdateTitle;
        Closing += Window_Closing;
        Map.HoverChanged += UpdateStatus;
        Map.Picked += Pick;
        Map.Reference = ReferenceImage.For(paths.MapName);
        Map.Reference.Changed += Map.InvalidateVisual;
        Closed += (_, _) => Map.Reference.Changed -= Map.InvalidateVisual;
        ReferenceHost.Content = ReferenceImage.Panel(Map.Reference, this);
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        StatusText.Text = $"Loading {_paths.VanillaRoot} ...";
        try
        {
            await Task.Run(() =>
            {
                _terrain = TerrainData.LoadVanilla(_paths);
                _textures = TerrainTextureSet.Load(_paths, _terrain.TextureArrays);
                _renderer = new TerrainRenderer(_terrain, _textures);
                _trees = CampaignTreeList.Load(_paths.TreeList);
                if (File.Exists(_paths.TreeIdsTsv) && File.Exists(_paths.TreeVariantsTsv))
                    _treeDb = TreeDatabase.Load(_paths.TreeIdsTsv, _paths.TreeVariantsTsv);
                _treeOverlay = new TreeOverlay(_trees, _treeDb);
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = "Load failed: " + ex.Message;
            ErrorDialog.Show(this, $"Could not load the map {_paths.MapName} from {_paths.VanillaRoot}.", ex);
            _loaded.TrySetException(ex);
            return;
        }

        Map.Trees = _treeOverlay;
        Map.Load(_terrain!, _renderer!);
        _treeBrush = new TreeBrush(_trees!, _treeDb, _treeLog) { HiddenSpecies = _treeOverlay!.HiddenTypes };
        PopulateTextureList();
        PopulateTreeList();
        PopulateSpecies();
        // Keep the species counts current after any edit, undo or redo.
        Map.Undo.Changed += PopulateTreeList;
        SeasonCombo.ItemsSource = new[] { "All seasons" }.Concat(TreeDatabase.SeasonNames).ToList();
        SeasonCombo.SelectedIndex = 0;
        StatusText.Text = $"Loaded: {_terrain!.Width}x{_terrain.HeightPx} terrain, {_trees!.TotalInstances:N0} trees in {_trees.Types.Count} species." +
                          (File.Exists(PainterSession.DefaultPath(_paths)) ? "   A saved painter session exists: File › Open painter session." : "");
        MarkSaved();
        _loaded.TrySetResult();
    }

    // ---------------------------------------------------------------- painter sessions

    private bool IsDirty => _terrain != null && (Map.Undo.Top != _savedTop || _unsavedOther);

    private void MarkSaved()
    {
        _savedTop = Map.Undo.Top;
        _unsavedOther = false;
        UpdateTitle();
    }

    private void UpdateTitle() =>
        Title = AppInfo.Title($"Terrain painter — {_paths.MapName}" +
                              (_sessionPath != null ? $" ({Path.GetFileName(_sessionPath)})" : "") + (IsDirty ? " *" : ""));

    internal async Task<bool> SaveSessionAsync(string path)
    {
        if (_terrain == null) return false;
        IsEnabled = false;
        StatusText.Text = $"Saving {path} ...";
        try
        {
            var (terrain, trees) = (_terrain, _trees);
            await Task.Run(() => PainterSession.Save(path, _paths.MapName, terrain, trees, _treeLog, _pending));
            _sessionPath = path;
            MarkSaved();
            var backup = PainterSession.BackupPath(path);
            StatusText.Text = $"Saved painter session {path}" + (File.Exists(backup) ? $" (previous save kept as {Path.GetFileName(backup)})" : "");
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save failed: " + ex.Message;
            ErrorDialog.Show(this, $"Could not save the painter session to {path}.", ex);
            return false;
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void SaveSessionAs_Click(object sender, RoutedEventArgs e)
    {
        if (_terrain == null) return;
        var path = _sessionPath ?? PainterSession.DefaultPath(_paths);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save painter session", Filter = $"Painter session (*{PainterSession.Extension})|*{PainterSession.Extension}",
            InitialDirectory = Path.GetDirectoryName(path), FileName = Path.GetFileName(path),
        };
        if (dialog.ShowDialog(this) == true) await SaveSessionAsync(dialog.FileName);
    }

    /// <summary>Before replacing the map: offers to save unsaved edits. False = the user cancelled (or the save failed).</summary>
    private async Task<bool> ConfirmReplaceAsync(string action)
    {
        if (!IsDirty) return true;
        var answer = MessageBox.Show(this, $"Save the painter session before {action}?\n\nYour edits since the last save would be lost.",
            "Terrain painter", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return answer == MessageBoxResult.No
               || answer == MessageBoxResult.Yes && await SaveSessionAsync(_sessionPath ?? PainterSession.DefaultPath(_paths));
    }

    private async void OpenSession_Click(object sender, RoutedEventArgs e)
    {
        if (_terrain == null || !await ConfirmReplaceAsync("opening another session")) return;
        var dir = Path.GetDirectoryName(_sessionPath ?? PainterSession.DefaultPath(_paths))!;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open painter session", Filter = $"Painter session (*{PainterSession.Extension})|*{PainterSession.Extension}",
            InitialDirectory = Directory.Exists(dir) ? dir : _paths.OutputRoot,
        };
        if (dialog.ShowDialog(this) == true) await OpenSessionAsync(dialog.FileName);
    }

    internal async Task<bool> OpenSessionAsync(string path, bool ask = true)
    {
        if (_terrain == null || _textures == null) return false;
        IsEnabled = false;
        StatusText.Text = $"Opening {path} ...";
        try
        {
            var arrays = _terrain.TextureArrays;
            var loaded = await Task.Run(() => PainterSession.Load(path, arrays));
            if (ask && !loaded.Header.MapName.Equals(_paths.MapName, StringComparison.OrdinalIgnoreCase)
                && MessageBox.Show(this, $"This session was saved for {loaded.Header.MapName}; the painter has {_paths.MapName} open. Open it anyway?",
                    "Open painter session", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            {
                StatusText.Text = "Open cancelled.";
                return false;
            }
            Replace(loaded.Terrain, loaded.Trees ?? _trees!);
            PainterSession.Restore(loaded.Header, _treeLog, _pending);
            _sessionPath = path;
            MarkSaved();
            StatusText.Text = $"Opened painter session {Path.GetFileName(path)} (saved {loaded.Header.Saved:yyyy-MM-dd HH:mm}): " +
                              $"{_terrain.Width}x{_terrain.HeightPx} terrain, {_trees!.TotalInstances:N0} trees" +
                              (_pending.IsEmpty ? "." : ", with a canvas expansion still to export.");
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Open failed: " + ex.Message;
            ErrorDialog.Show(this, $"Could not open the painter session {path}.", ex);
            return false;
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void OpenAk_Click(object sender, RoutedEventArgs e)
    {
        if (_terrain == null || !await ConfirmReplaceAsync("opening the Assembly Kit terrain")) return;
        var testExport = Path.Combine(_paths.OutputRoot, "ak_export");
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = @"Assembly Kit terrain folder (raw_data\terrain\campaigns\<map>, or the output\ak_export test folder)",
            InitialDirectory = Directory.Exists(_paths.AkTerrainDir) ? _paths.AkTerrainDir : Directory.Exists(testExport) ? testExport : _paths.OutputRoot,
        };
        if (dialog.ShowDialog(this) == true) await OpenAkAsync(dialog.FolderName);
    }

    /// <summary>Land height, sea height and ground textures from a kit terrain folder (the kit, or an export test folder),
    /// so an Assembly Kit export opens again without a BOB rebuild. Trees and the second blend channel stay as they are.</summary>
    internal async Task<bool> OpenAkAsync(string dir)
    {
        if (_terrain == null || _trees == null) return false;
        IsEnabled = false;
        StatusText.Text = $"Reading the kit terrain in {dir} ...";
        try
        {
            var map = _paths.MapName;
            var (height, sea, group) = await Task.Run(() => PainterSession.ReadAkTerrain(dir, map));
            if (height.Width != _terrain.Width || height.Height != _terrain.HeightPx || group.Width != height.Width || group.Height != height.Height
                || sea.Width != _terrain.SeaHeight.Width || sea.Height != _terrain.SeaHeight.Height)
                throw new InvalidDataException(
                    $"The kit terrain is {height.Width}x{height.Height} (sea {sea.Width}x{sea.Height}, textures {group.Width}x{group.Height}); " +
                    $"the painter's map is {_terrain.Width}x{_terrain.HeightPx} (sea {_terrain.SeaHeight.Width}x{_terrain.SeaHeight.Height}). " +
                    "After a canvas expansion, open your saved painter session instead.");
            Replace(new TerrainData(height, sea, group, _terrain.BlendExtra, _terrain.TextureArrays, _terrain.Coords), _trees);
            _sessionPath = null;
            MarkSaved();
            StatusText.Text = $"Opened the kit terrain from {dir}: land, sea and ground textures. Trees are unchanged (the kit keeps them as a per-hex paint).";
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Open failed: " + ex.Message;
            ErrorDialog.Show(this, $"Could not open the Assembly Kit terrain in {dir}.", ex);
            return false;
        }
        finally
        {
            IsEnabled = true;
        }
    }

    /// <summary>Swaps in another terrain and tree list (an opened session or kit terrain); clears undo.</summary>
    private void Replace(TerrainData terrain, CampaignTreeList trees)
    {
        var hidden = _treeOverlay?.HiddenTypes.ToList() ?? [];
        _terrain = terrain;
        _renderer = new TerrainRenderer(terrain, _textures!);
        _trees = trees;
        _treeOverlay = new TreeOverlay(trees, _treeDb);
        foreach (var name in hidden) _treeOverlay.HiddenTypes.Add(name);
        _treeBrush = new TreeBrush(trees, _treeDb, _treeLog) { HiddenSpecies = _treeOverlay.HiddenTypes };
        Map.Trees = _treeOverlay;
        Map.Load(terrain, _renderer);
        Map.Undo.Clear();
        Layers_Changed(this, new RoutedEventArgs());
        Tool_Changed(this, new RoutedEventArgs());
    }

    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closeAnswered || !IsDirty) return;
        var answer = MessageBox.Show(this,
            "Save the painter session before closing?\n\nYes saves it, No discards the edits since the last save, Cancel keeps the painter open.",
            "Terrain painter", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.No) return;
        e.Cancel = true;
        if (answer != MessageBoxResult.Yes || !await SaveSessionAsync(_sessionPath ?? PainterSession.DefaultPath(_paths))) return;
        _closeAnswered = true;
        Close();
    }

    private void PopulateTextureList()
    {
        TextureList.Items.Clear();
        foreach (var group in _terrain!.TextureArrays.Groups)
        {
            var avg = _textures?.Textures[group.Index]?.Average ?? TerrainRenderer.FallbackColour(group.Index);
            var swatch = new Rectangle
            {
                Width = 14, Height = 14, Margin = new Thickness(0, 0, 6, 0),
                Fill = new SolidColorBrush(Color.FromRgb((byte)avg, (byte)(avg >> 8), (byte)(avg >> 16))),
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Tag = group.Index };
            row.Children.Add(swatch);
            row.Children.Add(new TextBlock { Text = $"{group.Index,2}  {group.Name}" });
            TextureList.Items.Add(row);
        }
        // the last used texture, else temperate_1
        TextureList.SelectedIndex = int.TryParse(AppSettings.Current.Values.GetValueOrDefault("painter.texture"), out var t) && t < TextureList.Items.Count ? t
            : Math.Min(27, TextureList.Items.Count - 1);
        TextureList.SelectionChanged += (_, _) => AppSettings.Current.Values["painter.texture"] = TextureList.SelectedIndex.ToString();
    }

    private void PopulateSpecies()
    {
        // All placeable species: the DB ids plus anything already on the map.
        var names = (_treeDb?.Ids.Keys ?? Enumerable.Empty<string>())
            .Concat(_trees!.Types.Select(t => t.Name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n)
            .ToList();
        SpeciesCombo.ItemsSource = names;
        var last = AppSettings.Current.Values.GetValueOrDefault("painter.species");
        SpeciesCombo.SelectedItem = names.FirstOrDefault(n => n == last) ?? names.FirstOrDefault(n => n == "temperate_tree_katsura_medium_1") ?? names.FirstOrDefault();
        SpeciesCombo.SelectionChanged += (_, _) => { if (SpeciesCombo.SelectedItem is string sp) AppSettings.Current.Values["painter.species"] = sp; };
    }

    private void PopulateTreeList()
    {
        TreeTypeList.Items.Clear();
        foreach (var type in _trees!.Types.Where(t => t.Instances.Count > 0).OrderBy(t => t.Name))
        {
            var colour = _treeOverlay!.ColourFor(type.Name);
            var check = new CheckBox { IsChecked = !_treeOverlay.HiddenTypes.Contains(type.Name), Tag = type.Name };
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new Ellipse
            {
                Width = 10, Height = 10, Margin = new Thickness(0, 0, 6, 0),
                Fill = new SolidColorBrush(Color.FromRgb((byte)(colour >> 16), (byte)(colour >> 8), (byte)colour)),
            });
            content.Children.Add(new TextBlock { Text = $"{type.Name} ({type.Instances.Count:N0})" });
            check.Content = content;
            check.Click += (_, _) =>
            {
                if (check.IsChecked == true) _treeOverlay.HiddenTypes.Remove(type.Name);
                else _treeOverlay.HiddenTypes.Add(type.Name);
                Map.Invalidate();
            };
            TreeTypeList.Items.Add(check);
        }
    }

    private void SetAllTrees(bool visible)
    {
        if (_treeOverlay == null) return;
        foreach (CheckBox check in TreeTypeList.Items)
        {
            check.IsChecked = visible;
            var name = (string)check.Tag;
            if (visible) _treeOverlay.HiddenTypes.Remove(name);
            else _treeOverlay.HiddenTypes.Add(name);
        }
        Map.Invalidate();
    }

    private void TreesAll_Click(object sender, RoutedEventArgs e) => SetAllTrees(true);
    private void TreesNone_Click(object sender, RoutedEventArgs e) => SetAllTrees(false);

    private void Tool_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        TerrainBrush? brush = null;
        (KitHeightMode Kit, HeightMode Land)? height =
            ToolRaise.IsChecked == true ? (KitHeightMode.Raise, HeightMode.Raise)
            : ToolLower.IsChecked == true ? (KitHeightMode.Lower, HeightMode.Lower)
            : ToolSmooth.IsChecked == true ? (KitHeightMode.Smooth, HeightMode.Smooth)
            : ToolFlatten.IsChecked == true ? (KitHeightMode.Flatten, HeightMode.Flatten)
            : ToolNoise.IsChecked == true ? (KitHeightMode.Noise, HeightMode.Noise)
            : ToolSetValue.IsChecked == true ? (KitHeightMode.SetValue, HeightMode.Flatten)
            : null;
        var sea = TargetSea.IsChecked == true;
        // the sea surface, and Set-to-value on either raster, go through the kit brush; land keeps the painter's own
        if (height is (var kit, _) && (sea || kit == KitHeightMode.SetValue))
        {
            _rasterBrush.Target = sea ? PainterHeightTarget.Sea : PainterHeightTarget.Land;
            _rasterBrush.Mode = kit;
            brush = _rasterBrush;
        }
        else if (height is (_, var land)) { _heightBrush.Mode = land; brush = _heightBrush; }
        else if (ToolPaint.IsChecked == true) brush = _blendBrush;
        else if (_treeBrush != null && ToolTreePlace.IsChecked == true) { _treeBrush.Mode = TreeBrushMode.Place; brush = _treeBrush; }
        else if (_treeBrush != null && ToolTreeScatter.IsChecked == true) { _treeBrush.Mode = TreeBrushMode.Scatter; brush = _treeBrush; }
        else if (_treeBrush != null && ToolTreeErase.IsChecked == true) { _treeBrush.Mode = TreeBrushMode.Erase; brush = _treeBrush; }
        Map.ActiveBrush = brush;
        Brush_Changed(sender, e);
    }

    private void Brush_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        foreach (var brush in new TerrainBrush?[] { _heightBrush, _rasterBrush, _blendBrush, _treeBrush })
        {
            if (brush == null) continue;
            brush.Radius = RadiusSlider.Value;
            brush.Strength = StrengthSlider.Value;
            brush.Softness = SoftnessSlider.Value;
        }
        if (TextureList.SelectedItem is StackPanel { Tag: int group })
            _blendBrush.Group = (byte)group;
        if (ushort.TryParse(SetValueBox.Text.Trim(), out var value))
        {
            _rasterBrush.Value = value;
            SetValueBox.ClearValue(BorderBrushProperty);
        }
        else SetValueBox.BorderBrush = Brushes.IndianRed;
        if (_treeBrush != null)
        {
            if (SpeciesCombo.SelectedItem is string species) _treeBrush.Species = species;
            _treeBrush.Density = DensitySlider.Value;
            _treeBrush.MinSpacing = SpacingSlider.Value;
            _treeBrush.AvoidWater = AvoidWaterCheck.IsChecked == true;
            _treeBrush.EraseOnlySpecies = EraseOnlySpeciesCheck.IsChecked == true ? _treeBrush.Species : null;
        }
        DensityLabel.Text = $"Scatter density: {DensitySlider.Value:F1} trees / unit²";
        SpacingLabel.Text = $"Min spacing: {SpacingSlider.Value:F2} units";
        RadiusLabel.Text = $"Radius: {RadiusSlider.Value:F0} px ({RadiusSlider.Value * 595.1 / 7136:F1} world units)";
        StrengthLabel.Text = $"Strength: {StrengthSlider.Value:F2}";
        SoftnessLabel.Text = $"Softness: {SoftnessSlider.Value:F2}";
    }

    private void Brush_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) => Brush_Changed(sender, (RoutedEventArgs)e);
    private void Brush_Changed(object sender, SelectionChangedEventArgs e) => Brush_Changed(sender, (RoutedEventArgs)e);
    private void Brush_Changed(object sender, TextChangedEventArgs e) => Brush_Changed(sender, (RoutedEventArgs)e);

    /// <summary>Set-to-value 14219 on the sea surface: the vanilla open-sea level.</summary>
    private void SeaLevel_Click(object sender, RoutedEventArgs e)
    {
        SetValueBox.Text = KitTerrainEditSession.SeaLevel.ToString();
        TargetSea.IsChecked = true;
        ToolSetValue.IsChecked = true;
    }

    private void Layers_Changed(object sender, RoutedEventArgs e)
    {
        if (_renderer == null || _treeOverlay == null) return;
        _renderer.Options.ShowTextures = ShowTextures.IsChecked == true;
        _renderer.Options.ShowWater = ShowWater.IsChecked == true;
        _treeOverlay.Visible = ShowTrees.IsChecked == true;
        _treeOverlay.Season = SeasonCombo.SelectedIndex <= 0 ? null : (uint)(SeasonCombo.SelectedIndex - 1);
        Map.Invalidate();
    }

    private void Layers_Changed(object sender, SelectionChangedEventArgs e) => Layers_Changed(sender, (RoutedEventArgs)e);

    private void UpdateStatus((double X, double Y)? hover)
    {
        if (_terrain == null) return;
        if (hover is not { } p)
        {
            StatusText.Text = $"Zoom {1 / Map.View.Scale:F2}x   |   undo steps: {Map.Undo.Count}";
            return;
        }
        var ix = (int)p.X;
        var iy = (int)p.Y;
        var (wx, wz) = _terrain.Coords.ToWorld(p.X, p.Y, _terrain.Width, _terrain.HeightPx);
        var h = _terrain.Height[ix, iy];
        var sea = _terrain.SeaAt(ix, iy);
        var group = _terrain.BlendGroup[ix, iy];
        var groupName = group < _terrain.TextureArrays.Groups.Count ? _terrain.TextureArrays.Groups[group].Name : "?";
        StatusText.Text =
            $"world x {wx,7:F2}  z {wz,7:F2}   |   px {ix},{iy}   |   height {h} (y {HeightScale.ToWorld(h):F2})" +
            $"{(sea > h ? $"  water depth {(sea - h) * HeightScale.UnitsPerStep:F2}" : "")}" +
            $"{(sea > h || TargetSea.IsChecked == true ? $"  sea surface {sea}" : "")}   |   texture {group} {groupName}" +
            $"   |   zoom {1 / Map.View.Scale:F2}x   |   undo steps: {Map.Undo.Count}" +
            (NearestTreeInfo(p.X, p.Y) is { } tree ? $"   |   {tree}" : "");
    }

    private void OpenScene_Click(object sender, RoutedEventArgs e) => new Scene.SceneWindow(_paths).Show();

    private void OpenSceneProject_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open a Terry project", Filter = "Terry project (*.terry)|*.terry",
            InitialDirectory = Path.Combine(_paths.AssemblyKitRoot, "raw_data"),
        };
        if (dialog.ShowDialog(this) == true) new Scene.SceneWindow(_paths, dialog.FileName).Show();
    }

    private void OpenBattle_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Battle terrain source folder (raw_data\\terrain\\battles\\<map>, holding the .terry)",
            InitialDirectory = Path.Combine(_paths.AssemblyKitRoot, "raw_data", "terrain", "battles"),
        };
        if (dialog.ShowDialog(this) == true)
            new BattleWindow(dialog.FolderName, _paths).Show();
    }

    private void OpenTileMap_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = @"Campaign tile_map.png (raw_data\terrain\campaigns\<map>\tile_map.png)",
            Filter = "Tile map (*.png)|*.png",
            InitialDirectory = Directory.Exists(_paths.AkTerrainDir) ? _paths.AkTerrainDir : _paths.AssemblyKitRoot,
            FileName = "tile_map.png",
        };
        if (dialog.ShowDialog(this) != true) return;
        // a kit file (<kit>\raw_data\terrain\campaigns\<map>\tile_map.png) shares its undo journal with the terry MCP tools
        var mapDir = Path.GetDirectoryName(dialog.FileName)!;
        var campaigns = Path.GetDirectoryName(mapDir);
        var rawData = campaigns is null ? null : Path.GetDirectoryName(Path.GetDirectoryName(campaigns));
        if (Path.GetFileName(dialog.FileName).Equals("tile_map.png", StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(campaigns ?? "").Equals("campaigns", StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(rawData ?? "").Equals("raw_data", StringComparison.OrdinalIgnoreCase))
            new CampaignTileWindow(_paths with { AssemblyKitRoot = Path.GetDirectoryName(rawData)!, MapName = Path.GetFileName(mapDir), TileMap = Atlas3K.Core.Campaign.TileMapCheck.TileMapSource.Kit }).Show();
        else
            new CampaignTileWindow(_paths, dialog.FileName).Show();
    }

    private void Fit_Click(object sender, RoutedEventArgs e) => Map.FitToWindow();
    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private async void ExportAk_Click(object sender, RoutedEventArgs e)
    {
        if (_terrain == null) return;
        var answer = MessageBox.Show(this,
            $"Write the terrain (height, sea height, ground textures) into the Assembly Kit?\n\n{_paths.AkTerrainDir}\n\n" +
            $"Existing files are backed up first to:\n{Path.Combine(_paths.OutputRoot, "backups")}\n\n" +
            "Yes = write to Assembly Kit   |   No = write to a test folder in output\\ak_export",
            "Export to Assembly Kit", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return;
        var target = answer == MessageBoxResult.Yes ? _paths.AkTerrainDir : Path.Combine(_paths.OutputRoot, "ak_export");

        IsEnabled = false;
        StatusText.Text = "Exporting...";
        try
        {
            var terrain = _terrain;
            var treeInput = _trees != null ? new Core.Exporters.TreeExportInput(_trees, _treeDb, _treeLog) : null;
            var result = await Task.Run(() => new Core.Exporters.AkExporter(_paths).Export(terrain, _pending, target,
                msg => Dispatcher.Invoke(() => StatusText.Text = msg), treeInput));
            StatusText.Text = $"Exported {result.Written.Count} files to {result.TargetDir}";
            var dbNote = _pending.IsEmpty ? "" : "\n\n" + _pending.DescribeDbChanges(_paths.MapName);
            if (answer == MessageBoxResult.Yes)
            {
                _pending.Clear();
                _treeLog.Clear();
            }
            MessageBox.Show(this,
                $"Wrote {result.Written.Count} files to\n{result.TargetDir}" +
                (result.BackupDir != null ? $"\n\nBackup of previous files:\n{result.BackupDir}" : "") +
                (result.Notes.Count > 0 ? "\n\n" + string.Join("\n", result.Notes) : "") +
                dbNote +
                "\n\nBuild the map (Build > Open Build window, Ctrl+B) to compile it.",
                "Export complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Export failed: " + ex.Message;
            ErrorDialog.Show(this, "Export failed.", ex);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private void Expand_Click(object sender, RoutedEventArgs e)
    {
        if (_terrain == null) return;
        var dialog = new ExpandDialog(_terrain.Width, _terrain.HeightPx) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (Map.Undo.CanUndo && MessageBox.Show(this, "Expanding clears the undo history. Continue?", "Expand",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        var options = new Core.Operations.ExpandOptions { ExtendBlendEdges = dialog.ExtendTextures };
        var result = Core.Operations.ExpandCanvas.Apply(_terrain, _trees, dialog.HexPadding, options);
        _pending.Add(result);
        _treeLog.Shift(result.ShiftX, result.ShiftZ);
        Map.Undo.Clear();
        _unsavedOther = true;
        UpdateTitle();
        Map.FitToWindow();
        StatusText.Text = $"Expanded to {_terrain.Width}x{_terrain.HeightPx} px, world {result.NewWorldWidth:F2} x {result.NewWorldHeight:F2}. " +
                          "Export to the Assembly Kit to apply it to layers and AK maps.";
    }

    private void DbChanges_Click(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this, _pending.IsEmpty ? "No pending expansion." : _pending.DescribeDbChanges(_paths.MapName),
            "Pending expansion", MessageBoxButton.OK, MessageBoxImage.Information);

    private void LaunchBob_Click(object sender, RoutedEventArgs e)
    {
        var bob = Path.Combine(_paths.AssemblyKitRoot, "binaries", "bob.modder.x64.exe");
        if (!File.Exists(bob))
        {
            MessageBox.Show(this, $"BOB not found at\n{bob}", "Launch BOB", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(bob)
        {
            WorkingDirectory = Path.GetDirectoryName(bob)!,
            UseShellExecute = true,
        });
    }

    private void ExportTrees_Click(object sender, RoutedEventArgs e)
    {
        if (_trees == null) return;
        try
        {
            var path = Core.Exporters.TreeExporter.WriteCompiled(_trees, _paths.OutputRoot, _paths.MapName);
            StatusText.Text = $"Wrote {path}";
            MessageBox.Show(this,
                $"Wrote {_trees.TotalInstances:N0} trees to\n{path}\n\n" +
                $"Add it to your mod pack at\n{Core.Exporters.TreeExporter.PackPath(_paths.MapName)}\n\n" +
                "Use File > Export to Assembly Kit as well to update the AK tree paint, so a later BOB rebuild keeps these edits.",
                "Trees exported", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ErrorDialog.Show(this, "Tree export failed.", ex);
        }
    }

    private void RemoveSpecies_Click(object sender, RoutedEventArgs e)
    {
        if (_trees == null || SpeciesCombo.SelectedItem is not string species) return;
        var count = _trees.Types.FirstOrDefault(t => t.Name == species)?.Instances.Count ?? 0;
        if (count == 0)
        {
            MessageBox.Show(this, $"There are no '{species}' trees on the map.", "Remove species");
            return;
        }
        if (MessageBox.Show(this, $"Remove all {count:N0} '{species}' trees? (Undo with Ctrl+Z)", "Remove species",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        if (TreeBulkOps.RemoveSpecies(_trees, species, _treeLog) is { } undo)
            Map.Undo.Push(undo);
    }

    /// <summary>Ctrl+right-click eyedropper: with a tree tool the species of the nearest tree, otherwise the ground
    /// texture under the cursor (switching to Paint ground texture); Ctrl+Shift picks the other one.</summary>
    private void Pick((double X, double Y) p, bool other)
    {
        if (_terrain == null) return;
        var treeTool = ToolTreePlace.IsChecked == true || ToolTreeScatter.IsChecked == true || ToolTreeErase.IsChecked == true;
        if (treeTool != other)
        {
            if (NearestTree(p.X, p.Y, 16) is not var (species, _))
            {
                StatusText.Text = "Pick: no visible tree near the cursor.";
                return;
            }
            SpeciesCombo.SelectedItem = species;
            if (!treeTool) ToolTreePlace.IsChecked = true;
            StatusText.Text = $"Picked tree species {species}.";
        }
        else
        {
            var group = _terrain.BlendGroup[(int)p.X, (int)p.Y];
            var row = TextureList.Items.OfType<StackPanel>().FirstOrDefault(r => r.Tag is int g && g == group);
            if (row == null) return;
            TextureList.SelectedItem = row;
            TextureList.ScrollIntoView(row);
            if (ToolPaint.IsChecked != true) ToolPaint.IsChecked = true;
            StatusText.Text = $"Picked ground texture {group} {_terrain.TextureArrays.Groups[group].Name}.";
        }
    }

    /// <summary>Nearest tree to a map pixel within a few screen pixels, for the status bar.</summary>
    private string? NearestTreeInfo(double mx, double my)
    {
        if (_treeOverlay is not { Visible: true } || NearestTree(mx, my, 6) is not var (name, f)) return null;
        var seasons = f.Seasons.Length == 1 && f.Seasons[0] == CampaignTreeList.NoSeason
            ? "no seasons"
            : string.Join(",", f.Seasons.Select(s => s < TreeDatabase.SeasonNames.Length ? TreeDatabase.SeasonNames[s] : s.ToString()));
        return $"tree {name} v{f.Variant} ({seasons})";
    }

    /// <summary>The nearest shown tree within <paramref name="screenPx"/> screen pixels of a map pixel.</summary>
    private (string Name, TreeInstance Tree)? NearestTree(double mx, double my, double screenPx)
    {
        if (_trees == null || _terrain == null || _treeOverlay == null) return null;
        var (wx, wz) = _terrain.Coords.ToWorld(mx, my, _terrain.Width, _terrain.HeightPx);
        var maxDist = screenPx * Map.View.Scale * _terrain.Coords.WorldWidth / _terrain.Width;
        var best = maxDist * maxDist;
        TreeInstance? found = null;
        string? name = null;
        foreach (var type in _trees.Types)
        {
            if (_treeOverlay.HiddenTypes.Contains(type.Name)) continue;
            foreach (var t in type.Instances)
            {
                var d = (t.X - wx) * (t.X - wx) + (t.Z - wz) * (t.Z - wz);
                if (d < best) { best = d; found = t; name = type.Name; }
            }
        }
        return found is { } f ? (name!, f) : null;
    }
}
