# 3K campaign rendering: math recovered from the shipped shaders

Source: `Z:\Claude\Shaders\fxc`, disassembled with `twfxc.py disasm` (fxc /dumpbin, reflection included).
Scratch dumps: `%TEMP%\a3k_shaders\*.asm`. DXBC cannot be decompiled exactly; the pseudo-code below
is hand-reconstructed. Confidence tags: **[sure]** = read directly from instructions/reflection,
**[likely]** = strong inference, **[guess]** = CPU-side mapping or interpretation not visible in shaders.

Pipeline (campaign, deferred):
`rigidterrain blendN_campaign` (tiles → terrain material buffers, additive) → `terrain_to_gbuffer_campaign_ss`
(→ G-buffer) → other gbuffer writers (water, trees, buildings) → `directionallight slm_*_campaign`
(sun + ambient + env-spec → HDR) → `battlefog` extinction × scene + inscattering → campaign skydome →
bloom (`hdr_tone_mapper` blur/high-pass) → `hdr_to_screen ps40_main_sm40` (tone map, gamma, colour matrix, LUT).

World is **Y-up**; terrain uv = world.xz. Luma weights everywhere = Rec.709 `(0.2126, 0.7152, 0.0722)`.

---

## 0. Shared cbuffers

### `lighting_VS_PS` (same in all lit shaders) [sure: names/offsets]
| reg | offset | member | env key (mapping [guess] unless noted) |
|---|---|---|---|
| c0.x | 0 | bool g_apply_environment_specular | – |
| c0.yzw | 4 | float3 sun_direction | from sun_direction_azimuth/elevation; **points from sun toward scene** (shader uses `NdotL = dot(N, -sun_direction)`) [sure] |
| c1.xyz | 16 | float3 sun_colour | `sun_colour * sun_colour_scale` (radiance) [likely, see §1.4] |
| c1.w | 28 | float sun_specular | >0 switches sun-disc gloss source [sure] |
| c2,c3 | 32 | float3 ambient_cube_lr[2] | [0] used for N.x>=0, [1] for N.x<0 [sure] → [0]=left,[1]=right [likely] |
| c4,c5 | 64 | float3 ambient_cube_tb[2] | [0] for N.y>=0 (top), [1] bottom [sure that tb[0] = "sky/top": reused as sky ambient in fog + spec occlusion] |
| c6,c7 | 96 | float3 ambient_cube_fb[2] | [0] for N.z>=0 (front), [1] back [likely] |
| c8 | 128 | g_deep_water_colour | **unused by campaign water** [sure] |
| c9 | 144 | g_shallow_water_colour | **unused by campaign water** [sure] |
| c10 | 160 | g_sea_bed_light_scatter, g_refraction_light_scatter | unused in campaign water |
| c11.yz | 180 | g_use_spherical_harmonics(_array) | SH probe grid instead of cube |
| c12.xy,z,w / c13.x | 192.. | cloud_shadow direction, speed, **scale**, lerp | cloud_shadow_scroll_speed / cloud_shadow_uv_scale / cloud_shadow_lerp (scale 0 = off; vanilla is 0) |
| c16 | 256 | g_world_bounds (minx,minz,maxx,maxz) | |
| c17 | 272 | g_playable_area_bounds | SH grid bounds |
| c18.x | 288 | g_vegetation_wrap_lighting_bias | |
| c18.y,z | 292 | g_spherical_harmonic_terms / _fadeout | |
| c18.w | 300 | **g_ambient_fudge_factor** | `ambient_fudge_factor` [sure by name] |
| c19.x | 304 | g_time_of_day_unary | |

### G-buffer layout (written by terrain/water, read by directionallight) [sure]
| RT | contents |
|---|---|
| ch1 (o0) | `.x = 1 - acos(N.y)/π`, `.y = (atan2(N.x?,N.z?)+π)/(2π)` (spherical normal); `.z` = emissive (× albedo × 255 in lighting); `.w` = 0/1 |
| ch2 (o1) | albedo (base colour) rgb, linear |
| ch3 (o2) | `.x` metalness, `.y` roughness, `.z` AO, `.w` = flags/255 (bits: 2 = vegetation-normal, 16 = receives map overlay, 64 = pre-lit/water, 128 = vegetation/SSS) |
| ch4 | depth (r32f) → world pos via `inv_view_projection` |
Decode: `θ = ch1.x·π − π/2; φ = ch1.y·2π − π; N = (cosθ cosφ, sinθ, cosθ sinφ)`.

---

## 1. `dx11_directionallight` — sun + ambient (the core lighting)

Files: `dx11_directionallight.hlsl_enable_shadows_sm_5_0__ps_ps40_slm_highdef_campaign.fxc` (1105 slots),
`..._sm_5_0__ps_ps40_slm_lowdef_campaign.fxc` (787 slots; identical math minus SH-array probes and
vegetation path). Full-screen pass, input SV_Position only, output HDR rgba (max 0).

