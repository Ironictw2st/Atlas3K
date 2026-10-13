using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas3K.Core;
using Atlas3K.Core.Assets;
using Atlas3K.Core.Campaign.Tiles;
using Atlas3K.Core.Campaign.TileMapCheck;
using Atlas3K.Core.Rendering;
using Atlas3K.Formats.Maps;

/// <summary>
/// tile-* commands: the campaign tile library itself (what is inside terrain/tiles/campaign/&lt;set&gt;/&lt;tile&gt;/),
/// as opposed to tiles-* which edit the tile map. JSON out; <c>--mod-pack</c> / <c>--asset-root</c> as asset-*.
/// </summary>
static class TileLibraryCommands
{
    public static readonly HashSet<string> Names = ["tile-list", "tile-info", "tile-preview", "tile-decompile", "tile-db", "tile-finish", "tile-build", "tile-mesh-dump", "tile-native", "tile-build-native"];

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static int Run(ProjectPaths paths, string command, string[] a)
    {
        var args = new Args(a);
        try
        {
            var db = TileMapValidator.LoadDatabase(paths, args.Option("--database"));
            JsonNode result = command switch
            {
                "tile-list" => List(db, args),
                "tile-info" => Info(Library(paths, a), db, args.Positional(0, "tile folder (set/tile)"), args),
                "tile-preview" => Preview(paths, Library(paths, a), db, args.Positional(0, "tile folder (set/tile)"), args),
                "tile-db" => DbEntry(args),
                "tile-finish" => Finish(args),
                "tile-build" => BuildWithBob(args),
                "tile-mesh-dump" => MeshDump(args),
                "tile-native" => Native(args),
                "tile-build-native" => BuildNative(paths, args),
                "tile-decompile" => Decompile(Library(paths, a), db, args.Positional(0, "tile folder (set/tile)"), args),
                _ => throw new ArgumentException(command),
            };
            Console.WriteLine(result.ToJsonString(Indented));
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Console.WriteLine(new JsonObject { ["error"] = ex.Message, ["type"] = ex.GetType().Name }.ToJsonString(Indented));
            return 1;
        }
    }

    private static ModelLibrary Library(ProjectPaths paths, string[] a)
    {
        IEnumerable<string> All(string name) => a.Select((s, i) => (s, i)).Where(t => t.s == name && t.i + 1 < a.Length).Select(t => a[t.i + 1]);
        return ModelLibrary.ForGame(paths, All("--asset-root"), All("--mod-pack"));
    }

