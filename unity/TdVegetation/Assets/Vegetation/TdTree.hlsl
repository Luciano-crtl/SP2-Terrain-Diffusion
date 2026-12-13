// SP2 Terrain Diffusion: the code shared by our tree shaders (bark, leaves, impostor).
//
// Trees are drawn by Graphics.RenderMeshIndirect, not as GameObjects: no per-object constants. Each instance is two float4 in _TdTrees:
//   (x, y, z, scale) relative to an anchor whose place in Unity's world is _TdOffset (the game's floating origin moves only _TdOffset),
//   (cos yaw, sin yaw, tint 0..1, phase 0..1).
// The culling compute shader (TdCull.compute) writes, for each level of detail, the visible instances into _TdVisible:
//   bits 0..23 the tree's index, 24..30 how far through the crossfade band (0..127), 31 the side of the band.
// The light is our own: the sun (URP's main light with its shadows), the sky (_TdSH, from RenderSettings.ambientProbe: the per-object
// probes are not set for indirect draws) and the fog. No additional lights.

#ifndef TD_TREE_INCLUDED
#define TD_TREE_INCLUDED

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

StructuredBuffer<float4> _TdTrees;
StructuredBuffer<uint> _TdVisible;
float4 _TdOffset;       // xyz: the anchor in Unity's world
float4 _TdWind;         // xz: direction the wind goes, y: strength 0..1, w: time (s)
float4 _TdSH[7];        // the sky's light, in the order of unity_SHAr..unity_SHC
float4 _TdSun;          // x: extra sun on the leaves seen against it (translucency), y: sky light on the bark x, z: on the leaves x

CBUFFER_START(UnityPerMaterial)
    float4 _BaseMap_ST;
    half4 _Color;
    half4 _TintA;           // leaves: two colours the trees vary between
    half4 _TintB;
    half4 _Translucent;     // leaves: colour of the light through them
    half _Cutoff;
    half _Smoothness;
    half _NormalStrength;
    float _Height;          // species: the height of the model (m), for the wind's bend
    float _Bend;            // how far the top sways (m at strength 1)
    float _Radius;          // impostor: the bounding sphere's radius (m) and its centre's height
    float _CentreY;
    float _Frames;          // impostor: frames along a side of the atlas
    float _FlipV;
CBUFFER_END

TEXTURE2D(_BaseMap);    SAMPLER(sampler_BaseMap);
TEXTURE2D(_NormalMap);  SAMPLER(sampler_NormalMap);

// ---- instances ----

struct TdInstance
{
    float3 position;    // Unity world
    float scale;
    float2 turn;        // cos, sin
    float tint, phase;
    float fade;         // 0..1 through the crossfade band
    uint upper;         // 1: drawn where the dither is under fade
};

TdInstance TdLoad(uint instanceID)
{
    uint e = _TdVisible[instanceID];
    uint i = e & 0xFFFFFFu;
    float4 a = _TdTrees[i * 2u], b = _TdTrees[i * 2u + 1u];
    TdInstance t;
    t.position = a.xyz + _TdOffset.xyz;
    t.scale = a.w;
    t.turn = b.xy;
    t.tint = b.z;
    t.phase = b.w;
    t.fade = ((e >> 24) & 127u) / 127.0;
    t.upper = e >> 31;
    return t;
}

float3 TdTurn(float3 v, float2 turn)        // model -> world rotation about Y (the same as TreeStreamer's matrices)
{
    return float3(turn.x * v.x + turn.y * v.z, v.y, -turn.y * v.x + turn.x * v.z);
}

float3 TdUnturn(float3 v, float2 turn)
{
    return float3(turn.x * v.x - turn.y * v.z, v.y, turn.y * v.x + turn.x * v.z);
}

