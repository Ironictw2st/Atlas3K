using System.Globalization;
using System.Numerics;
using System.Xml.Linq;

namespace Atlas3K.Formats.Environment;

/// <summary>
/// One keyframe of an .environment_group (one &lt;environment&gt;): every numeric attribute flattened to
/// "element.attribute" (colour children as "element.child.r/g/b/a"), the string attributes kept as text.
/// Example keys: "lighting.sun_direction_elevation", "lighting.sun_colour.r", "fog.density", "fog.colour.g",
/// "sunsky.horizon_colour.b", "tone_mapping.brightness", "post_processing.contrast_r".
/// </summary>
public sealed record EnvironmentKey(float TimeOfDay, IReadOnlyDictionary<string, float> Values, IReadOnlyDictionary<string, string> Text)
{
    public float Get(string key, float fallback = 0) => Values.TryGetValue(key, out var v) ? v : fallback;
    public string? GetText(string key) => Text.GetValueOrDefault(key);
}

/// <summary>
/// A campaign .environment_group (terrain/campaigns/&lt;map&gt;/lighting/...): the game's lighting, fog, sky, water
/// colours and grading per time of day (vanilla: keyframes at 4, 8, 12, 16, 20, 24 h; the group's own time_of_day,
/// 16, is the campaign's default). <see cref="At"/> interpolates every numeric value between the keyframes.
/// </summary>
public sealed class EnvironmentGroup
{
    public float DefaultTimeOfDay { get; }
    public IReadOnlyList<EnvironmentKey> Keys { get; }

    private EnvironmentGroup(float defaultTime, IReadOnlyList<EnvironmentKey> keys)
    {
        DefaultTimeOfDay = defaultTime;
        Keys = keys;
    }

    public static EnvironmentGroup Parse(byte[] xml) => Parse(XDocument.Load(new MemoryStream(xml)));

    public static EnvironmentGroup Load(string path) => Parse(XDocument.Load(path));

    public static EnvironmentGroup Parse(XDocument doc)
    {
        var root = doc.Root ?? throw new InvalidDataException("empty environment group");
        var keys = new List<EnvironmentKey>();
        foreach (var env in root.Descendants("environment"))
        {
            var values = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            var text = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in env.Attributes()) Put(a.Name.LocalName, a.Value, values, text);
            foreach (var part in env.Elements())
                Flatten(part.Name.LocalName, part, values, text);
            keys.Add(new EnvironmentKey(F(env.Attribute("time_of_day")?.Value) ?? 0, values, text));
        }
        keys.Sort((a, b) => a.TimeOfDay.CompareTo(b.TimeOfDay));
        return new EnvironmentGroup(F(root.Attribute("time_of_day")?.Value) ?? 16, keys);
    }

    private static void Flatten(string prefix, XElement e, Dictionary<string, float> values, Dictionary<string, string> text)
    {
        foreach (var a in e.Attributes())
        {
            if (a.Name.LocalName == "serialise_version") continue;
            Put(prefix + "." + a.Name.LocalName, a.Value, values, text);
        }
        foreach (var child in e.Elements())
        {
            if (child.Name.LocalName == "component_common") continue;
            Flatten(prefix + "." + child.Name.LocalName, child, values, text);
        }
    }

    private static void Put(string key, string raw, Dictionary<string, float> values, Dictionary<string, string> text)
    {
        if (F(raw) is { } f) values[key] = f;
        else if (raw is "true" or "false") values[key] = raw == "true" ? 1 : 0;
        else text[key] = raw;
    }

    private static float? F(string? s) =>
        s is not null && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>
    /// The state at a time of day (hours, wrapped to 0..24): numeric values interpolated linearly between the two
    /// surrounding keyframes (across midnight too); text from the nearer one.
    /// </summary>
    public EnvironmentKey At(float timeOfDay)
    {
        if (Keys.Count == 0) return new EnvironmentKey(timeOfDay, new Dictionary<string, float>(), new Dictionary<string, string>());
        if (Keys.Count == 1) return Keys[0];
        var t = ((timeOfDay % 24) + 24) % 24;
        var next = -1;
        for (var i = 0; i < Keys.Count && next < 0; i++)
            if (Keys[i].TimeOfDay >= t) next = i;
        EnvironmentKey a, b;
        float ta, tb;
        if (next < 0) { a = Keys[^1]; ta = a.TimeOfDay; b = Keys[0]; tb = b.TimeOfDay + 24; }
        else if (next == 0) { a = Keys[^1]; ta = a.TimeOfDay - 24; b = Keys[0]; tb = b.TimeOfDay; }
        else { a = Keys[next - 1]; ta = a.TimeOfDay; b = Keys[next]; tb = b.TimeOfDay; }
        var w = tb - ta < 1e-4f ? 0 : Math.Clamp((t - ta) / (tb - ta), 0, 1);
        return Lerp(a, b, w, t);
    }

    /// <summary>Linear mix of two keyframes (keys missing from one side keep the other's value).</summary>
    public static EnvironmentKey Lerp(EnvironmentKey a, EnvironmentKey b, float w, float? time = null)
    {
        var values = new Dictionary<string, float>(a.Values, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, vb) in b.Values)
            values[k] = a.Values.TryGetValue(k, out var va) ? va + (vb - va) * w : vb;
        var text = new Dictionary<string, string>(w < 0.5f ? a.Text : b.Text, StringComparer.OrdinalIgnoreCase);
        return new EnvironmentKey(time ?? a.TimeOfDay + (b.TimeOfDay - a.TimeOfDay) * w, values, text);
    }
}

/// <summary>A colour from flattened keys "prefix.r/g/b".</summary>
public static class EnvironmentKeyExtensions
{
    public static Vector3 Colour(this EnvironmentKey k, string prefix, Vector3 fallback = default) =>
        k.Values.ContainsKey(prefix + ".r")
            ? new Vector3(k.Get(prefix + ".r"), k.Get(prefix + ".g"), k.Get(prefix + ".b"))
            : fallback;

    /// <summary>The direction light travels (from the sun to the ground), x east, y up, z north. Azimuth in
    /// degrees from north towards east, elevation above the horizon.</summary>
    public static Vector3 SunDirection(this EnvironmentKey k)
    {
        var az = k.Get("lighting.sun_direction_azimuth", 135) * MathF.PI / 180;
        var el = k.Get("lighting.sun_direction_elevation", 45) * MathF.PI / 180;
        var toSun = new Vector3(MathF.Sin(az) * MathF.Cos(el), MathF.Sin(el), MathF.Cos(az) * MathF.Cos(el));
        return -Vector3.Normalize(toSun);
    }
}
