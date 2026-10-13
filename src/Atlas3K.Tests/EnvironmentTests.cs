using System.Numerics;
using Atlas3K.Formats.Environment;

namespace Atlas3K.Tests;

/// <summary>Campaign lighting: .environment_group keyframes and environment_collection.xml spheres.</summary>
public class EnvironmentTests
{
    private static readonly string Lighting = Path.Combine(Path.GetDirectoryName(TestKits.VanillaPaths.VanillaRoot)!,
        "terrain", "campaigns", "3k_main_map", "lighting");

    [Fact]
    public void EveryVanillaGroup_ParsesSixKeyframes()
    {
        if (!Directory.Exists(Lighting)) return;
        var files = Directory.GetFiles(Lighting, "*.environment_group", SearchOption.AllDirectories);
        Assert.True(files.Length >= 25);
        foreach (var f in files)
        {
            var g = EnvironmentGroup.Load(f);
            Assert.Equal([4f, 8, 12, 16, 20, 24], g.Keys.Select(k => k.TimeOfDay));
            Assert.All(g.Keys, k =>
            {
                Assert.True(k.Values.ContainsKey("lighting.sun_colour.r"), f);
                Assert.True(k.Values.ContainsKey("fog.density"), f);
                Assert.True(k.Values.ContainsKey("lighting.ambient_cube_top.b"), f);
            });
        }
    }

    [Fact]
    public void At_InterpolatesAndWrapsMidnight()
    {
        var path = Path.Combine(Lighting, "global_su.environment_group");
        if (!File.Exists(path)) return;
        var g = EnvironmentGroup.Load(path);
        Assert.Equal(16, g.DefaultTimeOfDay);
        var k12 = g.Keys.Single(k => k.TimeOfDay == 12);
        var k16 = g.Keys.Single(k => k.TimeOfDay == 16);
        var at14 = g.At(14).Get("lighting.sun_direction_elevation");
        Assert.Equal((k12.Get("lighting.sun_direction_elevation") + k16.Get("lighting.sun_direction_elevation")) / 2, at14, 3);
        Assert.Equal(k16.Get("fog.density"), g.At(16).Get("fog.density"), 4);
        // 2 h lies between 24 (= 0) and 4.
        var k24 = g.Keys.Single(k => k.TimeOfDay == 24);
        var k4 = g.Keys.Single(k => k.TimeOfDay == 4);
        Assert.Equal((k24.Get("fog.density") + k4.Get("fog.density")) / 2, g.At(2).Get("fog.density"), 3);
        Assert.Equal(g.At(26).Get("fog.density"), g.At(2).Get("fog.density"), 5);
        Assert.True(g.At(12).SunDirection().Y < 0);
        Assert.Equal(1, g.At(12).SunDirection().Length(), 4);
    }

    [Fact]
    public void Collection_ReadsSpheresAndSeasons()
    {
        var path = Path.Combine(Path.GetDirectoryName(Lighting)!, "environment_collection.xml");
        if (!File.Exists(path)) return;
        var c = EnvironmentCollection.Parse(File.ReadAllBytes(path));
        Assert.EndsWith("global_su.environment_group", c.GlobalLighting);
        Assert.Equal(6, c.Spheres.Count);
        var s = c.Spheres[0];
        Assert.Equal(1, s.Weight(s.Centre));
        Assert.Equal(0, s.Weight(s.Centre + new Vector3(s.OuterRadius + 1, 0, 0)));
        Assert.Equal("terrain/x/cold_wi.environment_group", EnvironmentCollection.ForSeason("terrain/x/cold_su.environment_group", "season_winter"));
        Assert.Equal("ha", EnvironmentCollection.SeasonSuffix("harvest"));
    }
}