// The wind: the whole tree bends (more toward the top), branches sway, leaves flutter. colour: g = branch sway, b = flutter, a = phase.
float3 TdWindOffset(float3 local, float3 root, half4 colour, TdInstance t)
{
    float strength = _TdWind.y, time = _TdWind.w;
    if (strength <= 0.0) return 0;
    float2 dir = _TdWind.xz;
    float h = saturate(local.y / max(_Height, 1.0));
    float gust = 0.65 + 0.35 * sin(time * 0.45 + t.phase * 6.2831 + dot(root.xz, float2(0.013, 0.021)));
    float bend = strength * _Bend * t.scale * h * h * gust;
    float sway = strength * t.scale * 0.12 * colour.g * sin(time * 1.6 + t.phase * 17.0 + colour.a * 6.2831);
    float flutter = strength * t.scale * 0.035 * colour.b * sin(time * 7.3 + colour.a * 40.0 + dot(local, 2.7));
    float3 o = float3(dir.x, 0, dir.y) * (bend + sway * 0.6);
    o.y = -0.25 * bend * h + sway * 0.4 + flutter;
    o.xz += flutter * float2(-dir.y, dir.x);
    return o;
}

// The crossfade between two levels of detail: interleaved gradient noise on the screen, complementary on the two sides.
void TdFadeClip(TdInstance t, float4 positionCS)
{
    if (t.fade <= 0.0) return;
    float n = frac(52.9829189 * frac(dot(floor(positionCS.xy), float2(0.06711056, 0.00583715))));
    clip(t.upper ? t.fade - n - 1e-4 : n - t.fade);
}

void TdFadeClipPacked(float fade, float upper, float4 positionCS)
{
    if (fade <= 0.0) return;
    float n = frac(52.9829189 * frac(dot(floor(positionCS.xy), float2(0.06711056, 0.00583715))));
    clip(upper > 0.5 ? fade - n - 1e-4 : n - fade);
}

// ---- light ----

half3 TdSky(float3 n)
{
    float4 v = float4(n, 1);
    half3 c;
    c.r = dot(_TdSH[0], v);
    c.g = dot(_TdSH[1], v);
    c.b = dot(_TdSH[2], v);
    float4 q = n.xyzz * n.yzzx;
    c.r += dot(_TdSH[3], q);
    c.g += dot(_TdSH[4], q);
    c.b += dot(_TdSH[5], q);
    c += _TdSH[6].rgb * (n.x * n.x - n.y * n.y);
    return max(c, 0);
}

Light TdSunAt(float3 positionWS, float4 positionCS)
{
#if defined(_MAIN_LIGHT_SHADOWS_SCREEN)
    float4 shadowCoord = float4(GetNormalizedScreenSpaceUV(positionCS), 0, 1);
#else
    float4 shadowCoord = TransformWorldToShadowCoord(positionWS);
#endif
    return GetMainLight(shadowCoord, positionWS, half4(1, 1, 1, 1));
}

// Diffuse wrap and a soft highlight; ao darkens the sky's light and the highlight (inside a crown the sky is hidden).
half3 TdShade(half3 albedo, float3 n, float3 positionWS, float4 positionCS, half ao, half wrap, half smoothness, half translucent, half sky)
{
    Light sun = TdSunAt(positionWS, positionCS);
    float3 v = SafeNormalize(GetWorldSpaceViewDir(positionWS));
    float3 l = sun.direction;
    half lit = sun.shadowAttenuation * sun.distanceAttenuation;
    half nl = dot(n, l);
    half diffuse = saturate((nl + wrap) / ((1 + wrap) * (1 + wrap)));
    half3 colour = albedo * sun.color * diffuse * lit;
    // the sun through the leaves, strongest looking toward it
    half through = translucent * lit * (0.3 + 0.7 * pow(saturate(dot(v, -l)), 4.0)) * saturate(0.6 - nl);
    colour += _Translucent.rgb * albedo * sun.color * through * _TdSun.x;
    colour += albedo * TdSky(n) * ao * sky;
    // a small highlight, Blinn-Phong normalised; occluded by ao
    float3 hv = SafeNormalize(l + v);
    half power = exp2(10.0 * smoothness + 1.0);
    half spec = pow(saturate(dot(n, hv)), power) * (power + 8.0) / 25.13 * 0.04 * saturate(nl);
    colour += sun.color * spec * lit * ao;
    return colour;
}

#endif