cbuffers: `environment_PS` (g_environment_weights[8], g_environment_indices[8], g_environment_count — blend of
up to 8 cubemaps in `t_environment_array` cubearray), `camera`, `shroud_PS`, `lighting_VS_PS`,
`directional_light_PS` (overlay VP + shroud cel/edge params), `shared_fog_of_war_PS`
(g_fog_of_war_blend/brightness/saturation). Textures: t1 SSAO, t4 cloud shadow, t5-t9 G-buffer, t11 overlay,
t12 fog-of-war mask, t13 **screen-space shadow mask** (shadow maps are resolved earlier). **No atmospheric fog here.**

### 1.1 Material setup [sure]
```hlsl
albedo = ch2.rgb;  metal = ch3.x;  rough = saturate(ch3.y);  ao = min(ch3.z, ssao);
F0      = lerp(0.04, albedo, metal);
diffCol = albedo * (1 - metal) * 0.96;            // (shader divides by (1-F0) then re-multiplies; net = this)
V       = normalize(worldPos - camera_position);  // NOTE: camera->pixel
R       = reflect(V, N);
shadow  = min(ssShadowMask, cloudShadow);          // cloudShadow = 1 when cloud_shadow_uv_scale == 0
if (flags & 2) N = normalize(N*dot(N,sun_direction) - sun_direction); // foliage normal trick
```
Cloud shadow (if scale≠0): `uv = pos.xz/scale + dir*(speed/scale)*time; c = 1 - tex(uv)` (4 channels);
`L = 4*cloud_shadow_lerp; cloud = (1-min(|L|,1)) + Σ_i c[i]*(1-min(|L-(i+1)|,1))` (tent pick of channel). [sure]

### 1.2 Ambient (diffuse) [sure]
```hlsl
float3 AmbientCube(float3 n) {             // HL2-style 6-colour cube
  float3 n2 = n*n;
  return n2.x*(n.x<0 ? lr[1] : lr[0]) + n2.y*(n.y<0 ? tb[1] : tb[0]) + n2.z*(n.z<0 ? fb[1] : fb[0]);
}
ambDiff = AmbientCube(N) * g_ambient_fudge_factor;      // or SH probe grid (3x3 texel blocks, 9 terms) × fudge
skyAmb  = tb[0] * g_ambient_fudge_factor;                // "top" colour, used for spec occlusion
diffuseAmbient = diffCol * ambDiff;                       // NO 1/π
```

### 1.3 Environment specular (image-based) [sure]
```hlsl
mip    = 8 * (1 - pow((1-rough)^2, 1.8));
envA   = Σ_i w_i * envCube_i.SampleLevel(R, mip).a;      // per-env weights from environment_PS
envRGB = Σ_i w_i * envCube_i.SampleLevel(R, mip).rgb;
sunAtt = min(|sun_direction.y|, 1) * sun_colour;
ratio  = luma(skyAmb) / luma(skyAmb + sunAtt * 1.9e-5);  // ambient share of top irradiance
specOcc= lerp(ratio, 1, saturate(1 - (envA - shadow)));  // in shadow, reflections dim to ambient share
k      = rough^2 / 2;                                     // Schlick-Smith
G      = min(0.25 / ((NdotR*(1-k)+k) * (sat(dot(V,N))*(1-k)+k)), 1);  // dot(V,N) uses camera->pixel V,
                                                          // so it saturates to 0 on front faces (CA quirk) [sure]
Fs     = exp2(NdotR*(-5.55473*NdotR - 6.98316));          // Schlick, spherical-gaussian form
F      = F0 + (1-F0) * Fs * (1 - sin(rough*π/2));         // roughness-damped Fresnel
specEnv= F * G * envRGB * specOcc * lerp(ao, 1, 1-rough) * ao;
ambient= diffuseAmbient * ao + specEnv;
```

