using System.IO;
using System.Windows;
using Atlas3K.Core;

namespace Atlas3K.App;

/// <summary>
/// Opens the start page, or straight into one editor: <c>--scene [project.terry]</c> (default: the campaign map's
/// .terry), <c>--tile-editor [tile_map.png]</c> (default: the kit's), <c>--tile-errors [tile_map.png]</c> (the same, in error mode), <c>--battle &lt;source folder&gt;</c>,
/// <c>--painter</c> (terrain painter), <c>--build [project.atlas3k]</c>; plus the usual <c>--map</c> / <c>--ak</c> /
/// <c>--root</c>. The first start shows the setup dialog. Developer mode adds the test flags (--selftest, tours, --shots).
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            ErrorDialog.Show(MainWindow, "Something went wrong. Your last edit may not have been applied.", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => ErrorDialog.Log("Unhandled exception", args.ExceptionObject as Exception);
        // every window gets the app icon (WPF windows don't inherit the exe's)
        var icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/atlas3k.ico"));
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((w, _) =>
        {
            if (w is Window { Icon: null } window) window.Icon = icon;
        }));

        // automation (self-tests, screenshots, camera tours) never gets a walkthrough over it
        if (e.Args.Any(a => a.ToLowerInvariant() is "--selftest" or "--terrain-selftest" or "--props-selftest" or "--painter-selftest" or "--city-tour"
                                                   or "--region-tour" or "--shots" or "--no-walkthrough" or "--walkthrough-shots"))
            Walkthrough.Suppressed = true;

        if (!File.Exists(AppSettings.FilePath) && e.Args.Length == 0)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            if (new SettingsWindow(firstRun: true).ShowDialog() != true) { Shutdown(); return; }
            ShutdownMode = ShutdownMode.OnLastWindowClose;
        }

        var paths = MapCatalog.WithRememberedMap(ProjectPaths.FromArgs(e.Args, out var rest), AppSettings.Current);
        int Flag(string name) => Array.FindIndex(rest, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        string? Value(int i) => i >= 0 && i + 1 < rest.Length && !rest[i + 1].StartsWith("--") ? rest[i + 1] : null;
        int battle = Flag("--battle"), tiles = Flag("--tile-editor"), tileErrors = Flag("--tile-errors"), scene = Flag("--scene"), build = Flag("--build"), painter = Flag("--painter");

        // --walkthrough-shots <dir> [settings]: every tour step of the opened window as a PNG, then quit
        var walkShots = Flag("--walkthrough-shots");
        var shotDir = Value(walkShots);
        void RunShots(Window window) => _ = Dispatcher.InvokeAsync(async () =>
        {
            try { await Walkthrough.ShotsAsync(window, Path.GetFullPath(shotDir!)); }
            catch (Exception ex) { ErrorDialog.Log("Walkthrough screenshots failed", ex); }
            Shutdown();
        });

        if (build >= 0)
        {
            var window = BuildWindow.Show(null, paths, Value(build) is { } p ? Path.GetFullPath(p) : null);
            MainWindow = window;
            if (shotDir is not null) RunShots(window);
            return;
        }
        // --check-updates [png]: the update window (with a png path: save a picture of it after the check, then quit)
        if (Flag("--check-updates") >= 0)
        {
            var updates = UpdateWindow.Show(null);
            MainWindow = updates;
            if (Value(Flag("--check-updates")) is { } shot)
                _ = Dispatcher.InvokeAsync(async () =>
                {
                    try { await updates.ShotAsync(Path.GetFullPath(shot)); }
                    catch (Exception ex) { ErrorDialog.Log("Update window screenshot failed", ex); }
                    Shutdown();
                });
            return;
        }
        // --tile-library [set/tile] [--tile-library-shot <png>]: the campaign tile library (with a shot: save the 3D view
        // to the png and the window to <png>_window.png once the tile shows, then quit)
        if (Flag("--tile-library") >= 0)
        {
            var library = new TileLibraryWindow(paths, Value(Flag("--tile-library")) is { } sel && !sel.StartsWith("--") ? sel : null);
            MainWindow = library;
            library.Show();
            if (Value(Flag("--tile-library-shot")) is { } libraryShot)
                _ = Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        await library.Ready.Task;
                        await Task.Delay(1500);
                        var full = Path.GetFullPath(libraryShot);
                        library.SaveSnapshot(full);
                        library.SaveWindow(Path.ChangeExtension(full, null) + "_window.png");
                    }
                    catch (Exception ex) { ErrorDialog.Log("Tile library screenshot failed", ex); }
                    Shutdown();
                });
            return;
        }
        // --map-check [map.hex] [--map-check-shot <png>]: the map.hex check (with a shot: check, save a picture, then quit)
        if (Flag("--map-check") >= 0)
        {
            var check = new MapCheckWindow(paths, Value(Flag("--map-check")) is { } hex && !hex.StartsWith("--") ? Path.GetFullPath(hex) : null);
            MainWindow = check;
            check.Show();
            if (Value(Flag("--map-check-shot")) is { } checkShot)
                _ = Dispatcher.InvokeAsync(async () =>
                {
                    try { await check.ShotAsync(Path.GetFullPath(checkShot)); }
                    catch (Exception ex) { ErrorDialog.Log("Map check screenshot failed", ex); }
                    Shutdown();
                });
            return;
        }
        // --collab: the Collaboration window; --collab-shots <dir>: a PNG of each of its tabs, then quit
        if (Flag("--collab") >= 0 || Flag("--collab-shots") >= 0)
        {
            var collab = Collab.CollabWindow.ShowFor(null, paths);
            MainWindow = collab;
            if (Value(Flag("--collab-shots")) is { } collabShots)
                _ = Dispatcher.InvokeAsync(async () =>
                {
                    try { await collab.ShotsAsync(Path.GetFullPath(collabShots)); }
                    catch (Exception ex) { ErrorDialog.Log("Collaboration screenshots failed", ex); }
                    Shutdown();
                });
            return;
        }
        MainWindow = scene >= 0 ? new Scene.SceneWindow(paths, Value(scene) is { } s ? Path.GetFullPath(s) : null)
            : battle >= 0 && Value(battle) is { } b ? new BattleWindow(b, paths)
            : tiles >= 0 ? new CampaignTileWindow(paths, Value(tiles) is { } t ? Path.GetFullPath(t) : null)
            : tileErrors >= 0 ? new CampaignTileWindow(paths, Value(tileErrors) is { } te ? Path.GetFullPath(te) : null, errorMode: true)
            : painter >= 0 ? new MainWindow(paths)
            : Flag("--campaign-battles") >= 0 ? new CampaignBattlesWindow(paths)
            : new StartWindow(paths);
        if (shotDir is not null)
        {
            if (walkShots + 2 < rest.Length && rest[walkShots + 2].Equals("settings", StringComparison.OrdinalIgnoreCase))
                MainWindow = new SettingsWindow();
            if (MainWindow.WindowState != WindowState.Maximized) MainWindow.ShowActivated = false;
            MainWindow.Show();
            RunShots(MainWindow);
            return;
        }
        MainWindow.Show();
        // --route <from> <to> [--route-roads map.hex] [--route-shot out.png]: tile editor army route (shot = PNG, then quit)
        if (MainWindow is CampaignTileWindow tileWindow && Flag("--route") is var ri and >= 0 && ri + 2 < rest.Length)
        {
            var shot = Value(Flag("--route-shot")) is { } sp ? Path.GetFullPath(sp) : null;
            var roadsHex = Value(Flag("--route-roads")) is { } rh ? Path.GetFullPath(rh) : null;
            _ = Dispatcher.InvokeAsync(async () =>
            {
                try { await tileWindow.RouteForAutomationAsync(rest[ri + 1], rest[ri + 2], roadsHex, shot); }
                catch (Exception ex) { ErrorDialog.Log("Route automation failed", ex); }
                if (shot is not null) Shutdown();
            });
        }
        if (rest.Length == 0) MainWindow.Loaded += async (_, _) => await UpdateWindow.CheckAtStartupAsync(MainWindow); // automation never

        // --painter --painter-selftest <out dir>: the terrain painter's sea tools and sessions (writes only into <out dir>)
        if (AppSettings.Current.DeveloperMode && MainWindow is MainWindow painterWindow && Value(Flag("--painter-selftest")) is { } painterDir)
            _ = painterWindow.SelfTestAsync(Path.GetFullPath(painterDir));
        if (!AppSettings.Current.DeveloperMode || MainWindow is not Scene.SceneWindow sceneWindow) return;
        var selftest = Flag("--selftest");
        if (selftest >= 0 && Value(selftest) is { } dir)
            _ = sceneWindow.SelfTestAsync(Path.GetFullPath(dir));
        var terrainTest = Flag("--terrain-selftest");
        if (terrainTest >= 0 && Value(terrainTest) is { } terrainDir)
            _ = sceneWindow.TerrainSelfTestAsync(Path.GetFullPath(terrainDir));
        var propsTest = Flag("--props-selftest");
        if (propsTest >= 0 && Value(propsTest) is { } propsDir)
            _ = sceneWindow.PropsSelfTestAsync(Path.GetFullPath(propsDir));
        foreach (var kind in new[] { "city", "region" })
        {
            var ti = Flag($"--{kind}-tour");
            if (ti >= 0 && ti + 1 < rest.Length)
                _ = sceneWindow.TourAsync(kind, Path.GetFullPath(rest[ti + 1]), ti + 2 < rest.Length && !rest[ti + 2].StartsWith("--") ? rest[ti + 2] : null);
        }
        var shots = Flag("--shots");
        if (shots >= 0 && shots + 2 < rest.Length)
            _ = sceneWindow.ShotsAsync(Path.GetFullPath(rest[shots + 1]), Path.GetFullPath(rest[shots + 2]));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { AppSettings.Current.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ErrorDialog.Log("Saving settings failed", ex); }
        base.OnExit(e);
    }
}
