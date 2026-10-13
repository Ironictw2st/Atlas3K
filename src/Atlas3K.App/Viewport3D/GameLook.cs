using System.Numerics;
using Atlas3K.Formats.Environment;

namespace Atlas3K.App.Viewport3D;

/// <summary>
/// The game's campaign look for one moment, ready for the shaders: sun, ambient cube, height fog, Reinhard tone map
/// and colour grading, sky gradient. Built from an .environment_group keyframe with the formulas recovered from the
/// game's compiled shaders (docs/game_shaders.md §7: dx11_directionallight *_campaign, dx11_battlefog,
/// hdr_to_screen, dx11_skydome).
/// </summary>
public sealed record GameLook
{
    /// <summary>Ω/π of the 0.25° sun disc: sun radiance → diffuse irradiance / π.</summary>
    public const float SunOmegaOverPi = 1.904e-5f;

    public Vector3 ToSun { get; init; } = Vector3.Normalize(new Vector3(-0.35f, 0.8f, -0.45f));
    /// <summary>sun_colour × sun_colour_scale × Ω/π.</summary>
    public Vector3 Sun { get; init; } = new(1.8f);
    /// <summary>Ambient cube × ambient_fudge_factor: +x, −x, +y, −y, +z, −z.</summary>
    public Vector3[] Ambient { get; init; } = [new(0.9f), new(0.9f), new(1f), new(0.6f), new(0.9f), new(0.9f)];
    public bool Fog { get; init; } = true;
    public float FogDensity { get; init; } = 1;
    public float FogHeightDensity { get; init; } = 0.5f;
    public float FogBottom { get; init; }
    public float FogTop { get; init; } = 5;
    public float FogClear { get; init; }
    /// <summary>Lit fog colour: colour × (sun + top ambient).</summary>
    public Vector3 FogColour { get; init; } = new(0.8f);
    /// <summary>World units of the viewport per fog distance unit (fog density scales distances).</summary>
    public float FogScale { get; init; } = 1;
    public float Brightness { get; init; } = 0.7f;
    public float Burn { get; init; } = 0.13f;
    public float Exposure { get; init; } = 1;
    public Vector3 GradeBrightness { get; init; } = Vector3.One;
    public Vector3 GradeContrast { get; init; } = Vector3.One;
    public Vector3 GradeSaturation { get; init; } = Vector3.One;
    public Vector3 SkyColour { get; init; } = new(0.3f, 0.5f, 1.2f);
    public Vector3 HorizonColour { get; init; } = new(1.0f, 1.1f, 1.3f);
    public Vector3 CircumsolarColour { get; init; }
    public float HorizonDecay { get; init; } = 0.5f;
    public float CircumsolarDecay { get; init; } = 0.5f;
    public float TimeOfDay { get; init; } = 16;

    /// <summary>The look of a keyframe (<see cref="EnvironmentGroup.At"/>).</summary>
    /// <param name="atmosphere">scale of the sun's path through the atmosphere (the engine's
    /// g_campaign_density_scaling is not in the data): Rayleigh (5.8, 13.5, 33.1)e-6 over a 4854-unit scale height
    /// and Mie 21e-6 over 832 (dx11_battlefog), times the air mass 1 / sin(elevation); turns the stored sun colours
    /// (pink-white at noon) into the game's warm light</param>
    /// <param name="ambientScale">the stored ambient cubes are stale when use_custom_ambient_cube_colours is false
    /// (the game rebuilds them from the sky): scaled down by this</param>
    public static GameLook From(EnvironmentKey k, float exposure = 1, float fogScale = 1, float atmosphere = 1, float ambientScale = 0.6f)
    {
        Vector3 C(string p, Vector3 fallback = default) => k.Colour(p, fallback);
        var fudge = k.Get("lighting.ambient_fudge_factor", 1) * k.Get("lighting.ambient_cube_hdr_scaler", 1);
        var sun = C("lighting.sun_colour", Vector3.One) * k.Get("lighting.sun_colour_scale", 50000) * SunOmegaOverPi;
        var elevation = MathF.Max(k.Get("lighting.sun_direction_elevation", 45), 2) * MathF.PI / 180;
        var airMass = MathF.Min(1 / MathF.Sin(elevation), 12);
        var tau = (new Vector3(5.8e-6f, 13.5e-6f, 33.1e-6f) * 4854 + new Vector3(21e-6f * 832)) * airMass * atmosphere;
        sun *= new Vector3(MathF.Exp(-tau.X), MathF.Exp(-tau.Y), MathF.Exp(-tau.Z));
        var customCube = k.Get("lighting.use_custom_ambient_cube_colours") > 0.5f;
        var ambient = new[] { "left", "right", "top", "bottom", "front", "back" }
            .Select(f => C("lighting.ambient_cube_" + f, new Vector3(0.3f)) * fudge * (customCube ? 1 : ambientScale)).ToArray();
        // The sky's HDR level: lighting.sky_colour_scale × Ω/π (≈ 2.8 for 147000) [doc §7d, tuned guess].
        var skyScale = k.Get("lighting.sky_colour_scale", 147000) * SunOmegaOverPi * k.Get("sunsky.sky_colour_scale", 1);
        var top = ambient[2];
        return new GameLook
        {
            ToSun = -k.SunDirection(),
            Sun = sun,
            Ambient = ambient,
            Fog = k.Get("fog.enabled", 1) > 0.5f,
            FogDensity = k.Get("fog.density", 1),
            FogHeightDensity = k.Get("fog.height_density", 0.5f),
            FogBottom = k.Get("fog.height_bottom"),
            FogTop = k.Get("fog.height_top", 5),
            FogClear = k.Get("fog.clear_distance"),
            FogColour = C("fog.colour", new Vector3(0.8f)) * (sun + top),
            FogScale = fogScale,
            Brightness = k.Get("tone_mapping.brightness", 0.7f),
            Burn = k.Get("tone_mapping.burn", 0.13f),
            Exposure = exposure,
            GradeBrightness = new(k.Get("post_processing.brightness_r", 1), k.Get("post_processing.brightness_g", 1), k.Get("post_processing.brightness_b", 1)),
            GradeContrast = new(k.Get("post_processing.contrast_r", 1), k.Get("post_processing.contrast_g", 1), k.Get("post_processing.contrast_b", 1)),
            GradeSaturation = new(k.Get("post_processing.saturation_r", 1), k.Get("post_processing.saturation_g", 1), k.Get("post_processing.saturation_b", 1)),
            SkyColour = C("sunsky.sky_colour", new Vector3(0.15f, 0.3f, 0.75f)) * skyScale,
            HorizonColour = C("sunsky.horizon_colour", new Vector3(0.5f, 0.6f, 0.75f)) * k.Get("sunsky.horizon_colour_scale", 1) * skyScale,
            CircumsolarColour = C("sunsky.circumsolar_colour") * k.Get("sunsky.circumsolar_colour_scale", 1) * skyScale,
            HorizonDecay = k.Get("sunsky.horizon_decay", 0.5f),
            CircumsolarDecay = k.Get("sunsky.circumsolar_decay", 0.5f),
            TimeOfDay = k.TimeOfDay,
        };
    }
}
