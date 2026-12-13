// SP2 Terrain Diffusion: bark and leaves of our own trees (TdTree.hlsl says how they are drawn).
// _TD_LEAVES: cut out by the picture's alpha, both sides, the crown's rounded normals from the mesh, light through the leaves.
// Vertex colour: r = ambient occlusion, g = branch sway, b = leaf flutter, a = phase.
// Pass TdBake draws the plain model (no instances, no wind) into the impostor atlas: albedo x occlusion and alpha, normal and height.
Shader "SP2TD/Tree"
{
    Properties
    {
        _BaseMap ("Picture", 2D) = "white" {}
        _NormalMap ("Normal map (bark)", 2D) = "bump" {}
        _Color ("Colour", Color) = (1, 1, 1, 1)
        _TintA ("Tint A (leaves)", Color) = (1, 1, 1, 1)
        _TintB ("Tint B (leaves)", Color) = (1, 1, 1, 1)
        _Translucent ("Light through (leaves)", Color) = (0.9, 1.0, 0.45, 1)
        _Cutoff ("Cut-off", Range(0, 1)) = 0.45
        _Smoothness ("Smoothness", Range(0, 1)) = 0.2
        _NormalStrength ("Normal strength", Float) = 1
        _Height ("Model height (m)", Float) = 18
        _Bend ("Sway at the top (m)", Float) = 0.6
        _Radius ("Radius", Float) = 10
        _CentreY ("Centre height", Float) = 9
        _Frames ("Impostor frames", Float) = 8
        _FlipV ("Flip impostor V", Float) = 0
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 2
    }

    HLSLINCLUDE
    #pragma target 4.5
    #pragma multi_compile_local _ _TD_LEAVES
    #include "TdTree.hlsl"

    struct Attributes
    {
        float4 positionOS : POSITION;
        float3 normalOS : NORMAL;
        float4 tangentOS : TANGENT;
        float2 uv : TEXCOORD0;
        half4 colour : COLOR;
        uint instanceID : SV_InstanceID;
    };

    struct Varyings
    {
        float4 positionCS : SV_POSITION;
        float2 uv : TEXCOORD0;
        float3 positionWS : TEXCOORD1;
        float3 normalWS : TEXCOORD2;
        float4 tangentWS : TEXCOORD3;
        half4 colour : TEXCOORD4;      // r: ao, g: tint 0..1
        float4 fade : TEXCOORD5;       // x: fade, y: upper, z: fog
    };

    float3 PlaceVertex(Attributes v, TdInstance t, out float3 normalWS, out float4 tangentWS)
    {
        float3 local = v.positionOS.xyz * t.scale;
        float3 world = t.position + TdTurn(local, t.turn);
        world += TdWindOffset(v.positionOS.xyz, t.position, v.colour, t);
        normalWS = TdTurn(v.normalOS, t.turn);
        tangentWS = float4(TdTurn(v.tangentOS.xyz, t.turn), v.tangentOS.w);
        return world;
    }

    Varyings Vert(Attributes v)
    {
        TdInstance t = TdLoad(v.instanceID);
        Varyings o;
        float3 n;
        float4 tg;
        o.positionWS = PlaceVertex(v, t, n, tg);
        o.positionCS = TransformWorldToHClip(o.positionWS);
        o.normalWS = n;
        o.tangentWS = tg;
        o.uv = TRANSFORM_TEX(v.uv, _BaseMap);
        o.colour = half4(v.colour.r, t.tint, 0, 0);
        o.fade = float4(t.fade, t.upper, ComputeFogFactor(o.positionCS.z), 0);
        return o;
    }

    half4 Picture(float2 uv)
    {
        half4 c = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, uv) * _Color;
    #if defined(_TD_LEAVES)
        clip(c.a - _Cutoff);
    #endif
        return c;
    }

    float3 SurfaceNormal(Varyings i, bool front)
    {
        float3 n = normalize(i.normalWS);
    #if !defined(_TD_LEAVES)
        half4 packed = SAMPLE_TEXTURE2D(_NormalMap, sampler_NormalMap, i.uv);
        half3 tn = UnpackNormalScale(packed, _NormalStrength);
        float3 t = normalize(i.tangentWS.xyz);
        float3 b = cross(n, t) * i.tangentWS.w;
        n = normalize(tn.x * t + tn.y * b + tn.z * n);
    #endif
        return n;
    }
    ENDHLSL

    SubShader
    {
        Tags { "RenderType" = "TransparentCutout" "Queue" = "AlphaTest" "RenderPipeline" = "UniversalPipeline" "DisableBatching" = "True" }

        Pass
        {
            Name "Forward"
            Tags { "LightMode" = "UniversalForward" }
            Cull [_Cull]
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile_fog

            half4 Frag(Varyings i, bool front : SV_IsFrontFace) : SV_Target
            {
                TdFadeClipPacked(i.fade.x, i.fade.y, i.positionCS);
                half4 c = Picture(i.uv);
                float3 n = SurfaceNormal(i, front);
                half ao = i.colour.r;
            #if defined(_TD_LEAVES)
                c.rgb *= lerp(_TintA.rgb, _TintB.rgb, i.colour.g);
                half3 colour = TdShade(c.rgb, n, i.positionWS, i.positionCS, ao, 0.5, _Smoothness, 1.0, _TdSun.z);
            #else
                half3 colour = TdShade(c.rgb, n, i.positionWS, i.positionCS, ao, 0.15, _Smoothness, 0.0, _TdSun.y);
            #endif
                return half4(MixFog(colour, i.fade.z), 1);
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull Off
            HLSLPROGRAM
            #pragma vertex VertShadow
            #pragma fragment FragShadow
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW

            float3 _LightDirection;
            float3 _LightPosition;

            Varyings VertShadow(Attributes v)
            {
                TdInstance t = TdLoad(v.instanceID);
                Varyings o = (Varyings)0;
                float3 n;
                float4 tg;
                o.positionWS = PlaceVertex(v, t, n, tg);
            #if defined(_CASTING_PUNCTUAL_LIGHT_SHADOW)
                float3 l = normalize(_LightPosition - o.positionWS);
            #else
                float3 l = _LightDirection;
            #endif
                float4 cs = TransformWorldToHClip(ApplyShadowBias(o.positionWS, n, l));
            #if UNITY_REVERSED_Z
                cs.z = min(cs.z, UNITY_NEAR_CLIP_VALUE);
            #else
                cs.z = max(cs.z, UNITY_NEAR_CLIP_VALUE);
            #endif
                o.positionCS = cs;
                o.uv = TRANSFORM_TEX(v.uv, _BaseMap);
                o.fade = float4(t.fade, t.upper, 0, 0);
                return o;
            }

            half4 FragShadow(Varyings i) : SV_Target
            {
                TdFadeClipPacked(i.fade.x, i.fade.y, i.positionCS);
                Picture(i.uv);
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
            Cull [_Cull]
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragDepth

            half4 FragDepth(Varyings i) : SV_Target
            {
                TdFadeClipPacked(i.fade.x, i.fade.y, i.positionCS);
                Picture(i.uv);
                return i.positionCS.z;
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }
            ZWrite On
            Cull [_Cull]
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragDepthNormals

            half4 FragDepthNormals(Varyings i, bool front : SV_IsFrontFace) : SV_Target
            {
                TdFadeClipPacked(i.fade.x, i.fade.y, i.positionCS);
                Picture(i.uv);
                return half4(NormalizeNormalPerPixel(SurfaceNormal(i, front)), 0);
            }
            ENDHLSL
        }

        // The impostor's pictures: an orthographic view along _TdBakeDir, no wind, into two targets.
        Pass
        {
            Name "TdBake"
            Tags { "LightMode" = "TdBake" }
            ZWrite On
            ZTest LEqual
            Cull Off
            HLSLPROGRAM
            #pragma vertex VertBake
            #pragma fragment FragBake

            float4 _TdBakeRight, _TdBakeUp, _TdBakeDir, _TdBakeCentre;   // centre.w: half the frame's size (m)

            struct BakeVaryings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 normalOS : TEXCOORD1;
                float4 tangentOS : TEXCOORD2;
                half4 colour : TEXCOORD3;
                float height : TEXCOORD4;
            };

            BakeVaryings VertBake(Attributes v)
            {
                BakeVaryings o;
                float3 p = v.positionOS.xyz - _TdBakeCentre.xyz;
                float r = _TdBakeCentre.w;
                float depth = dot(p, _TdBakeDir.xyz) / (4.0 * r);
            #if UNITY_REVERSED_Z
                float z = 0.5 + depth;
            #else
                float z = 0.5 - depth;
            #endif
                o.positionCS = float4(dot(p, _TdBakeRight.xyz) / r, dot(p, _TdBakeUp.xyz) / r, z, 1);
            #if UNITY_UV_STARTS_AT_TOP
                o.positionCS.y = -o.positionCS.y;
            #endif
                o.uv = TRANSFORM_TEX(v.uv, _BaseMap);
                o.normalOS = v.normalOS;
                o.tangentOS = v.tangentOS;
                o.colour = v.colour;
                o.height = saturate(v.positionOS.y / max(_Height, 1.0));
                return o;
            }

            void FragBake(BakeVaryings i, out half4 albedo : SV_Target0, out half4 normal : SV_Target1)
            {
                half4 c = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv) * _Color;
                float3 n = normalize(i.normalOS);
            #if defined(_TD_LEAVES)
                clip(c.a - _Cutoff);
                c.rgb *= lerp(_TintA.rgb, _TintB.rgb, 0.5);
            #else
                half3 tn = UnpackNormalScale(SAMPLE_TEXTURE2D(_NormalMap, sampler_NormalMap, i.uv), _NormalStrength);
                float3 t = normalize(i.tangentOS.xyz);
                n = normalize(tn.x * t + tn.y * cross(n, t) * i.tangentOS.w + tn.z * n);
            #endif
                // alpha: covered. The normal's alpha: the height on the model x 0.5, plus 0.5 for wood (leaves let the light through).
                albedo = half4(c.rgb * i.colour.r, 1.0);
            #if defined(_TD_LEAVES)
                normal = half4(n * 0.5 + 0.5, i.height * 0.49);
            #else
                normal = half4(n * 0.5 + 0.5, 0.5 + i.height * 0.49);
            #endif
            }
            ENDHLSL
        }
    }
}