    /// <summary>Every tile of the database (optionally one tile set / a name filter), with size, mask and folders.</summary>
    private static JsonNode List(CampaignTileDatabase db, Args args)
    {
        var set = args.Option("--set");
        var filter = args.Option("--filter");
        var tiles = db.Tiles.Where(t => set is null || t.TileSet.Equals(set, StringComparison.OrdinalIgnoreCase))
            .Where(t => filter is null || t.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        || t.Variations.Any(v => v.Location.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return new JsonObject
        {
            ["tile_sets"] = new JsonArray(db.TileSets.Select(s => (JsonNode)new JsonObject
            {
                ["name"] = s.Name, ["colour"] = $"#{s.Rgb:X6}", ["tiles"] = db.Tiles.Count(t => t.TileSet.Equals(s.Name, StringComparison.OrdinalIgnoreCase)),
            }).ToArray()),
            ["count"] = tiles.Count,
            ["tiles"] = new JsonArray(tiles.Select(t => (JsonNode)new JsonObject
            {
                ["name"] = t.Name, ["set"] = t.TileSet, ["size"] = $"{t.Width}x{t.Height}", ["masked"] = t.Mask.Length > 0,
                ["folders"] = new JsonArray(t.Variations.Select(v => (JsonNode)Short(v.Location)).Distinct().ToArray()),
            }).ToArray()),
        };
    }

    private static string Short(string location) => TileContent.NormaliseFolder(location)[TileContent.Root.Length..];

    private static JsonNode Info(ModelLibrary lib, CampaignTileDatabase db, string folder, Args args)
    {
        var t = TileContent.Load(lib.Source, folder, db, 64);
        var tile = t.Tile;
        var node = new JsonObject
        {
            ["folder"] = t.Folder, ["in_database"] = tile is not null, ["size"] = $"{t.Width}x{t.Height}",
            ["files"] = new JsonObject(t.Files.Where(f => f.Bytes > 0).Select(f => KeyValuePair.Create(f.Name, (JsonNode?)f.Bytes))),
            ["hf"] = t.Hf is null ? null : new JsonObject
            {
                ["width"] = t.HfWidth, ["height"] = t.HfHeight,
                ["min"] = Math.Round(t.Hf.Min(), 3), ["max"] = Math.Round(t.Hf.Max(), 3),
            },
            ["texture_set"] = new JsonArray(t.Layers.Take(4).Select(l => (JsonNode)l).ToArray()),
            ["props"] = t.Props.Count, ["vfx"] = t.Vfx, ["point_lights"] = t.Lights,
            ["prop_models"] = new JsonObject(t.Props.GroupBy(p => p.Path, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count())
                .Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count()))),
            ["custom_mesh"] = t.CustomMesh, ["river"] = t.RiverMesh is not null,
            ["problems"] = new JsonArray(t.Problems.Select(p => (JsonNode)p).ToArray()),
        };
        if (args.Flag("--props"))
            node["prop_list"] = new JsonArray(t.Props.Select(p => (JsonNode)new JsonObject
            {
                ["path"] = p.Path, ["height_mode"] = p.HeightMode, ["seasons"] = p.Seasons,
                ["at"] = new JsonArray((JsonNode)Math.Round(p.Local.M41, 2), Math.Round(p.Local.M42, 2), Math.Round(p.Local.M43, 2)),
                ["scale"] = Math.Round(p.Scale, 3),
            }).ToArray());
        if (tile is not null)
        {
            node["tile"] = new JsonObject
            {
                ["name"] = tile.Name, ["set"] = tile.TileSet, ["file"] = tile.File, ["version"] = tile.Version,
                ["colour"] = $"#{tile.Rgb:X6}", ["random_rotatable"] = tile.RandomRotatable, ["use_alt_lf"] = tile.UseAltLf,
                ["mask"] = tile.Mask.Length == 0 ? null : MaskRows(tile),
                ["variations"] = new JsonArray(tile.Variations.Select(v => (JsonNode)new JsonObject
                {
                    ["name"] = v.Name, ["folder"] = Short(v.Location), ["climate"] = v.Climate,
                    ["texture_set"] = new JsonArray(v.TextureLayers.Take(4).Select(l => (JsonNode)l).ToArray()),
                }).ToArray()),
                ["links"] = new JsonArray(tile.Links.Select(l => (JsonNode)new JsonObject
                {
                    ["set"] = l.LinkSet, ["x"] = l.X, ["y"] = l.Y, ["base"] = $"{l.BaseX},{l.BaseY}", ["entry"] = l.IsEntry, ["test"] = l.Test,
                }).ToArray()),
                ["link_targets"] = new JsonArray(tile.LinkTargets.Select(l => (JsonNode)$"{l.TargetSet} @ {l.X},{l.Y}").ToArray()),
            };
        }
        return node;
    }