### 1.4 Sun [sure, constants exact]
The sun is an **area light of angular radius 0.25° = 0.004363 rad**. Solid angle Ω = π·0.004363² = 5.98e-5 sr,
and the shader's magic `0.000019` = Ω/π = 1.904e-5. So `sun_colour` is a **radiance**; irradiance = `sun_colour·Ω`.
```hlsl
NdotL = sat(dot(N, -sun_direction));
H     = normalize(-V - sun_direction);
gloss = (sun_specular > 0) ? 1-rough : min(1-rough, 0.2);   // default: sun disc highlight is broad
// diffuse: Oren-Nayar, sigma = 1.1284 - 1.12525*(1-rough)
s2 = sigma^2; A = 1 - 0.5*s2/(s2+0.33); B = 0.45*s2/(s2+0.09);
on = NdotL * (A + B*max(0,cos(φi-φr))*sin(α)*tan(β));       // classic ON with acos'd angles
if (g_camera_temp0.x > 0.5) on = NdotL;                      // debug/Lambert switch
sunDiff = diffCol * sun_colour * (1 - F_schlick(F0, NdotL)) * on * 1.904e-5;
// specular: analytic integral of a Gaussian lobe (width sigma_g = 1.1284 - 1.12525*gloss) over the sun disc,
// using erf() (Abramowitz-Stegun 7.1.27 coefficients 0.278393/0.230389/0.000972/0.078108):
θ = acos(dot(-sun_direction, R));
Dsun = (π/4) * min( (erf((θ+0.004363)/σ') - erf((θ-0.004363)/σ')) / norm(σ'), 1 )^2;   // [likely form]
Gs   = Smith(k = (1-gloss)^2/2, NdotL, NdotV) * (1 + sin((1-gloss)π/2)*(NdotL-1));
sunSpec = Dsun * Gs * (F0 + (1-F0)*Fs(HdotL)) * sun_colour;  // note: NOT × 1.9e-5 (D already solid-angle normalised)
```
Vegetation (flag 128): wrap diffuse `w=(NdotL*.5+.5); lerp(w², 1, g_vegetation_wrap_lighting_bias)`, plus a
transmission term `exp(-150*k*(0.9·(0.8,0.9,0.8)+0.1·albedo)·0.001/max(NdotL,.1))` and an SH/cube term from the
back side, all × sun_colour × 1.9e-5. [sure on constants]

### 1.5 Composition [sure]
```hlsl
lit = shadow * (sunDiff + sunSpec + vegExtras) + ambient + albedo*emissive*255;
// flag 64 (water/pre-lit): sun diffuse replaced by (1.9e-5,0,0) — i.e. the water's own forward lighting stands
// fog of war: mask t12 at uv = pos.xz/2048 + 0.5 (edge-faded 20x); lit = lerp(lit, desat(lit)*brightness, blend)
// shroud: cel-shaded/inked variant (skip); map overlay (flag 16): lit = lit*(1-ov.a) + ov.rgb
out = max(lit, 0);
```

---

## 2. `dx11_rigidterrain` — terrain layers → G-buffer

### 2.1 `ps40_blend4_campaign` (also blend1/blend8 = same with 1/8 layers) [sure]
Drawn once per **tile** (screen-space: world pos rebuilt from depth; pixels outside the tile AABB `v2..v3` discarded).
Outputs are **premultiplied by the tile alpha and added**; `terrain_to_gbuffer` divides by Σalpha.
cbuffers: `vs_height_map_cb` (g_world_dimensions, g_lf_uv_offset), `ps_height_map_cb`
(g_mid_distance_details float4, g_mid_distance_normal_strength, g_mid_distance_slope float2, g_normal_scales float3,
g_xz_offset), `ps_texture_array_cb` (g_blend_pixel_scale_array[400] = per-texture tiling, g_near_and_mid_distance_params[400],
g_layer_exempt_groups, g_global_blend_indices[1024], g_global_blend_season_offset).
Textures: t0 tile normal, t1 tile blend0 (4 layer weights rgba), t2 tile alpha, t3 tile overlay colour,
t4 lf_normal (whole map), t5 base_colour_array (rgb + **a = height**), t6 normal_roughness_occlusion_array,
t7/t8 mid-distance detail colour / NRO, t9 global_blend (ground-type index map), t11 derivatives.

```hlsl
tileUV = rotate(localUV(pos.xz in tile AABB) - 0.5, rot = v4.x) + 0.5;   // 4 rotations via icb
a      = tex(t2, tileUV)*1.1 - 0.1;  clip(a);                            // tile alpha (slight contrast)
wts    = tex(t1, tileUV);                                                  // 4 layer weights
ovCol  = tex(t3, tileUV).rgb;                                              // per-tile tint
nTile  = unpackXZ(t0.wy) (DXT5nm: x=a, z=g, y=sqrt(1-x²-z²)), rotated with tile; xz *= g_normal_scales.y
nLF    = unpackXZ(tex(t4, mapUV).ga), z flipped;  mapUV = (pos.xz - g_xz_offset)/g_world_dimensions + lf_uv_offset, v=1-v
nBase  = nTile expressed in the tangent frame of nLF                      // T=(cross..), N=nLF
// --- layer loop (i = 0..3) ---
for i with wts[i] > 0:
   scale = g_blend_pixel_scale_array[texIdx_i].(near? x : y)            // v4.z selects
   c     = base_colour_array.Sample(float3(pos.xz/scale, texIdx_i));    // c.a = height
   w     = smoothstep(0.5 - c.a, 1.5 - c.a, wts[i]) + 0.001;           // HEIGHT-BASED BLEND
   if (texIdx_i > 254) use the global-blend ground sample (below) instead of own textures
   nro   = nro_array.Sample(same uv);  // R = roughness, G = normal Z, B = occlusion, A = normal X
   col  += c.rgb*w;  nrm += unpackXZ(nro.ag)*w;  mat += float3(nro.r, 0, nro.b)*w;  W += w;
col/=W; nrm/=W; mat/=W  (saturated)
// --- global blend ground (used by layer index 255) ---
gIdx = round(t9.y*255 * seasonY * seasonW) + t9.x*255 + round(seasonW*seasonX) → g_global_blend_indices[] → texture slice;
       4 texel taps bilinearly blended (no height blend)
// --- mid-distance detail ---
d    = saturate(dist(cam,pos) / g_mid_distance_details.x);
det  = lerp(luma(D), D, desat_i)  with D = tex(t7, pos.xz / g_mid_distance_details.y)   // desat_i = params.w
col  = lerp(col, Overlay(col, det), saturate(d * params.x * g_mid_distance_details.w));
nrm.xz += midNrm.xz * g_mid_distance_normal_strength, applied by d*params.y*(1 - smoothstep(slope.x, slope.y, nrm.y))
mat.xz  = lerp(mat.xz, midNRO.rb, saturate(d * g_blend_pixel_scale_array[idx].z))
nrm  = normalize(nrm * float3(g_normal_scales.z, 1, g_normal_scales.z)) in tangent frame of nBase
// --- outputs (additive) ---
o0 = float4(Overlay(a*col, ovCol), a);      // Photoshop overlay: b<.5 ? 2ab : 1-2(1-a)(1-b)
o1 = float4(a*nrm, 0);
o2 = float4(a*mat /*rough, metal=0, occl*/, a*exemptMask);
```

