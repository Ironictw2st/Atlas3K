using System.Diagnostics;
using System.Text;

namespace Atlas3K.Core.Campaign.Tiles;

/// <summary>
/// Compiles one campaign tile project with the kit's BOB, headless: the TerryTile processor on
/// raw_data/terrain/tiles/campaign/&lt;set&gt;/&lt;tile&gt;/&lt;tile&gt;.terry only (Load / Process (excluding heightmap) /
/// Process (heightmap) / Get rid of Terry tile data), outputs in working_data/terrain/tiles/campaign/&lt;set&gt;/&lt;tile&gt;/
/// and the rewritten database entry; then <see cref="TileDecompiler.FinishBobBuild"/> when the project came from
/// the decompiler. Needs the tile's database entry and _settings.bin in working_data/…/_tile_database (the
/// decompiler writes the entry; <see cref="EnsureSettings"/> copies _settings.bin).
/// <para>
/// Observed: BOB hangs at start-up (no log, no window) when a configured directory does not exist, and hangs in the
/// heightmap action when a link wants an offline blend without the neighbouring tiles; both are avoided here / by
/// the decompiler.
/// </para>
/// </summary>
public static class BobTileBuild
{
    public const string ConfigName = "_atlas3k_campaign_tile";

    public sealed record Result(bool Ok, bool TimedOut, TimeSpan Duration, string Log, string ErrorLog, IReadOnlyList<string> Written,
                                IReadOnlyList<string> Restored);

    /// <summary>Copies the campaign _settings.bin into the kit's working_data tile database when it has none (BOB's
    /// tile database must know the tile sets).</summary>
    public static bool EnsureSettings(string kitRoot, Func<byte[]?> settings)
    {
        var path = Path.Combine(kitRoot, "working_data", "terrain", "tiles", "campaign", "_tile_database", "_settings.bin");
        if (File.Exists(path)) return false;
        var bytes = settings() ?? throw new FileNotFoundException("campaign _settings.bin not found to copy into the kit");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return true;
    }

    public static async Task<Result> RunAsync(string kitRoot, string set, string name, TimeSpan timeout, CancellationToken cancel = default)
    {
        var bin = Path.Combine(kitRoot, "binaries");
        var exe = new[] { "bob.retail.x64.exe", "bob.modder.x64.exe" }.Select(e => Path.Combine(bin, e)).FirstOrDefault(File.Exists)
                  ?? throw new FileNotFoundException($"BOB not found in {bin}");
        var rel = $"terrain/tiles/campaign/{set}/{name}";
        var terry = Path.Combine(kitRoot, "raw_data", rel, name + ".terry");
        if (!File.Exists(terry)) throw new FileNotFoundException($"no tile project {terry}");
        var outDir = Path.Combine(kitRoot, "working_data", rel);
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(Path.Combine(kitRoot, "raw_data", "art", "prefabs", "campaign"));
        static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;");
        var config = new StringBuilder()
            .AppendLine("<bob_configuration>")
            .AppendLine("    <processors>\n        <processor>TerryTile</processor>\n    </processors>")
            .AppendLine("    <directories>")
            .AppendLine($"        <directory>{Esc($"<raw>/{rel}")}</directory>")
            .AppendLine($"        <directory>{Esc($"<working>/{rel}")}</directory>")
            .AppendLine($"        <directory>{Esc("<raw>/art/prefabs/campaign/")}</directory>")
            .AppendLine($"        <directory>{Esc("<working>/")}</directory>")
            .AppendLine("    </directories>")
            .AppendLine("    <global_rules/>\n    <retail>1</retail>\n    <silent>1</silent>\n    <show_errors>0</show_errors>\n    <no_progress>1</no_progress>")
            .AppendLine("    <fail_on_assert>0</fail_on_assert>\n    <scan_perforce>0</scan_perforce>\n    <merge_for_checkin_mode>3</merge_for_checkin_mode>")
            .AppendLine("    <keep_output>1</keep_output>\n    <load_asset_graph>0</load_asset_graph>\n    <clean_asset_graph>0</clean_asset_graph>\n    <get_latest>0</get_latest>")
            .AppendLine("    <selected_providers/>")
            .AppendLine($"    <selected_consumers>\n        <entry>{Esc($"<raw>/{rel}/{name}.terry")}</entry>\n    </selected_consumers>")
            .AppendLine("    <selected_actions/>")
            .AppendLine("</bob_configuration>");
        Directory.CreateDirectory(Path.Combine(bin, "BOB"));
        await File.WriteAllTextAsync(Path.Combine(bin, "BOB", $"{ConfigName}_configuration.xml"), config.ToString().Replace("\r\n", "\n"), cancel);

        var started = DateTime.Now;
        var sw = Stopwatch.StartNew();
        using var proc = Process.Start(new ProcessStartInfo(exe, $"/configuration:{ConfigName} /nosplashscreen /dont_stop_on_error")
        {
            WorkingDirectory = bin,
            UseShellExecute = false,
            // BOB writes its log to stdout too: keep it out of the caller's console (JSON output)
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        _ = proc.StandardOutput.ReadToEndAsync(cancel);
        _ = proc.StandardError.ReadToEndAsync(cancel);
        var timedOut = false;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            limit.CancelAfter(timeout);
            try { await proc.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { proc.Kill(entireProcessTree: true); } catch (Exception) { /* already gone */ }
            }
        }
        string Fresh(string file)
        {
            var p = Path.Combine(bin, file);
            if (!File.Exists(p) || File.GetLastWriteTime(p) < started.AddSeconds(-2)) return "";
            // BOB's child processes can still hold the log open for a moment after it exits.
            for (var attempt = 0; ; attempt++)
                try
                {
                    using var f = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    return new StreamReader(f).ReadToEnd();
                }
                catch (IOException) when (attempt < 20) { Thread.Sleep(250); }
        }
        var log = Fresh("bob.log");
        var error = Fresh("bob_error.log");
        var written = log.Split('\n').Where(l => l.StartsWith("Writing file: ", StringComparison.Ordinal))
            .Select(l => Path.GetFileName(l["Writing file: ".Length..].Trim())).ToList();
        var ok = !timedOut && proc.HasExited && proc.ExitCode == 0 && error.Trim().Length == 0 && log.Contains("action(s) were selected");
        IReadOnlyList<string> restored = [];
        if (ok && File.Exists(Path.Combine(kitRoot, "raw_data", rel, name + TileDecompiler.OriginalEntrySuffix)))
            restored = TileDecompiler.FinishBobBuild(kitRoot, set, name);
        return new Result(ok, timedOut, sw.Elapsed, log, error, written, restored);
    }
}