    /// <summary>The mask as rows, north first ('1' = valid sub-tile).</summary>
    private static JsonArray MaskRows(CampaignTile t) =>
        new(Enumerable.Range(0, t.Height).Select(r => (JsonNode)t.Mask.Substring(r * t.Width, Math.Min(t.Width, t.Mask.Length - r * t.Width))).ToArray());

/// <summary>
    /// A compiled tile back to a Terry tile project in &lt;kit&gt;/raw_data/terrain/tiles/campaign/&lt;set&gt;/&lt;name&gt; plus its
    /// tile database entry in working_data. --kit is required (nothing is written to a kit by default);
    /// --as set/name writes a copy under another name.
    /// </summary>
    private static JsonNode Decompile(ModelLibrary lib, CampaignTileDatabase db, string folder, Args args)
    {
        var kit = args.Option("--kit") ?? throw new ArgumentException("--kit <assembly kit root> is required");
        string? set = null, name = null;
        if (args.Option("--as") is { } target)
        {
            var parts = target.Replace('\\', '/').Trim('/').Split('/');
            if (parts.Length != 2) throw new ArgumentException("--as takes set/name");
            (set, name) = (parts[0], parts[1]);
        }
        var r = TileDecompiler.Decompile(lib.Source, folder, kit, db, set, name, args.Flag("--overwrite"));
        return new JsonObject
        {
            ["project"] = r.ProjectDir, ["terry"] = r.TerryFile, ["database_entry"] = r.DatabaseEntry,
            ["files"] = new JsonArray(r.Files.Select(f => (JsonNode)f).ToArray()),
            ["notes"] = new JsonArray(r.Notes.Select(n => (JsonNode)n).ToArray()),
        };
    }

/// <summary>After BOB built a decompiled project: restore the database flags BOB rewrites (TileDecompiler.FinishBobBuild).</summary>
    private static JsonNode Finish(Args args)
    {
        var kit = args.Option("--kit") ?? throw new ArgumentException("--kit <assembly kit root> is required");
        var parts = args.Positional(0, "set/tile").Replace('\\', '/').Trim('/').Split('/');
        if (parts.Length != 2) throw new ArgumentException("give set/tile");
        var changed = TileDecompiler.FinishBobBuild(kit, parts[0], parts[1]);
        return new JsonObject { ["restored"] = new JsonArray(changed.Select(c => (JsonNode)c).ToArray()) };
    }

    /// <summary>Compiles a kit tile project with the kit's BOB (TerryTile), then restores the decompiled DB flags.</summary>
    private static JsonNode BuildWithBob(Args args)
    {
        var kit = args.Option("--kit") ?? throw new ArgumentException("--kit <assembly kit root> is required");
        var parts = args.Positional(0, "set/tile").Replace('\\', '/').Trim('/').Split('/');
        if (parts.Length != 2) throw new ArgumentException("give set/tile");
        var r = BobTileBuild.RunAsync(kit, parts[0], parts[1], TimeSpan.FromMinutes(5)).GetAwaiter().GetResult();
        return new JsonObject
        {
            ["ok"] = r.Ok, ["timed_out"] = r.TimedOut, ["seconds"] = Math.Round(r.Duration.TotalSeconds, 1),
            ["written"] = new JsonArray(r.Written.Distinct().Select(w => (JsonNode)w).ToArray()),
            ["restored"] = new JsonArray(r.Restored.Select(w => (JsonNode)w).ToArray()),
            ["error_log"] = r.ErrorLog.Trim(),
        };
    }

    /// <summary>
    /// The whole native campaign tile build (CampaignTileBuild) of a kit project into --out (default a temp folder;
    /// --to-working-data writes into the kit's working_data like BOB). --compare byte-compares every file with the
    /// kit's working_data copies (a BOB build), masking nothing.
    /// </summary>
    private static JsonNode BuildNative(ProjectPaths paths, Args args)
    {
        var kit = args.Option("--kit") ?? throw new ArgumentException("--kit <assembly kit root> is required");
        var parts = args.Positional(0, "set/tile").Replace('\\', '/').Trim('/').Split('/');
        if (parts.Length != 2) throw new ArgumentException("give set/tile");
        var outRoot = args.Flag("--to-working-data") ? Path.Combine(kit, "working_data")
            : args.Option("--out") ?? Path.Combine(Path.GetTempPath(), "atlas3k_tile_build", parts[0] + "_" + parts[1]);
        var r = CampaignTileBuild.Build(kit, parts[0], parts[1], outRoot, paths.GameDataDir);
        var node = new JsonObject
        {
            ["out"] = r.OutTileDir, ["database_entry"] = r.DatabaseEntry,
            ["files"] = new JsonArray(r.Files.Select(f => (JsonNode)f).ToArray()),
            ["notes"] = new JsonArray(r.Notes.Select(n => (JsonNode)n).ToArray()),
        };
        if (args.Flag("--compare"))
        {
            var bobTile = Path.Combine(kit, "working_data", "terrain", "tiles", "campaign", parts[0], parts[1]);
            var cmp = new JsonObject();
            foreach (var f in r.Files.Append("../_tile_database/" + Path.GetFileName(r.DatabaseEntry)))
            {
                var mine = f.StartsWith("../") ? r.DatabaseEntry : Path.Combine(r.OutTileDir, f);
                var bob = f.StartsWith("../") ? Path.Combine(kit, TileDecompiler.DatabaseRoot, Path.GetFileName(r.DatabaseEntry)) : Path.Combine(bobTile, f);
                if (!File.Exists(bob)) { cmp[f] = "no BOB copy"; continue; }
                var x = File.ReadAllBytes(mine);
                var y = File.ReadAllBytes(bob);
                var diff = Enumerable.Range(0, Math.Min(x.Length, y.Length)).Count(i => x[i] != y[i]) + Math.Abs(x.Length - y.Length);
                cmp[f] = diff == 0 ? "identical" : $"{diff} bytes differ ({x.Length} vs {y.Length})";
            }
            foreach (var f in Directory.Exists(bobTile) ? Directory.GetFiles(bobTile).Select(Path.GetFileName) : [])
                if (!r.Files.Contains(f!)) cmp[f!] = "only in BOB's build";
            node["compare"] = cmp;
        }
        return node;
    }