### 2.2 `ps40_terrain_to_gbuffer_campaign_ss` [sure]
```hlsl
s = tex(t9 colour acc); n = tex(t10)/ (s.a+0.001); m = tex(t11)/(s.a+0.001); col = s.rgb/(s.a+0.001);
f = smoothstep(g_far_blend_range.x, g_far_blend_range.y, dist);          // far terrain bake (ps_global_blend)
col = lerp(col, farAlbedo, f); n = lerp(n, farNormal, f); m = (lerp(m.x,1,f), lerp(m.y,0,f), lerp(m.z,1,f));
// climate/season mask: t13 uint2, three 4-bit channels /15, bilinear; each selects between texture-index
// entries (value*3 → idx, frac lerp) of g_layerN_texture_index, sampled at pos.xz/g_blend_pixel_scale_array[idx].x,
// col = lerp(col, layerTex.rgb, layerTex.a)
col = Overlay(col, tex(t14 colour_overlay, mapUV));                       // map-wide colour overlay
col = lerp(col, uiOverlayMap, g_overlay_parchment_lerp...)                // strategic-map overlay (skip)
GB1 = sat(col);  GB3 = (m.y metal, m.x rough, m.z AO, 17/255);  GB0 = spherical(normalize(n)), zw=0
```
`ps_global_blend` bakes the far-terrain colour/normal/material from the global-blend map only (bilinear of 4
ground-type samples + mid-distance overlay), no tiles. [sure]

---

## 3. Campaign water — `dx11_shaders__campaign_water.xml.hlsl_..._ps_ps_main_deferred_opaque_gbuffer`

Forward-lit inside the G-buffer pass; writes normal (o0), **lit colour** as albedo (o1), material
`(metal 0, rough 0.05, AO 1, flags 64/255)` (o2) and the colour again to o3. cbuffer `shader_params` (from the
material XML): sp_coastal_wave_A/B_depth & _size, sp_coastal_wave_depth_max/min, sp_far_normal_uv1/2,
sp_far_speed_uv1/2, sp_normal_waves_mod_max/min, sp_use_world_uvs, sp_wave_normal1/2_direction/_speed/_tiling,
sp_winter_effect. Textures: t12 refraction (scene colour), t13 caustics 3D, t14 foam, **t15 sea_colour_map**,
t16 wave normal.

**Key finding: `g_deep_water_colour` / `g_shallow_water_colour` are NOT used.** Sea colour comes from the
`t_xml_sea_colour_map` texture sampled over the whole map: `uv = pos.xz / (world_bounds.zw - world_bounds.xy)`, v flipped. [sure]

