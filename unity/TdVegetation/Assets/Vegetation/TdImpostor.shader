// SP2 Terrain Diffusion: a far tree as a picture (impostor).
// The tree was drawn (pass TdBake of SP2TD/Tree) from _Frames x _Frames directions over the upper half of a sphere, laid out by the
// hemi-octahedral map, one direction per slice of _TdAlbedo (albedo x occlusion, alpha: covered) and _TdNormals (model-space
// normal; alpha: height x 0.49, + 0.5 for wood). Here a square faces the camera (in the shadow pass: the sun) and each pixel blends the four nearest directions, each
// read where the pixel's point on the square falls in that picture.
Shader "SP2TD/Impostor"
{
    Properties
    {
        _TdAlbedo ("Albedo slices", 2DArray) = "" {}
        _TdNormals ("Normal slices", 2DArray) = "" {}
        _Color ("Colour", Color) = (1, 1, 1, 1)
        _TintA ("Tint A", Color) = (1, 1, 1, 1)
        _TintB ("Tint B", Color) = (1, 1, 1, 1)
        _Translucent ("Light through", Color) = (0.9, 1.0, 0.45, 1)
        _Cutoff ("Cut-off", Range(0, 1)) = 0.3
        _Smoothness ("Smoothness", Range(0, 1)) = 0.15
        _Height ("Model height (m)", Float) = 18
        _Bend ("Sway", Float) = 0
        _Radius ("Radius (m)", Float) = 10
        _CentreY ("Centre height (m)", Float) = 9
        _Frames ("Frames along a side", Float) = 8
        _FlipV ("Flip V", Float) = 0
    }

    HLSLINCLUDE
    #pragma target 4.5
    #define TD_IMPOSTOR 1
    #include "TdTree.hlsl"

    TEXTURE2D_ARRAY(_TdAlbedo);   SAMPLER(sampler_TdAlbedo);
    TEXTURE2D_ARRAY(_TdNormals);  SAMPLER(sampler_TdNormals);

    struct Attributes
    {
        float4 positionOS : POSITION;   // the corners, x and y in -1..1
        uint instanceID : SV_InstanceID;
    };

    struct Varyings
    {
        float4 positionCS : SV_POSITION;
        float4 uv01 : TEXCOORD0;     // frame uv of the first two directions
        float4 uv23 : TEXCOORD1;
        float4 slices : TEXCOORD2;
        float4 weights : TEXCOORD3;
        float3 positionWS : TEXCOORD4;
        float4 turnTint : TEXCOORD5;  // cos, sin, tint
        float4 fade : TEXCOORD6;      // fade, upper, fog
    };

    float2 OctEncode(float3 d)          // upper hemisphere -> 0..1
    {
        d /= abs(d.x) + abs(d.y) + abs(d.z);
        return float2(d.x + d.z, d.x - d.z) * 0.5 + 0.5;
    }

    float3 OctDecode(float2 uv)
    {
        float2 f = uv * 2.0 - 1.0;
        float2 p = float2(f.x + f.y, f.x - f.y) * 0.5;
        return normalize(float3(p.x, 1.0 - abs(p.x) - abs(p.y), p.y));
    }

    // The frame's axes for a direction (the same as ImpostorBaker.Basis).
    void Basis(float3 d, out float3 r, out float3 u)
    {
        r = abs(d.y) > 0.999 ? float3(1, 0, 0) : normalize(cross(float3(0, 1, 0), d));
        u = cross(d, r);
    }

    float2 FrameUv(float3 p, float2 cell, float n, float radius)
    {
        float3 d = OctDecode((cell + 0.5) / n), r, u;
        Basis(d, r, u);
        float2 s = clamp(float2(dot(p, r), dot(p, u)) / radius, -0.998, 0.998) * 0.5 + 0.5;
        if (_FlipV > 0.5) s.y = 1.0 - s.y;
        return s;
    }

    Varyings Place(Attributes v, float3 towardViewer, bool shadow)
    {
        TdInstance t = TdLoad(v.instanceID);
        float radius = _Radius * t.scale;
        float3 centre = t.position + float3(0, _CentreY * t.scale, 0);
        float3 look = shadow ? towardViewer : SafeNormalize(towardViewer - centre);
        float3 local = TdUnturn(look, t.turn);
        local.y = max(local.y, 0.02);
        local = normalize(local);
        float3 r, u;
        Basis(local, r, u);
        float3 p = (r * v.positionOS.x + u * v.positionOS.y) * radius;   // on the square, model frame, from the centre

        float n = _Frames;
        float2 g = clamp(OctEncode(local) * n - 0.5, 0.0, n - 1.0);
        float2 c0 = floor(g), c1 = min(c0 + 1.0, n - 1.0), f = g - c0;
        Varyings o;
        o.uv01 = float4(FrameUv(p, c0, n, radius), FrameUv(p, float2(c1.x, c0.y), n, radius));
        o.uv23 = float4(FrameUv(p, float2(c0.x, c1.y), n, radius), FrameUv(p, c1, n, radius));
        o.slices = float4(c0.y * n + c0.x, c0.y * n + c1.x, c1.y * n + c0.x, c1.y * n + c1.x);
        o.weights = float4((1 - f.x) * (1 - f.y), f.x * (1 - f.y), (1 - f.x) * f.y, f.x * f.y);
        o.positionWS = centre + TdTurn(p, t.turn);
        o.positionCS = TransformWorldToHClip(o.positionWS);
        o.turnTint = float4(t.turn, t.tint, 0);
        o.fade = float4(t.fade, t.upper, ComputeFogFactor(o.positionCS.z), 0);
        return o;
    }

    void Read(Varyings i, out half4 albedo, out half4 normal)
    {
        albedo = SAMPLE_TEXTURE2D_ARRAY(_TdAlbedo, sampler_TdAlbedo, i.uv01.xy, i.slices.x) * i.weights.x
               + SAMPLE_TEXTURE2D_ARRAY(_TdAlbedo, sampler_TdAlbedo, i.uv01.zw, i.slices.y) * i.weights.y
               + SAMPLE_TEXTURE2D_ARRAY(_TdAlbedo, sampler_TdAlbedo, i.uv23.xy, i.slices.z) * i.weights.z
               + SAMPLE_TEXTURE2D_ARRAY(_TdAlbedo, sampler_TdAlbedo, i.uv23.zw, i.slices.w) * i.weights.w;
        normal = SAMPLE_TEXTURE2D_ARRAY(_TdNormals, sampler_TdNormals, i.uv01.xy, i.slices.x) * i.weights.x
               + SAMPLE_TEXTURE2D_ARRAY(_TdNormals, sampler_TdNormals, i.uv01.zw, i.slices.y) * i.weights.y
               + SAMPLE_TEXTURE2D_ARRAY(_TdNormals, sampler_TdNormals, i.uv23.xy, i.slices.z) * i.weights.z
               + SAMPLE_TEXTURE2D_ARRAY(_TdNormals, sampler_TdNormals, i.uv23.zw, i.slices.w) * i.weights.w;
        clip(albedo.a - _Cutoff);
    }
    ENDHLSL

    SubShader
    {
        Tags { "RenderType" = "TransparentCutout" "Queue" = "AlphaTest" "RenderPipeline" = "UniversalPipeline" "DisableBatching" = "True" }

        Pass
        {
            Name "Forward"
            Tags { "LightMode" = "UniversalForward" }
            Cull Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile_fog

            Varyings Vert(Attributes v) { return Place(v, _WorldSpaceCameraPos, false); }

            half4 Frag(Varyings i) : SV_Target
            {
                TdFadeClipPacked(i.fade.x, i.fade.y, i.positionCS);
                half4 albedo, packed;
                Read(i, albedo, packed);
                half cover = max(albedo.a, 1e-3);
                half leaves = 1.0 - saturate((packed.a / cover - 0.4) * 5.0);   // wood is 0.5..1
                half3 c = albedo.rgb / cover * _Color.rgb;
                c *= lerp(half3(1, 1, 1), lerp(_TintA.rgb, _TintB.rgb, i.turnTint.z) / max(lerp(_TintA.rgb, _TintB.rgb, 0.5), 1e-3), leaves);
                float3 n = normalize(TdTurn(packed.xyz / cover * 2.0 - 1.0, i.turnTint.xy));
                half3 colour = TdShade(c, n, i.positionWS, i.positionCS, 1.0, lerp(0.15, 0.5, leaves), _Smoothness, leaves, lerp(_TdSun.y, _TdSun.z, leaves));
                return half4(MixFog(colour, i.fade.z), 1);
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ZWrite On
            ColorMask 0
            Cull Off
            HLSLPROGRAM
            #pragma vertex VertShadow
            #pragma fragment FragShadow

            float3 _LightDirection;

            Varyings VertShadow(Attributes v)
            {
                Varyings o = Place(v, _LightDirection, true);
                float4 cs = TransformWorldToHClip(ApplyShadowBias(o.positionWS, _LightDirection, _LightDirection));
            #if UNITY_REVERSED_Z
                cs.z = min(cs.z, UNITY_NEAR_CLIP_VALUE);
            #else
                cs.z = max(cs.z, UNITY_NEAR_CLIP_VALUE);
            #endif
                o.positionCS = cs;
                return o;
            }

            half4 FragShadow(Varyings i) : SV_Target
            {
                TdFadeClipPacked(i.fade.x, i.fade.y, i.positionCS);
                half4 a, n;
                Read(i, a, n);
                return 0;
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ZWrite On
            ColorMask R
            Cull Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragDepth

            Varyings Vert(Attributes v) { return Place(v, _WorldSpaceCameraPos, false); }

            half4 FragDepth(Varyings i) : SV_Target
            {
                TdFadeClipPacked(i.fade.x, i.fade.y, i.positionCS);
                half4 a, n;
                Read(i, a, n);
                return i.positionCS.z;
            }
            ENDHLSL
        }
    }
}