    /// <summary>Native campaign tile meshes from a Terry tile project folder (--out dir), compared with --bob dir.</summary>
    private static JsonNode Native(Args args)
    {
        var dir = args.Positional(0, "tile project folder");
        var terry = Directory.GetFiles(dir, "*.terry").Single();
        var project = Atlas3K.Core.Battle.Build.Meshes.TerryTileProject.Load(terry);
        var outDir = args.Option("--out") ?? Path.Combine(Path.GetTempPath(), "atlas3k_tile_native");
        CampaignTileMeshes.HalfPositions = args.Flag("--half");
        Directory.CreateDirectory(outDir);
        var result = new JsonObject();
        foreach (var (mode, file) in new[] { (Atlas3K.Core.Battle.Build.Meshes.BattleTileMeshBuilder.Mode.Outfield, "outfield_mesh.rigid_model_v2"),
                                             (Atlas3K.Core.Battle.Build.Meshes.BattleTileMeshBuilder.Mode.Mesh, "mesh.rigid_model_v2") })
        {
            var bytes = CampaignTileMeshes.Build(project, mode);
            File.WriteAllBytes(Path.Combine(outDir, file), bytes);
            var node = new JsonObject { ["bytes"] = bytes.Length };
            if (args.Option("--bob") is { } bob && File.Exists(Path.Combine(bob, file)))
            {
                var other = File.ReadAllBytes(Path.Combine(bob, file));
                var diff = Enumerable.Range(0, Math.Min(bytes.Length, other.Length)).Where(i => bytes[i] != other[i]).ToList();
                node["bob_bytes"] = other.Length;
                node["differing_bytes"] = diff.Count + Math.Abs(bytes.Length - other.Length);
                node["first_diffs"] = new JsonArray(diff.Take(16).Select(i => (JsonNode)$"0x{i:x}").ToArray());
            }
            result[file] = node;
        }
        // bmd_data.bin from the project's layer(s)
        {
            var packs = Atlas3K.Formats.Packs.PackSet.OpenVanilla(Atlas3K.Core.Defaults.GameData);
            var models = Atlas3K.Core.Assets.ModelLibrary.ForGame(new Atlas3K.Core.ProjectPaths());
            var builder = new Atlas3K.Core.Campaign.Props.GlobalPropsBuilder(packs, project.TilesWide * 128, project.TilesHigh * 128);
            var layer = Directory.GetFiles(dir, "*.layer").Single();
            var kitRaw = Path.GetFullPath(Path.Combine(dir, "..", "..", "..", "..", ".."));
            var catalog = Atlas3K.Core.Battle.Build.Bmd.BmdMetaCatalog.FromKit(kitRaw, campaign: true);
            var bmd = builder.BuildTileBody("tile", layer, catalog.Types, catalog.Checksum,
                path => models.Load(path)?.Lods.SelectMany(l => l).Any(m => m.TerrainOffset > 0) == true ? "BHM_CUSTOM_VERTEX_OFFSETTING" : null);
            File.WriteAllBytes(Path.Combine(outDir, "bmd_data.bin"), bmd);
            var node = new JsonObject { ["bytes"] = bmd.Length, ["notes"] = new JsonArray(builder.Notes.Select(n => (JsonNode)n).ToArray()) };
            if (args.Option("--bob") is { } bd && File.Exists(Path.Combine(bd, "bmd_data.bin")))
            {
                var other = File.ReadAllBytes(Path.Combine(bd, "bmd_data.bin"));
                node["bob_bytes"] = other.Length;
                node["identical"] = other.AsSpan().SequenceEqual(bmd);
                node["first_diff"] = Enumerable.Range(0, Math.Min(bmd.Length, other.Length)).FirstOrDefault(i => bmd[i] != other[i], -1);
                var x = Atlas3K.Formats.Props.BmdBody.Parse(bmd);
                var y = Atlas3K.Formats.Props.BmdBody.Parse(other);
                string Sec(string n, List<byte[]> l1, List<byte[]> l2)
                {
                    var i = Enumerable.Range(0, Math.Min(l1.Count, l2.Count)).FirstOrDefault(k => !l1[k].AsSpan().SequenceEqual(l2[k]), -1);
                    var detail = i < 0 ? "" : $" first diff record {i} ({l1[i].Length} vs {l2[i].Length} bytes, at +{Enumerable.Range(0, Math.Min(l1[i].Length, l2[i].Length)).FirstOrDefault(k => l1[i][k] != l2[i][k], -1)})";
                    return $"{n}: {l1.Count} vs {l2.Count}{detail}";
                }
                node["sections"] = new JsonArray(
                    (JsonNode)$"paths: {string.Join("|", x.PropPaths)} vs {string.Join("|", y.PropPaths)}",
                    Sec("props", x.Props, y.Props), Sec("vfx", x.Vfx, y.Vfx), Sec("lights", x.PointLights, y.PointLights),
                    Sec("sounds", x.Sounds, y.Sounds), Sec("scenes", x.CompositeScenes, y.CompositeScenes), Sec("probes", x.LightProbes, y.LightProbes),
                    Sec("poly", x.PolyMeshes, y.PolyMeshes), $"trailing {x.Trailing.Length} vs {y.Trailing.Length}");
            }
            result["bmd_data.bin"] = node;
        }
        if (args.Option("--bob") is { } bobDir && File.Exists(Path.Combine(bobDir, "hf_height_map.compressed_map")))
        {
            var bob = File.ReadAllBytes(Path.Combine(bobDir, "hf_height_map.compressed_map"));
            var hf = new JsonObject();
            foreach (var mode in new[] { Atlas3K.Core.Battle.Build.Meshes.BattleTileMeshBuilder.Mode.Mesh, Atlas3K.Core.Battle.Build.Meshes.BattleTileMeshBuilder.Mode.Outfield })
                for (var lod = 0; lod < 3; lod++)
                {
                    var mine = CampaignTileMeshes.HfMap(project, mode, lod);
                    var same = mine.Length == bob.Length && mine.AsSpan().SequenceEqual(bob);
                    hf[$"{mode}{lod}"] = same ? "identical" : $"{mine.Length} vs {bob.Length} bytes";
                    File.WriteAllBytes(Path.Combine(outDir, $"hf_{mode}{lod}.compressed_map"), mine);
                    if (same) File.WriteAllBytes(Path.Combine(outDir, "hf_height_map.compressed_map"), mine);
                }
            result["hf_height_map"] = hf;
        }
        return result;
    }