```hlsl
depth   = max(waterY - sceneY_from_depthbuffer, 0);          // vertical water depth
slope   = min((1 - seabedN.y)^2, 1);                          // seabed steepness from G-buffer normal
dm      = slope*float2(3,7) + float2(1,3);
// coastal wave bands: 3 sawtooth waves each for A and B:  Σ max(frac(x)^Asize.x, (1-frac(x))^Asize.y)
foamA = tex(t14, pos.xz*0.25 + 0.01*t); foamB = tex(t14, pos.xz*0.8 + 0.01*(cos,sin)(4(pos.xz+t)))
waterCol = seaColourMap + wavesA*foamA + wavesB*foamB        // "albedo"
// normals: two scrolling wave maps (dir*speed*t, tiling) + two far maps; xz summed; y = lerp(mod_min, mod_max,
//          saturate((dist-10)/40)), blended toward y=10 by view angle; normalize
// lighting (same model as §1, fixed rough=0.05, F0=0.04):
amb    = AmbientCube(N)*fudge * waterCol;   envSpec = env(R, mip 1.349) * Vis * (0.04 + 0.8847*Fs) * specOcc
sunD   = waterCol * sun_colour * (1-F(NdotL)) * ON(≈NdotL*0.9947) * 1.904e-5
sunS   = erf-disc spec (gloss 0.95 constants baked) * sun_colour
surface= shadow*(sunD + sunS) + amb*0.96 + envSpec
// refraction
off    = N.xz * 0.4 * min(depth, 3);  refr = t12(screenUV + off) (unrefracted if the offset hits nearer geometry)
refr  += caustics(pos.xz, 0.2t) * sun_colour * 1.3e-5 * min(depth*dm.y, 1)
refr   = lerp(refr, refr*float3(0.3,0.7,0.4), min(2*|scenePos - surfacePos|, 1))   // depth absorption tint
// shoreline mix
t      = saturate(depth * lerp(sp_coastal_wave_depth_min, sp_coastal_wave_depth_max, slope));
k      = 1 - saturate(waves - (1-t)^2 + 1);                   // ≈ 1 in very shallow water, 0 when deep
out    = lerp(surface, refr, k);
```
Net look: deep water = sea-colour texture lit like a near-mirror (rough 0.05); shallow = tinted see-through refraction
of the seabed, fading over a short depth scaled by the coastal_wave_depth params.

---

## 4. Tone mapping + grading — `dx11_hdr_to_screen.hlsl_sm_5_0__ps_ps40_main_sm40`

(`dx11_hdr_tone_mapper` only has bloom blur/high-pass/upsample; the curve lives here. `autoexposurecs` computes
`tone_mapper_brightness` into a structured buffer when auto exposure is on.)
cbuffers: `tone_mapping` {g_tone_mapping_brightness @0, g_tone_mapping_burn @4, g_use_auto_exposure @8},
`colorimetry_VS_PS` {g_brightness @0, g_gamma_output @4 (unused), g_inv_gamma_output @8},
`hdr_to_screen_PS` {float4x4 colour_matrix @0, lut_weights[3] @64, overscan @100, require_distortion_composition @104}.
```hlsl
hdr  = scene + bloom;
B    = g_use_auto_exposure ? autoBrightness : tone_mapping.brightness;   // env tone_mapping.brightness [sure by name]
Lw   = luma(hdr);
L    = Lw * B*B;                                     // NOTE: brightness is SQUARED
Lwh2 = 1/burn - 0.999;                               // env tone_mapping.burn; burn 0 → no white point
Ld   = L * (1 + L/Lwh2) / (1 + L);                   // extended Reinhard on luminance
c    = hdr * (Ld / Lw);                              // (0 if Lw == 0)
c    = pow(saturate(c * g_brightness), g_inv_gamma_output);   // user gamma slider; inv_gamma ≈ 1/2.2 [guess]
c    = mul(colour_matrix, float4(c,1)).rgb;          // post_processing contrast/saturation/brightness/hue → CPU-built
c    = Σ_i lut_weights[i] * LUT3D_i.Sample(c);        // lut_texture_file(_2); secondary set if stencil bit 128
```
`target_exposure`, `adaptation_*`, `sensitivity` only feed the auto-exposure compute shader (off on campaign:
`auto_exposure='false'`). `bloom_threshold/strength` feed the bloom chain.

---

## 5. Fog — `dx11_battlefog` (campaign uses it too: has `g_campaign_density_scaling`)

Two full-screen passes: `ps40_main_extinction` (multiplies scene by transmittance T; also writes a blur mask) and
`ps40_main_inscattering` (16-step shadowed ray-march, additive). Same fog math is inlined in the campaign skydome.
cbuffer `fog`: g_fog_density_constant @0, g_fog_density_height @4, g_fog_height_bottom @8, g_fog_height_top @12,
g_fog_density_mie @16, g_fog_noise @20, float3 g_fog_colour @32, g_fog_mode @44, g_fog_lerp @48,
g_fog_clear_distance @52, g_campaign_density_scaling @60, g_height_fog_clear_distance @64,
g_clear_distance_fade_out @68, g_fog_shadow_strength @72, g_fog_blur_offset @76, g_fog_blur_strength @80.
Env mapping [guess but name-matched]: density→density_constant, height_density→density_height, height_top/bottom,
haziness→density_mie, noise→fog_noise, colour→fog_colour, clear_distance, height_fog_clear_distance,
clear_distance_fade_out, shadow_strength, blur_*; enabled/is_3d→fog_lerp (0/1).

