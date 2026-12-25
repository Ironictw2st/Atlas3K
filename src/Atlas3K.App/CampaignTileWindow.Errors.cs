using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Atlas3K.Core.Audit;
using Atlas3K.Core.Campaign.TileMapCheck;

namespace Atlas3K.App;

/// <summary>
/// Tile error mode (the Errors tab, F8): every tile-map error is highlighted (red errors, amber warnings, magenta holes;
/// dots when zoomed out) and listed by code, each with a recommended fix from <see cref="TileErrors"/>. Selecting an
/// error centres it and previews its fix over the map; Apply (Enter) makes the fix an ordinary unsaved stroke (Ctrl+Z
/// undoes it, Save journals it). Holes come from the BOB tile-matching simulation (Find holes). The codes logic.* compare the
/// map with map.hex.
/// </summary>
public sealed partial class CampaignTileWindow
{
    private readonly TabControl _tabs = new();
    private bool _errorMode, _startInErrorMode, _fixRunning;
    private DateTime? _holesCheckedAt;
    private bool _holesOld;                              // the map changed since the holes were searched
    private IReadOnlyList<TileError> _errors = [];
    private List<TileError> _visible = [];
    private TileError? _selectedError;
    private int _errorVersion, _verifyVersion;
    private byte[]? _climate;

    private readonly TextBlock _errorSummary = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TreeView _errorTree = new() { Height = 330, Background = System.Windows.Media.Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly TextBlock _errorDetail = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };
    private readonly CheckBox _showWarnings = new() { Content = "Show warnings", IsChecked = true };
    private readonly ComboBox _filter = new() { Margin = new Thickness(0, 4, 0, 6), ToolTip = "Which errors the list and the map show. The Fix all buttons work on these" };
    private string _filterKey = "";
    private bool _fillingFilter;
    private readonly ComboBox _syncScope = new()
    {
        ItemsSource = new[] { "This spot", "Listed ones on screen", "All listed" }, SelectedIndex = 0, Margin = new Thickness(0, 0, 0, 4),
        ToolTip = "This spot: the selected difference and those touching it",
    };
    private readonly StackPanel _syncPanel = new() { Margin = new Thickness(0, 6, 0, 0) };
    private Button _undoHex = null!;
    private readonly Stack<int> _hexEdits = [];          // journal numbers of this window's changes to map.hex
    private readonly TextBlock _logicNote = new() { TextWrapping = TextWrapping.Wrap, Foreground = Theme.Brush("DimText") };
    private readonly CheckBox _repairRivers = new()
    {
        Content = "Repair may change rivers", Margin = new Thickness(0, 0, 0, 4),
        ToolTip = "Closes more holes, but moves or removes river hexes: map.hex has to follow, or armies are stopped where no river shows",
    };
    private Button _applyFix = null!, _repair = null!, _stopRepair = null!;
    private readonly System.Windows.Threading.DispatcherTimer _repairClock = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime _repairStart;
    private string _repairStep = "";
    private CancellationTokenSource? _repairCancel;
    private sealed record ReadLogic(string Path, DateTime Time, LogicMap Map);
    private ReadLogic? _logic;