    /// <summary>A tile mesh file's LODs: distances, vertices (x, y, z) and indices (research: native campaign meshes).</summary>
    private static JsonNode MeshDump(Args args)
    {
        var path = args.Positional(0, ".rigid_model_v2 path");
        var bytes = File.ReadAllBytes(path);
        var model = Atlas3K.Formats.Models.RigidModel.Read(bytes);
        var max = int.Parse(args.Option("--max") ?? "100000", CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["bytes"] = bytes.Length,
            ["lods"] = new JsonArray(model.Lods.Select((l, i) => (JsonNode)new JsonObject
            {
                ["lod"] = i,
                ["meshes"] = new JsonArray(l.Meshes.Select(m => (JsonNode)new JsonObject
                {
                    ["vertices"] = m.VertexCount, ["indices"] = m.Indices.Length,
                    ["positions"] = new JsonArray(m.Positions.Take(max * 3).Select(p => (JsonNode)Math.Round(p, 4)).ToArray()),
                    ["index_list"] = new JsonArray(m.Indices.Take(max).Select(p => (JsonNode)(int)p).ToArray()),
                }).ToArray()),
            }).ToArray()),
        };
    }

    /// <summary>Every field of a tile database file (.bin path).</summary>
    private static JsonNode DbEntry(Args args)
    {
        var t = CampaignTileRecord.Read(File.ReadAllBytes(args.Positional(0, "tile database .bin")));
        return JsonSerializer.SerializeToNode(t, new JsonSerializerOptions { IncludeFields = true })!;
    }

