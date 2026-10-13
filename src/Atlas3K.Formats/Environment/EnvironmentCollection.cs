using System.Globalization;
using System.Numerics;
using System.Xml.Linq;

namespace Atlas3K.Formats.Environment;

/// <summary>An ENVIRONMENT_SPHERES entry: inside the inner radius its group applies fully, fading out to the outer.</summary>
public sealed record EnvironmentSphere(string Lighting, Vector3 Centre, float InnerRadius, float OuterRadius)
{
    /// <summary>Weight of this sphere's group at a point: 1 inside the inner radius, 0 past the outer.</summary>
    public float Weight(Vector3 p)
    {
        var d = Vector3.Distance(p, Centre);
        if (d <= InnerRadius) return 1;
        if (d >= OuterRadius || OuterRadius <= InnerRadius) return 0;
        return 1 - (d - InnerRadius) / (OuterRadius - InnerRadius);
    }
}

/// <summary>
/// terrain/campaigns/&lt;map&gt;/environment_collection.xml: the global lighting group plus climate spheres (cold,
/// subtropical, temperate, arid) that override it near their centres. Paths name the summer (_su) groups; the
/// other seasons swap the suffix (_sp, _su, _ha, _au, _wi).
/// </summary>
public sealed record EnvironmentCollection(string GlobalLighting, IReadOnlyList<EnvironmentSphere> Spheres)
{
    public static EnvironmentCollection Parse(byte[] xml)
    {
        var root = XDocument.Load(new MemoryStream(xml)).Root ?? throw new InvalidDataException("empty environment collection");
        static float F(XElement e, string n) => float.Parse(e.Attribute(n)?.Value ?? "0", CultureInfo.InvariantCulture);
        var spheres = root.Descendants("SPHERE").Select(s => new EnvironmentSphere(
            s.Attribute("lighting")?.Value ?? "", new Vector3(F(s, "x"), F(s, "y"), F(s, "z")), F(s, "inner_radius"), F(s, "outer_radius"))).ToList();
        return new EnvironmentCollection(root.Attribute("global_lighting")?.Value ?? "", spheres);
    }

    /// <summary>"season_summer" / "summer" / "su" → the group file suffix ("su").</summary>
    public static string SeasonSuffix(string season)
    {
        var s = season.Replace("season_", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
        return s switch
        {
            "spring" or "sp" => "sp", "harvest" or "ha" => "ha", "autumn" or "au" => "au", "winter" or "wi" => "wi", _ => "su",
        };
    }

    /// <summary>A group path for another season: "…/temperate_su.environment_group" → "…/temperate_wi…".</summary>
    public static string ForSeason(string path, string season)
    {
        var suffix = SeasonSuffix(season);
        foreach (var s in new[] { "_sp.", "_su.", "_ha.", "_au.", "_wi." })
            if (path.Contains(s, StringComparison.OrdinalIgnoreCase))
                return path.Replace(s, "_" + suffix + ".", StringComparison.OrdinalIgnoreCase);
        return path;
    }
}