```hlsl
d    = |P - cam|;  dir = (P-cam)/d;   c = min(g_fog_clear_distance, g_height_fog_clear_distance);
// (a) physical atmosphere (Bruneton coefficients), from the clear distance on:
βR = float3(5.8e-6, 13.5e-6, 33.1e-6);  βM = 21e-6;   HR = 1/0.000206 (≈4854 u),  HM = 1/0.001202 (≈832 u)
τatm = (d - c) * g_campaign_density_scaling * (βR*exp(-y/HR) + βM*exp(-y/HM))      // y = max(P.y,0)
// (b) height fog: density 1 below bottom, linear 1→0 from bottom to top; analytic segment integral along the
//     (noise-jittered: dir.y += (noise3D(P*0.001 + 0.01t) - 0.5)*-0.08) camera ray from distance c:
Ih   = ∫ ρ(y(t)) dt,  ρ(y) = saturate((top - y)/(top - bottom))
// (c) constant fog:  Ic = max(d - g_fog_clear_distance, 0) (with quadratic fade-in over clear_distance_fade_out)
τfog = 0.0125 * max(Ih * g_fog_density_height, Ic * g_fog_density_constant)          // extinction pass
T    = exp(-(τatm + τfog));   T = 1 + g_fog_lerp*(T - 1);
// inscattering
μ = dot(dir, -sun_direction);
phaseR = 0.5*(1+μ²);   phaseM = 0.000978*(1+μ²)/pow(1.5776 - 1.52μ, 1.5)      // Cornette-Shanks g = 0.76
atmIn  = Σ_16 steps shadowed (βR*phaseR*ρR + βM*phaseM*ρM*haziness) * T_partial
fogAmt = max(heightFogAmt, 1 - exp(-0.018034*Ic*g_fog_density_constant*noise));    // ×shadow fraction (shadow_strength)
fogIn  = fogAmt * 0.5(1+μ²) (+atmIn blend) * g_fog_colour
inscatter = fogIn * (sun_colour*1.904e-5 + tb[0]*g_ambient_fudge_factor) * g_fog_lerp;   // fog lit by sun + sky
final  = scene * T + inscatter;
```
Hard-coded: ray-march step `d/16`, noise only < 400 u, shadows only < 1000 u, far fade 5000..13000 u.

---

## 6. Sky

### 6.1 Analytic sunsky — `dx11_skydome.hlsl ps40_skygen / ps40_gbuffer_skygen` [sure on math]
Used to generate the sky cubemap (`ps40_main` just samples `t_sky` cube with dir.y clamped ≥ 0).
cbuffer `skydome_PS`: g_linear_sky_colour_scaled @0, g_linear_circumsolar_color_scaled @16,
g_linear_horizon_colour_scaled @32, g_linear_horizon_opposite_colour_scaled @48, g_linear_backscatter_colour_scaled @64,
g_horizon_decay @76, g_circumsolar_decay @80, g_backscatter_decay @84, g_sun_direction @96 (toward sun here: `dot(d, sun)`).
```hlsl
d = normalize(P - cam); if (d.y < 0) d = normalize(float3(d.x,0,d.z));
γ = acos(saturate(dot(d, g_sun_direction)));
hT = min(exp(g_horizon_decay / d.y), 1);      // CPU must upload a NEGATIVE decay → exp(-k/cosθ) [likely]
cT = min(exp(γ * g_circumsolar_decay), 1);     // also negative on upload [likely]
skyTop  = lerp(sky, circumsolar, cT);
side    = 0.5*(1 + dot(normalize(d.xz), normalize(sun.xz)));
horizon = lerp(horizon_opposite, horizon, side);
col = lerp(horizon, skyTop, hT) + backscatter * cos(γ*g_backscatter_decay)^2;
```
"_scaled" colours = linear(colour) × `sunsky.*_colour_scale` × presumably `lighting.sky_colour_scale` × unit factor [guess].

### 6.2 Campaign sky dome — `dx11_shaders__campaign_skydome.xml.hlsl_..._ps_ps_skybox` [sure]
On the campaign `render_skydome='false'`: the visible sky is the **prefab texture dome** (e.g. `3k_campaign_sky_summer.bmd`).
Texture arrays `t_xml_diffuse`/`_b` hold night/morning/mid-day/evening layers; `sp_*_hour`, `sp_*_texture_offset`,
`sp_transition_in_hours` cross-fade them by `g_time_of_day/24`. Then the §5 fog is applied with a gradient mask
`fogMask = (t_xml_skybox_fog(u, v')^sp_fog_gradient_exponent * sp_fog_opacity)^2`, `v' = (v-1)*sp_fog_height_stretch + sp_height_fog_offset + 1`:
`out = lerp(sky.rgb, sky.rgb*T + sky.a*inscatter, fogMask)`.

---

## 7. Port plan (Atlas3K `Renderer3D.cs`, forward HLSL, no G-buffer needed)

