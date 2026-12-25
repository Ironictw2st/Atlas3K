using System; using System.IO; using System.Reflection; using CAIME; using CAIME.TradeNetwork;
// hexproc <kit> <map.hex> <out dir>: pathfinding.ppd + trade_routes.ptd with CAIME's exporters; kit path set in memory only
static class P {
  [STAThread] static int Main(string[] a) {
    const BindingFlags F = BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Public;
    var pref = PreferencesViewModel.Instance;
    ((string[])typeof(PreferencesViewModel).GetField("asskitDirs",F).GetValue(pref))[(int)GameTemplate.Three_Kingdoms] = a[0];
    var map = new MapHexFile(); if (!map.Load(a[1])) { Console.WriteLine("load failed"); return 1; }
    Console.WriteLine($"{map.CampaignMapName} {map.MapWidth}x{map.MapHeight} land {map.LandRegions.Count} sea {map.SeaRegions.Count}");
    var p = new Project();
    typeof(Project).GetProperty("MapHexFile").SetValue(p,map); typeof(Project).GetProperty("Game").SetValue(p,GameTemplate.Three_Kingdoms);
    var db = new DatabaseViewModel(); var ok = db.Initialise(GameTemplate.Three_Kingdoms, a[1], map); Console.WriteLine("db " + ok + " kit " + pref.GetAssKitPath(GameTemplate.Three_Kingdoms));
    if (!ok) return 1;
    typeof(Project).GetProperty("Database").SetValue(p,db);
    var o = a[2].TrimEnd('\\') + "\\"; Directory.CreateDirectory(o + "debug");
    var r = PathfindingExporter.Export(p,o,o+"debug\\"); Console.WriteLine("ppd " + r);
    var t = TradeRoutesProcessor.Export(p,o.TrimEnd('\\')); Console.WriteLine("ptd " + t);
    return r && t ? 0 : 1;
  } }