    private UIElement BuildErrorsPanel()
    {
        var panel = new StackPanel { Margin = new Thickness(10) };
        panel.Children.Add(Theme.Header("Tile errors", 0));
        panel.Children.Add(_errorSummary);
        panel.Children.Add(_logicNote);
        var tools = new WrapPanel { Margin = new Thickness(0, 6, 0, 6) };
        tools.Children.Add(Theme.IconButton(Theme.Glyph.Running, "Re-check", (_, _) => FindErrors(), "Check the whole map again"));
        tools.Children.Add(Theme.IconButton(Theme.Glyph.Warning, "Find holes", (_, _) => Simulate(),
            "Run BOB's tile matching on the map (1-3 min, in the background) to find points that get no tile"));
        tools.Children.Add(_repair = Theme.IconButton(Theme.Glyph.Build, "Repair holes", (_, _) => RepairHoles(),
            "Repaint coast hexes until BOB has a tile for every hex (minutes on a large map, in the background). One undoable stroke"));
        tools.Children.Add(_stopRepair = Theme.IconButton(Theme.Glyph.Stop, "Stop", (_, _) => _repairCancel?.Cancel(), "Stop the repair: nothing is changed"));
        _stopRepair.Visibility = Visibility.Collapsed;
        _repairClock.Tick += (_, _) => ShowRepairProgress();
        panel.Children.Add(tools.Spot("tiles.repair"));
        panel.Children.Add(_repairRivers);
        _showWarnings.Click += (_, _) => { RefreshErrorList(); RefreshOverlay(); };
        panel.Children.Add(_showWarnings);
        _filter.SelectionChanged += (_, _) =>
        {
            if (_fillingFilter || _filter.SelectedItem is not ComboBoxItem { Tag: string key }) return;
            _filterKey = key;
            RefreshErrorList();
            if (_selectedError is { } e && !_visible.Contains(e)) SelectError(null, centre: false);
            RefreshOverlay();
        };
        panel.Children.Add(_filter.Spot("tiles.filter"));
        ScrollViewer.SetHorizontalScrollBarVisibility(_errorTree, ScrollBarVisibility.Disabled);
        _errorTree.SelectedItemChanged += (_, _) =>
        {
            if (_errorTree.SelectedItem is TreeViewItem { Tag: TileError e }) SelectError(e, centre: true);
        };
        panel.Children.Add(_errorTree);

        panel.Children.Add(Theme.Header("Selected"));
        panel.Children.Add(_errorDetail);
        var fixRow = new WrapPanel();
        _applyFix = Theme.IconButton(Theme.Glyph.Check, "Apply fix", (_, _) => ApplySelectedFix(), "Apply the recommended fix (Enter)", (Style)FindResource("AccentButton"));
        fixRow.Children.Add(_applyFix);
        fixRow.Children.Add(Theme.IconButton(Theme.Glyph.Up, "Prev", (_, _) => Step(-1), "Previous error (Shift+N)"));
        fixRow.Children.Add(Theme.IconButton(Theme.Glyph.Down, "Next", (_, _) => Step(+1), "Next error (N)"));
        fixRow.Children.Add(Theme.IconButton(Theme.Glyph.Map, "In Map check", async (_, _) =>
        {
            if (_selectedError is { } e) await MapCheckWindow.ShowAtAsync(_paths, e.Col, e.Row);
            else _status.Text = "Select an error first.";
        }, "Show this hex in map.hex (Map check)"));
        panel.Children.Add(fixRow);
        _syncPanel.Children.Add(new TextBlock { Text = "The picture and map.hex differ. Which one is right?", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
        _syncPanel.Children.Add(_syncScope);
        var syncRow = new WrapPanel();
        syncRow.Children.Add(Theme.IconButton(Theme.Glyph.Check, "Use map.hex", (_, _) => Sync(fromLogic: true),
            "Repaint the tile map as map.hex has it (an unsaved stroke), then look for holes"));
        syncRow.Children.Add(Theme.IconButton(Theme.Glyph.Check, "Use picture", (_, _) => Sync(fromLogic: false),
            "Change map.hex to what the tile map shows. Asks first; towns and bridges are left alone"));
        syncRow.Children.Add(_undoHex = Theme.IconButton(Theme.Glyph.Cancelled, "Undo map.hex change", (_, _) => UndoHex(), "Take back this window's last change to map.hex"));
        _syncPanel.Children.Add(syncRow);
        panel.Children.Add(_syncPanel);
        var allRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        allRow.Children.Add(Theme.IconButton(Theme.Glyph.Build, "Fix all of this type", (_, _) => FixAll(onlySelectedCode: true),
            "Apply every verified fix for the selected error's code"));
        allRow.Children.Add(Theme.IconButton(Theme.Glyph.Build, "Fix all safe", (_, _) => FixAll(onlySelectedCode: false),
            "Apply every verified fix in the list (one undoable stroke)"));
        panel.Children.Add(allRow);
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Foreground = Theme.Brush("DimText"), FontSize = 11,
            Text = "Red: errors, amber: warnings, magenta: holes (Find holes). The selected error is ringed; its fix shows on the map. " +
                   "Each fix is checked with BOB's tile matching around it before it can be applied. Fixes are unsaved strokes: " +
                   "Ctrl+Z undoes, Ctrl+S saves.",
        });
        UpdateErrorDetail();
        return new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Theme.Brush("Panel"), Content = panel };
    }

    private void SetErrorMode(bool on)
    {
        if (_errorMode == on) return;
        _errorMode = on;
        if (on)
        {
            _tool = Tool.Navigate;
            _toolButtons[Tool.Navigate].IsChecked = true;
            FindErrors();
        }
        else
        {
            _view.Ghost = null;
            _view.Selected = null;
            _view.Markers = null;
        }
        RefreshOverlay();
        _view.InvalidateVisual();
    }

    /// <summary>Checks the current map (unsaved strokes included) in the background; the latest call wins.</summary>
    private void FindErrors()
    {
        if (_map == null || _db == null) return;
        var version = ++_errorVersion;
        var map = new HexTileMap(_map.PixelWidth, _map.PixelHeight, (uint[])_map.Pixels.Clone());
        var holes = _holesCheckedAt is null ? null : _simHexes;
        var db = _db;
        var vanilla = TileMapValidator.DefaultVanillaTileMap(_paths);
        var editor = _editor!;
        var climate = _climate;
        _errorSummary.Text = "Checking the map…";
        Task.Run(() =>
        {
            var logic = Logic(map, out var note);
            var errors = TileErrors.Find(map, db, holes, null, suggest: true, vanilla).Concat(logic is null ? [] : TileLogicCheck.Find(map, logic)).ToList();
            return (Errors: errors, Climate: climate ?? editor.Climate(map), Note: note);
        }).ContinueWith(t =>
        {
            if (version != _errorVersion) return;
            if (!t.IsCompletedSuccessfully)
            {
                _errorSummary.Text = "Check failed: " + t.Exception?.InnerException?.Message;
                return;
            }
            _climate = t.Result.Climate;
            _logicNote.Text = t.Result.Note;
            var previous = _selectedError;
            var previousIndex = previous is null ? -1 : _visible.IndexOf(previous);
            _errors = t.Result.Errors.Where(e => e.Col >= 0).ToList();
            RefreshErrorList();
            UpdateErrorDetail();
            var again = previous is null ? null : _visible.FirstOrDefault(e => e.Code == previous.Code && e.Col == previous.Col && e.Row == previous.Row);
            if (again is null && previousIndex >= 0 && _visible.Count > 0)
                SelectInTree(_visible[Math.Min(previousIndex, _visible.Count - 1)]);   // it was fixed: carry on with the next one
            else
                SelectError(again, centre: false);
            RefreshOverlay();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>This map's map.hex, or null with the reason in <paramref name="note"/>. Runs off the UI thread.</summary>
    private LogicMap? Logic(HexTileMap map, out string note)
    {
        var path = MapHexEditor.KitPath(_paths);
        if (!File.Exists(path)) { note = "Not compared with map.hex: the kit has none for this map."; return null; }
        var time = File.GetLastWriteTimeUtc(path);
        try
        {
            var known = _logic;
            if (known is null || known.Path != path || known.Time != time) _logic = known = new ReadLogic(path, time, LogicMap.Read(path));
            var logic = known.Map;
            var fits = logic.W == map.Width && logic.H == map.Height;
            note = fits ? "Compared with map.hex (codes logic.…)." : $"Not compared with map.hex: it is {logic.W} × {logic.H} hexes, this map {map.Width} × {map.Height}.";
            return fits ? logic : null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            note = "Not compared with map.hex: " + e.Message;
            return null;
        }
    }

    private void ShowRepairProgress() =>
        _status.Text = $"Repairing holes, {DateTime.Now - _repairStart:m\\:ss}{(_repairStep.Length > 0 ? ": " + _repairStep : "")}. You can keep looking around; Stop changes nothing.";

    /// <summary>Runs <see cref="TileAutoRepair"/> on the map as it is now and applies the result as one unsaved stroke.</summary>
    private void RepairHoles()
    {
        if (_repairCancel is not null || _map == null || _db == null || _editor == null || _fixRunning) return;
        _fixRunning = true;
        var stop = _repairCancel = new CancellationTokenSource();
        UpdateErrorDetail();
        var map = new HexTileMap(_map.PixelWidth, _map.PixelHeight, (uint[])_map.Pixels.Clone());
        var (db, editor, vanilla, rivers) = (_db, _editor, TileMapValidator.DefaultVanillaTileMap(_paths), _repairRivers.IsChecked == true);
        IProgress<string> progress = new Progress<string>(text => { if (_repairCancel == stop) { _repairStep = text; ShowRepairProgress(); } });
        (_repairStart, _repairStep) = (DateTime.Now, "");
        (_repair.IsEnabled, _stopRepair.Visibility) = (false, Visibility.Visible);
        _repairClock.Start();
        ShowRepairProgress();
        Task.Run(() => new TileAutoRepair(map, db, editor.Climate(map), TileMapValidator.VanillaCoasts(vanilla, db), TileAutoRepair.Locks(map, Logic(map, out _)))
        {
            AllowRiverEdits = rivers, Log = progress.Report, Cancel = stop.Token,
        }.Run()).ContinueWith(t =>
        {
            _fixRunning = false;
            _repairCancel = null;
            _repairClock.Stop();
            (_repair.IsEnabled, _stopRepair.Visibility) = (true, Visibility.Collapsed);
            UpdateErrorDetail();
            if (stop.IsCancellationRequested) { _status.Text = "Repair stopped: nothing changed."; return; }
            if (!t.IsCompletedSuccessfully) { _status.Text = "Repair failed: " + t.Exception?.InnerException?.Message; return; }
            if (_map.PixelWidth != map.PixelWidth || _map.PixelHeight != map.PixelHeight) { _status.Text = "Another map was opened: the repair was dropped."; return; }
            var r = t.Result;
            var (before, now) = (map.HexColours(), _map.HexColours());
            var cells = r.Changed.Where(i => now[i] == before[i]).ToList();     // hexes painted by hand meanwhile stay
            if (cells.Count > 0) ApplyOps(TileAutoRepair.PaintOps(map, cells, r.Colours), cells.Select(i => (i % map.Width, i / map.Width)));
            _simHexes = r.Holes.Select(i => new[] { i % map.Width, i / map.Width }).ToList();
            _simInEdits = _simHexes.Select(h => (h[0], h[1])).Where(_pending.Contains).ToHashSet();
            _holesCheckedAt = DateTime.Now;
            _holesOld = cells.Count < r.Changed.Count;
            FindErrors();
            _status.Text = $"Repair: {cells.Count:N0} hexes repainted (one stroke: Ctrl+Z undoes, Ctrl+S saves), {r.Holes.Count:N0} holes left" +
                           (r.BadRiverTiles.Count > 0 ? $", {r.BadRiverTiles.Count:N0} river hexes with a bad tile" : "") +
                           (r.RiverHexes.Count > 0 ? $"; {r.RiverHexes.Count:N0} river hexes changed: change map.hex there too" : "") + ".";
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void RefreshErrorList()
    {
        var showWarnings = _showWarnings.IsChecked == true;
        FillFilter();
        _visible = _errors.Where(e => (showWarnings || e.Severity == TileMapFinding.Error) && InFilter(e))
            .OrderBy(e => e.Severity == TileMapFinding.Error ? 0 : 1).ThenBy(e => e.Code).ThenBy(e => e.Row).ThenBy(e => e.Col).ToList();
        int errors = _errors.Count(e => e.Severity == TileMapFinding.Error), warnings = _errors.Count - errors;
        var holes = _errors.Count(e => e.Code == TileErrors.HoleCode);
        _errorSummary.Text = $"{errors:N0} errors, {warnings:N0} warnings; {_errors.Count(e => e.Fix is not null):N0} with a recommended fix.\n" +
                             (_holesCheckedAt is { } at ? $"Holes: {holes:N0} (found {at:HH:mm}{(_holesOld ? ", the map changed since: press Find holes" : "")})."
                                                        : "Holes not checked yet: press Find holes.") +
                             (_filterKey.Length > 0 ? $"\nShowing {_visible.Count:N0} of them." : "");
        _errorTree.Items.Clear();
        foreach (var group in _visible.GroupBy(e => e.Code))
        {
            var list = group.ToList();
            var header = new TextBlock
            {
                Text = IsLogic(list[0]) ? $"{group.Key}  ({list.Count:N0})" : $"{group.Key}  ({list.Count:N0}, {list.Count(e => e.Fix is not null):N0} fixable)",
                Foreground = Theme.Brush(list[0].Severity == TileMapFinding.Error ? "Error" : "Warn"), FontWeight = FontWeights.SemiBold,
                ToolTip = TileErrors.AdviceFor(group.Key),
            };
            var node = new TreeViewItem { Header = header, Tag = group.Key, IsExpanded = _visible.Count < 300 };
            foreach (var e in list.Take(1000))
                node.Items.Add(new TreeViewItem
                {
                    Header = $"[{e.Col},{e.Row}]  {e.Message}{(e.Fix is null && !IsLogic(e) ? "  (manual)" : "")}", Tag = e,
                    Foreground = Theme.Brush(e.Fix is null && !IsLogic(e) ? "DimText" : "Text"),
                });
            if (list.Count > 1000) node.Items.Add(new TreeViewItem { Header = $"… {list.Count - 1000:N0} more (fix some first)" });
            _errorTree.Items.Add(node);
        }
    }

    private static bool IsLogic(TileError e) => e.Code.StartsWith(TileLogicCheck.Prefix, StringComparison.Ordinal);

    private bool InFilter(TileError e) => _filterKey switch { "" => true, "tiles" => !IsLogic(e), "logic" => IsLogic(e), var code => e.Code == code };

    private void FillFilter()
    {
        _fillingFilter = true;
        _filter.Items.Clear();
        var logic = _errors.Count(IsLogic);
        Item("", $"Show everything ({_errors.Count:N0})");
        Item("tiles", $"Tile errors and holes ({_errors.Count - logic:N0})");
        Item("logic", $"Differences from map.hex ({logic:N0})");
        foreach (var g in _errors.GroupBy(e => e.Code).OrderBy(g => g.Key, StringComparer.Ordinal)) Item(g.Key, $"{g.Key} ({g.Count():N0})");
        if (_filter.SelectedItem is null) Item(_filterKey, $"{_filterKey} (0)");      // the last one of its kind was fixed: keep the filter
        _fillingFilter = false;

        void Item(string key, string text)
        {
            var item = new ComboBoxItem { Tag = key, Content = text };
            _filter.Items.Add(item);
            if (key == _filterKey) _filter.SelectedItem = item;
        }
    }

    // ---------------------------------------------------------------- the picture and map.hex

    /// <summary>Makes the picture and map.hex agree on the chosen differences: repaints the picture (an unsaved stroke, then the
    /// hole search), or changes map.hex after asking.</summary>
    private void Sync(bool fromLogic)
    {
        if (_map == null || _editor == null || _fixRunning) return;
        var spot = _syncScope.SelectedIndex == 0;
        var errors = spot ? _selectedError is { } s && IsLogic(s) ? [s] : []
            : _visible.Where(e => IsLogic(e) && (_syncScope.SelectedIndex == 2 || _view.IsOnScreen(e.Col, e.Row))).ToList();
        if (errors.Count == 0) { _status.Text = spot ? "Select a difference (logic.…) in the list first." : "No differences there."; return; }
        _fixRunning = true;
        UpdateErrorDetail();
        _status.Text = "Working out the change…";
        var map = new HexTileMap(_map.PixelWidth, _map.PixelHeight, (uint[])_map.Pixels.Clone());
        Task.Run(() =>
        {
            var file = new MapHexEditor(_paths);
            var cells = spot ? TileLogicSync.Patch(map, file.Map, errors[0].Row * map.Width + errors[0].Col) : TileLogicSync.CellsOf(map, file.Map, errors);
            if (fromLogic) return (Cells: cells, File: file, Paint: TileLogicSync.FromLogic(map, file.Map, cells), Edited: null, Edit: null, Worse: "");
            var before = file.Check().Open.ToDictionary(f => f.Code, f => f.Count);
            var edited = new LogicMap(file.Map.ToBytes());
            var edit = TileLogicSync.ToLogic(map, edited, cells);
            var worse = file.Check(edited).Open.Where(f => f.Count > before.GetValueOrDefault(f.Code)).Select(f => $"  {f.Code}  {f.Name}: {before.GetValueOrDefault(f.Code):N0} → {f.Count:N0}");
            return (Cells: cells, File: file, Paint: (TileLogicSync.Repaint?)null, Edited: (LogicMap?)edited, Edit: (TileLogicSync.LogicEdit?)edit, Worse: string.Join("\n", worse));
        }).ContinueWith(t =>
        {
            _fixRunning = false;
            UpdateErrorDetail();
            if (!t.IsCompletedSuccessfully) { _status.Text = "Nothing changed: " + t.Exception?.InnerException?.Message; return; }
            if (_map.PixelWidth != map.PixelWidth || _map.PixelHeight != map.PixelHeight || !_map.Pixels.AsSpan().SequenceEqual(map.Pixels))
            {
                _status.Text = "The tile map was edited meanwhile: nothing changed, try again.";
                return;
            }
            var r = t.Result;
            if (r.Paint is { } paint) Repaint(map, r.Cells.Count, paint);
            else ChangeHex(r.File, r.Edited!, r.Edit!, r.Worse);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void Repaint(HexTileMap map, int cells, TileLogicSync.Repaint paint)
    {
        if (paint.Changed.Count == 0) { _status.Text = "Nothing to repaint: map.hex has a river in the sea there (Map check, rule D3)."; return; }
        if (cells > 100 && MessageBox.Show(this, $"Repaint {paint.Changed.Count:N0} hexes of the tile map as map.hex has them?\n\nA repaint this large usually opens holes, " +
                "because map.hex allows coasts BOB has no tile for. The holes are searched afterwards, and Ctrl+Z undoes the repaint.", Title, MessageBoxButton.OKCancel) != MessageBoxResult.OK)
        {
            _status.Text = "Nothing changed.";
            return;
        }
        ApplyOps(TileAutoRepair.PaintOps(map, paint.Changed, paint.Colours), paint.Changed.Select(i => (i % map.Width, i / map.Width)));
        Simulate();
        _status.Text = $"Repainted {paint.Changed.Count:N0} hexes from map.hex (Ctrl+Z undoes, Ctrl+S saves). Looking for holes…";
    }

    private void ChangeHex(MapHexEditor file, LogicMap edited, TileLogicSync.LogicEdit edit, string worse)
    {
        var skipped = edit.Skipped.Count == 0 ? "" : $"\n\nLeft alone: {string.Join(", ", edit.Skipped.GroupBy(s => s.Why).Select(g => $"{g.Count():N0} hexes with a {g.Key}"))}.";
        if (edit.Changed.Count == 0) { _status.Text = "map.hex was not changed." + skipped.Trim('\n').Insert(0, " "); return; }
        var question = $"Change {edit.Changed.Count:N0} hexes of map.hex to what the tile map shows? The file is written at once; \"Undo map.hex change\" takes it back." +
                       (_strokes.Count > 0 ? "\n\nThe tile map has unsaved edits: they count too, so save them afterwards." : "") + skipped +
                       (worse.Length > 0 ? $"\n\nMap check would find more of:\n{worse}" : "\n\nMap check finds no new problems.") +
                       "\n\nPathfinding, map data, lookup and startpos have to be built again afterwards.";
        if (MessageBox.Show(this, question, Title, MessageBoxButton.OKCancel) != MessageBoxResult.OK) { _status.Text = "Nothing changed."; return; }
        try { _hexEdits.Push(file.Save($"From the tile map: {edit.Changed.Count:N0} hexes", edited)); }
        catch (Exception e) { ErrorDialog.Show(this, "map.hex was not changed.", e); return; }
        FindErrors();
        UpdateErrorDetail();
        _status.Text = $"map.hex: {edit.Changed.Count:N0} hexes changed. {MapCheckWindow.Rebuild}";
    }

    private void UndoHex()
    {
        if (_hexEdits.Count == 0) return;
        try
        {
            var file = new MapHexEditor(_paths);
            if (file.Journal.Top != _hexEdits.Peek()) { _status.Text = "map.hex was repaired since: undo that in Map check first."; return; }
            var undone = file.Undo();
            _hexEdits.Pop();
            _status.Text = $"Undone: {undone?.Label}";
        }
        catch (Exception e) { ErrorDialog.Show(this, "map.hex was not changed.", e); return; }
        FindErrors();
        UpdateErrorDetail();
    }

    private void RefreshErrorOverlay()
    {
        Array.Clear(_view.Overlay);
        foreach (var h in _pending) _view.Overlay[_map!.Index(h.Col, h.Row)] = 1;
        var markers = new List<(int, int, byte)>(_visible.Count);
        foreach (var e in _visible)
        {
            var kind = e.Code == TileErrors.HoleCode ? (byte)7 : e.Severity == TileMapFinding.Error ? (byte)5 : (byte)6;
            ref var o = ref _view.Overlay[_map!.Index(e.Col, e.Row)];
            if (o is not 5 and not 7) o = kind;
            markers.Add((e.Col, e.Row, kind));
        }
        _view.Markers = markers;
        _view.Invalidate();
        _view.InvalidateVisual();
    }

    private void SelectError(TileError? e, bool centre)
    {
        _selectedError = e;
        _view.Selected = e is null ? null : (e.Col, e.Row);
        _view.Ghost = e?.Fix?.Preview.ToDictionary(h => _map!.Index(h.Col, h.Row), h => h.Rgb);
        if (e is not null && centre) _view.CentreOn(e.Col, e.Row, Math.Max(14, 2 / _view.View.Scale));
        UpdateErrorDetail();
        if (e is { Fix.Verified: false }) VerifySelected(e);
        _view.Invalidate();
        _view.InvalidateVisual();
    }

    private void UpdateErrorDetail()
    {
        _syncPanel.Visibility = _hexEdits.Count > 0 || _errors.Any(IsLogic) ? Visibility.Visible : Visibility.Collapsed;
        _syncPanel.IsEnabled = !_fixRunning;
        if (_undoHex != null) _undoHex.IsEnabled = _hexEdits.Count > 0;
        if (_selectedError is not { } e)
        {
            _errorDetail.Text = "Select an error in the list (or press N).";
            if (_applyFix != null) _applyFix.IsEnabled = false;
            return;
        }
        var text = $"{e.Code} at [{e.Col},{e.Row}]\n{e.Message}\n\n";
        text += e.Fix is { } f
            ? $"Recommended: {f.Summary}.\nLocal issue score {f.ScoreBefore} → {f.ScoreAfter}. " +
              (f.Verified ? $"Tile matching around it: holes {f.HolesBefore} → {f.HolesAfter}." : "Checking it for holes…")
            : IsLogic(e) ? e.Advice
            : $"No safe automatic fix (none that keeps BOB's tile matching whole). {e.Advice}";
        _errorDetail.Text = text;
        _applyFix.IsEnabled = e.Fix is { Verified: true } && !_fixRunning;
    }

    /// <summary>Checks the selected error's fix with BOB's tile matching around it (a fraction of a second); a fix that
    /// would open a hole is replaced by the next candidate, or dropped.</summary>
    private void VerifySelected(TileError e)
    {
        if (_map == null || _db == null || _climate == null) return;
        var version = ++_verifyVersion;
        var map = new HexTileMap(_map.PixelWidth, _map.PixelHeight, (uint[])_map.Pixels.Clone());
        var (db, climate, vanilla) = (_db, _climate, TileMapValidator.DefaultVanillaTileMap(_paths));
        Task.Run(() => TileErrors.Suggest(map, db, e, vanilla, climate)).ContinueWith(t =>
        {
            if (version != _verifyVersion || !ReferenceEquals(_selectedError, e) || !t.IsCompletedSuccessfully) return;
            var checkedError = e with { Fix = t.Result };
            _errors = _errors.Select(x => ReferenceEquals(x, e) ? checkedError : x).ToList();
            var i = _visible.IndexOf(e);
            if (i >= 0) _visible[i] = checkedError;
            foreach (TreeViewItem group in _errorTree.Items)
                foreach (var item in group.Items.OfType<TreeViewItem>())
                    if (ReferenceEquals(item.Tag, e))
                    {
                        item.Tag = checkedError;
                        item.Header = $"[{e.Col},{e.Row}]  {e.Message}{(checkedError.Fix is null ? "  (manual)" : "")}";
                        item.Foreground = Theme.Brush(checkedError.Fix is null ? "DimText" : "Text");
                    }
            _selectedError = checkedError;
            _view.Ghost = checkedError.Fix?.Preview.ToDictionary(h => _map!.Index(h.Col, h.Row), h => h.Rgb);
            _view.Invalidate();
            _view.InvalidateVisual();
            UpdateErrorDetail();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void Step(int delta)
    {
        if (_visible.Count == 0) return;
        var i = _selectedError is null ? -1 : _visible.IndexOf(_selectedError);
        var next = _visible[((i < 0 ? (delta > 0 ? -1 : 0) : i) + delta + _visible.Count) % _visible.Count];
        SelectInTree(next);
    }

    private void SelectInTree(TileError e)
    {
        foreach (TreeViewItem group in _errorTree.Items)
            foreach (var item in group.Items.OfType<TreeViewItem>())
                if (ReferenceEquals(item.Tag, e))
                {
                    group.IsExpanded = true;
                    item.IsSelected = true;
                    item.BringIntoView();
                    return;
                }
        SelectError(e, centre: true);
    }

    private void ApplySelectedFix()
    {
        if (_selectedError is not { Fix: { } fix } e) return;
        var index = _visible.IndexOf(e);
        ApplyOps(fix.Ops, fix.Preview.Select(h => (h.Col, h.Row)));
        _status.Text = $"Applied: {fix.Summary} at [{e.Col},{e.Row}]  (Ctrl+Z undoes)";
        // move on to the next error while the re-check runs
        if (index >= 0 && index + 1 < _visible.Count) SelectInTree(_visible[index + 1]);
    }

    /// <summary>Applies ops as ONE stroke (a fix may repaint several hexes in several colours).</summary>
    private void ApplyOps(JsonArray ops, IEnumerable<(int Col, int Row)>? area)
    {
        var before = area?.Where(h => _ops!.InMap(h.Col, h.Row)).Distinct().ToDictionary(h => h, OldPixels);
        var snapshot = before is null ? (uint[])_map!.Pixels.Clone() : null;
        var tileOps = new TileMapOps(_map!, _db!);
        foreach (var op in ops) tileOps.Apply((JsonObject)op!);
        var old = new Dictionary<(int, int), uint[]>();
        foreach (var h in tileOps.Changed)
            old[h] = before?.GetValueOrDefault(h) ?? Pixels(snapshot!, h);
        if (old.Count > 0) Push(new Stroke(ops.DeepClone(), old));
        else RefreshOverlay();
    }

    private void FixAll(bool onlySelectedCode)
    {
        if (_map == null || _db == null || _fixRunning) return;
        var code = onlySelectedCode ? _selectedError?.Code ?? (_errorTree.SelectedItem as TreeViewItem)?.Tag as string : null;
        if (onlySelectedCode && code is null) { _status.Text = "Select an error (or a group) first."; return; }
        var targets = _visible.Where(e => (code is null || e.Code == code) && !IsLogic(e)).ToList();
        if (targets.Count == 0) { _status.Text = "Nothing here has an automatic fix."; return; }
        _fixRunning = true;
        UpdateErrorDetail();
        var map = new HexTileMap(_map.PixelWidth, _map.PixelHeight, (uint[])_map.Pixels.Clone());
        var db = _db;
        var vanilla = TileMapValidator.DefaultVanillaTileMap(_paths);
        _status.Text = $"Fixing {targets.Count:N0} {(code ?? "")} errors…";
        var climate = _climate ?? _editor!.Climate(map);
        var progress = new Progress<(int Done, int Total)>(p => _status.Text = $"Fixing… {p.Done:N0} / {p.Total:N0} errors (each fix is checked for holes)");
        Task.Run(() => TileErrors.FixAll(map, db, targets, climate, verifiedOnly: true, vanilla, progress: progress)).ContinueWith(t =>
        {
            _fixRunning = false;
            UpdateErrorDetail();
            if (!t.IsCompletedSuccessfully) { _status.Text = "Fix failed: " + t.Exception?.InnerException?.Message; return; }
            var r = t.Result;
            if (r.Ops.Count == 0) { _status.Text = "No verified fixes to apply."; return; }
            ApplyOps(r.Ops, r.Changes.Select(h => (h.Col, h.Row)));
            _status.Text = $"Fixed {r.Fixed:N0} errors ({r.Changes.Count:N0} hexes repainted, one stroke: Ctrl+Z undoes); " +
                           $"{r.Skipped:N0} need a manual edit or an unverified fix.";
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void ErrorKey(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case System.Windows.Input.Key.Enter: ApplySelectedFix(); e.Handled = true; break;
            case System.Windows.Input.Key.N: Step(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : +1); e.Handled = true; break;
        }
    }

    private void ErrorHover((int Col, int Row) h)
    {
        var here = _visible.Where(e => e.Col == h.Col && e.Row == h.Row).ToList();
        _status.Text = $"hex [{h.Col},{h.Row}]  {_ops!.SetAt(h.Col, h.Row) ?? $"#{_ops.Colour(h.Col, h.Row):x6}"}" +
                       (here.Count == 0 ? "   |   no errors here"
                           : "   |   " + string.Join("  ·  ", here.Select(e => $"{e.Code}: {e.Message}{(e.Fix is { } f ? $" → fix: {f.Summary}" : " (manual)")}")));
    }
}