Everything below works in **linear HDR**, then a final tone-map pass (or tone map at the end of each PS if no
separate pass). Sample colour textures as sRGB (or `pow(c,2.2)`).

### (a) Sun + ambient [formulas sure; env scale mapping likely]
```hlsl
// CPU
float az = rad(sun_direction_azimuth), el = rad(sun_direction_elevation);
float3 toSun  = float3(cos(el)*sin(az), sin(el), cos(el)*cos(az));   // azimuth origin/handedness [guess]: verify vs game shadows
float3 sunDir = -toSun;                                              // = lighting_VS_PS.sun_direction
float3 sunRad = sun_colour * sun_colour_scale;                       // e.g. 0.92*105000 = 96600
float3 cube[6]= {left,right,top,bottom,front,back} * ambient_cube_hdr_scaler;  // [guess] hdr_scaler (=ambient_scale in data)
// PS
const float SUN_OMEGA_OVER_PI = 1.904e-5;      // Ω/π, Ω = 5.98e-5 sr (0.25° disc)
float3 n2 = N*N;
float3 amb = (n2.x*(N.x>=0?cube[0]:cube[1]) + n2.y*(N.y>=0?cube[2]:cube[3]) + n2.z*(N.z>=0?cube[4]:cube[5]))
             * ambient_fudge_factor;
float  NdotL = saturate(dot(N, toSun));
float3 diffCol = albedo*(1-metal)*0.96;
float3 F0 = lerp(0.04, albedo, metal);
float3 Fl = F0 + (1-F0)*exp2(NdotL*(-5.55473*NdotL - 6.98316));
float3 sunDiffuse = diffCol * sunRad * SUN_OMEGA_OVER_PI * NdotL * (1 - Fl);   // Lambert ≈ CA's Oren-Nayar for rough terrain
// specular (cheap stand-in for the erf sun-disc integral): GGX with roughness clamped >= 0.8 unless sun_specular>0
float3 sunSpec = GGX_D(NoH, max(rough, 0.8)) * Vis_SmithSchlick(k=r²/2) * F_Schlick(F0,VoH) * NdotL
                 * sunRad * (π * SUN_OMEGA_OVER_PI);                           // irradiance = L·Ω
float3 envSpec = F_rough * AmbientCube(R) * ambient_fudge_factor * lerp(ratio,1,shadow);  // no env cubemap: reuse cube
float3 colour = shadow*(sunDiffuse + sunSpec) + ao*(diffCol*amb + envSpec);
```
Calibration check (global_su 16:00): `sunRad·1.904e-5 = 1.84`·NdotL(0.43) → 0.79·albedo; ambient
≈ 0.96·0.32·3.2 = 0.98·albedo; then B = 0.6 → B² = 0.36. If the ambient looks wrong where
`use_custom_ambient_cube_colours='false'` (the game regenerates the cube from the sky, and the stored cube values
are stale and the same at every hour) → derive the cube from §(d) evaluated at ±X/±Y/±Z directions ×
`lighting.sky_colour_scale × 1.904e-5` [guess, tune], keep the stored values for `custom='true'`.
Terrain needs no metalness: metal = 0, rough ≈ 0.6–1 (tile NRO .r), AO = NRO .b.

### (b) Tone map + grading [sure for curve; matrix construction guess]
```hlsl
float B = tone_mapping.brightness, burn = tone_mapping.burn;
float Lw = dot(hdr, float3(0.2126,0.7152,0.0722));
float L  = Lw*B*B;  float Lwh2 = 1.0/max(burn,1e-4) - 0.999;
float Ld = L*(1 + L/Lwh2)/(1 + L);
float3 c = Lw > 0 ? hdr*(Ld/Lw) : 0;
c = pow(saturate(c), 1/2.2);                                  // g_brightness = 1 (user slider)
// colour_matrix (CPU) [guess: standard brightness·contrast·saturation per channel, then hue rotation]:
//   c = brightness_rgb * ((c - 0.5)*contrast_rgb + 0.5);  c = lerp(luma(c), c, saturation_rgb);  hue-rotate(hue°)
//   overlay r/g/b: multiply [guess]. LUTs 'default' = identity → skip.
```

### (c) Fog [sure for structure; key mapping name-based]
Minimum viable (matches the extinction pass, which dominates on campaign):
```hlsl
float d  = length(P - cam), c = min(clear_distance, height_fog_clear_distance);
float Ih = HeightSlabIntegral(cam, dir, c, d, height_bottom, height_top);   // ρ=1 below bottom, linear to 0 at top
float Ic = max(d - clear_distance, 0);
float3 tauAtm = (d-c) * campaignDensityScale * (float3(5.8e-6,13.5e-6,33.1e-6)*exp(-P.y*0.000206) + 21e-6*exp(-P.y*0.001202));
float  tauFog = 0.0125 * max(Ih*height_density, Ic*density);
float3 T = exp(-(tauAtm + tauFog));                  // fog.enabled ? : 1
float3 inscat = (1 - T.g) * fog.colour * (sunRad*1.904e-5 + top*ambient_fudge_factor);  // lit fog colour
colour = colour*T + inscat;
```
HeightSlabIntegral over the camera ray `y(t)=cam.y+dir.y·t`, t∈[c,d]: split at the bottom/top planes; segment
below bottom contributes its length, segment inside contributes `∫(top - y)/(top-bottom) dt`
= `len·(2·top - y(t0) - y(t1))/(2(top-bottom))`. `campaignDensityScale` is engine-set (not in env files) — start
at 1 and tune; `terrain_relative_height_fog='true'` means heights are relative to terrain (CPU-side, [guess]).