    private static JsonNode Preview(ProjectPaths paths, ModelLibrary lib, CampaignTileDatabase db, string folder, Args args)
    {
        double D(string name, double fallback) => args.Option(name) is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : fallback;
        var t = TileContent.Load(lib.Source, folder, db, 512);
        var arrays = TileScene.LoadArrays(paths, lib);
        var options = new TileSceneOptions(
            Ground: !args.Flag("--no-ground"), Props: !args.Flag("--no-props"), CustomMesh: !args.Flag("--no-custom"),
            River: !args.Flag("--no-river"), LandMesh: args.Flag("--land-mesh"), Season: args.Option("--season") ?? "summer",
            ClimateGroup: args.Option("--climate-group"));
        var meshes = TileScene.Build(t, lib, arrays, options);
        var size = (int)D("--size", 768);
        var top = args.Flag("--top");
        var render = new ModelPreview.Options(size, top ? 0 : D("--yaw", 30), top ? 89.9 : D("--pitch", 40), TextureSize: 256);
        var outPath = args.Option("--out") ?? Path.Combine(Path.GetTempPath(), "atlas3k_tile_" + Short(t.Folder).Replace('/', '_') + ".png");
        File.WriteAllBytes(outPath, TileScene.PreviewPng(meshes, render));
        return new JsonObject
        {
            ["png"] = outPath, ["folder"] = t.Folder, ["size"] = $"{t.Width}x{t.Height}",
            ["meshes"] = meshes.Count, ["props"] = t.Props.Count, ["texture_arrays"] = arrays is not null,
            ["problems"] = new JsonArray(t.Problems.Select(p => (JsonNode)p).ToArray()),
        };
    }

    private sealed class Args(IEnumerable<string> raw)
    {
        private static readonly string[] Flags = ["--props", "--half", "--compare", "--to-working-data", "--overwrite", "--no-ground", "--no-props", "--no-custom", "--no-river", "--land-mesh", "--top"];
        private readonly List<string> _a = raw.ToList();

        public string? Option(string name)
        {
            var i = _a.FindIndex(s => s.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (i < 0) return null;
            return i + 1 < _a.Count ? _a[i + 1] : throw new ArgumentException($"{name} needs a value");
        }

        public bool Flag(string name) => _a.Contains(name, StringComparer.OrdinalIgnoreCase);

        public string Positional(int index, string what)
        {
            var positional = new List<string>();
            for (var i = 0; i < _a.Count; i++)
            {
                if (!_a[i].StartsWith("--", StringComparison.Ordinal)) { positional.Add(_a[i]); continue; }
                if (!Flags.Contains(_a[i], StringComparer.OrdinalIgnoreCase)) i++;
            }
            return index < positional.Count ? positional[index] : throw new ArgumentException($"missing {what}");
        }
    }
}