### (d) Sky gradient [sure for math, decay sign likely]
Use §6.1 with `hT = exp(-horizon_decay / max(d.y, 1e-3))`, `cT = exp(-circumsolar_decay*γ)`,
colours = `colour * <name>_colour_scale` (sunsky block), overall × `lighting.sky_colour_scale * 1.904e-5` [guess,
gives sky ≈ 0.4–2 HDR, consistent with tone map B≈0.7], then fog it with (c) at a large distance. The true campaign
sky is a time-of-day texture dome (§6.2); the analytic gradient is a good substitute for an editor.

### (e) Water colour [sure that deep/shallow colours are unused]
```hlsl
float3 sea   = SeaColourMap.Sample(pos.xz / worldSize, v flipped).rgb;   // from the water material XML (t_xml_sea_colour_map)
//   fallback without the texture: lerp(shallow_water_colour, deep_water_colour, saturate(depth/20)) [our own choice]
float3 surf  = Light(sea, N_waves, rough=0.05, F0=0.04);                  // (a) with F at grazing angles → sky reflection
float3 refr  = seabedColour * lerp(1, float3(0.3,0.7,0.4), min(2*pathLenInWater, 1));
float  t     = saturate(depth * lerp(coastal_wave_depth_min, coastal_wave_depth_max, (1-seabedN.y)^2));
float  k     = saturate((1-t)*(1-t) - waves);                              // shoreline see-through
colour = lerp(surf, refr, k);
```
Our current `WaterShade` (lerp of two constants by depth + grazing sheen) maps to: `sea` = constant or map texture,
`refr` = the terrain already drawn under it (alpha blend with alpha = 1-k), `surf` Fresnel = `0.04 + 0.96·Fs`.

### (f) Terrain layer blend [sure]
Per tile, per layer i with blend weight `w_i` (tile blend map) and layer height `h_i` (base colour alpha):
```hlsl
w'_i = smoothstep(0.5 - h_i, 1.5 - h_i, w_i) + 0.001;     // height-aware: high texels win early
col  = Σ w'_i·tex_i(pos.xz / tiling_i) / Σ w'_i;          // tiling = g_blend_pixel_scale_array[tex].x (world units per repeat)
nrm  = Σ w'_i·nXZ_i / Σ w'_i  (NRO: A = n.x, G = n.z, R = roughness, B = AO)
col  = Overlay(col, tileOverlayColour);  tileAlpha = tex(alpha)*1.1 - 0.1;  accumulate premultiplied, divide by Σalpha
far  : lerp toward the baked global-blend colour with smoothstep(far_blend_range)
mid  : col = lerp(col, Overlay(col, midDetail(pos.xz/mid_tiling)), saturate(dist/mid_dist)*strength)
normal chain: layer normal (xz × normal_scales.z) in frame of tile normal (xz × normal_scales.y) in frame of lf_normal
```
`Overlay(a,b) = a<0.5 ? 2ab : 1-2(1-a)(1-b)` per channel. Our `TilePS` already samples `tileBlend`; adding the
`smoothstep(0.5-h, 1.5-h, w)` reweight (needs the layer textures' alpha = height) is the single biggest fidelity win.

### Constants cheat sheet
| constant | value | meaning |
|---|---|---|
| sun disc radius | 0.004363 rad | 0.25° |
| Ω/π | 1.904e-5 | sun radiance → diffuse irradiance/π |
| caustics scale | 1.3e-5 | × sun_colour |
| F0 dielectric | 0.04 | diffuse × 0.96 |
| env mip | 8·(1-((1-r)²)^1.8) | |
| Schlick SG | exp2(x(-5.55473x-6.98316)) | |
| Oren-Nayar σ | 1.1284 - 1.12525·gloss | |
| Rayleigh β | (5.8, 13.5, 33.1)e-6, H≈4854 u | fog |
| Mie β | 21e-6, H≈832 u, g = 0.76 | fog |
| fog density scales | 0.0125 (extinction), 0.018034 (constant-fog inscatter) | |
| water roughness | 0.05 | |
| water absorption tint | (0.3, 0.7, 0.4) over ~0.5 u path | |
| tone map | Reinhard ext., B², Lwhite² = 1/burn − 0.999 | |
