// KKS Unified, 0.8.0: the room's Standard materials under unified ray-traced lighting. Same properties as Unity's
// Standard (metallic workflow), so the bridge switches a room material to it and back without losing anything; the
// lighting is no longer Unity's: every light of the plugin's list (the room's lamps and the characters' key light) with
// its ray-traced visibility, Unity's Standard BRDF for each, the ray-traced bounce light as the only indirect light, the
// ray-traced contact occlusion, one exposure. No ForwardAdd pass: Unity does not light these materials itself any more.
// Standard's keywords are read by the plugin into _KKSU_RoomFlags (one variant for all materials). No fog: the game's
// own room materials ignore its (bluish, linear) fog.
Shader "KKSUnified/RoomStandard"
{
    Properties
    {
        _Color("Color", Color) = (1, 1, 1, 1)
        _MainTex("Albedo", 2D) = "white" {}
        // 2026-11-11: Koikatsu's colour mask protocol (main_item, the studio's props): white tinted towards three colours by the
        // mask's red, green and blue, times the texture; colours, converted to linear, as every Koikatsu shader declares them
        // (2026-12-12: they were vectors here, read unconverted as light: a red fan and a mask's red ears came out near white)
        _ColorMask("Color Mask", 2D) = "black" {}
        _KKSU_MaskColor1("Mask colour 1", Color) = (1, 1, 1, 1)
        _Color2("Color2", Color) = (1, 1, 1, 1)
        _Color3("Color3", Color) = (1, 1, 1, 1)
        _KKSU_RoomColorMask("Colour mask on", Float) = 0
        // 2026-12-12: the studio items' patterns (RoomSurface.cginc)
        _PatternMask1("Pattern 1", 2D) = "white" {}
        _PatternMask2("Pattern 2", 2D) = "white" {}
        _PatternMask3("Pattern 3", 2D) = "white" {}
        _Color1_2("Pattern colour 1", Color) = (1, 1, 1, 1)
        _Color2_2("Pattern colour 2", Color) = (1, 1, 1, 1)
        _Color3_2("Pattern colour 3", Color) = (1, 1, 1, 1)
        _Patternuv1("Pattern 1 place", Vector) = (0, 0, 1, 1)
        _Patternuv2("Pattern 2 place", Vector) = (0, 0, 1, 1)
        _Patternuv3("Pattern 3 place", Vector) = (0, 0, 1, 1)
        _patternrotator1("Pattern 1 turn", Float) = 0
        _patternrotator2("Pattern 2 turn", Float) = 0
        _patternrotator3("Pattern 3 turn", Float) = 0
        _patternclamp1("Pattern 1 clamped", Float) = 0
        _patternclamp2("Pattern 2 clamped", Float) = 0
        _patternclamp3("Pattern 3 clamped", Float) = 0
        _KKSU_RoomPatterns("Patterns on", Float) = 0
        _Cutoff("Alpha Cutoff", Range(0.0, 1.0)) = 0.5
        _Glossiness("Smoothness", Range(0.0, 1.0)) = 0.5
        _GlossMapScale("Smoothness Scale", Range(0.0, 1.0)) = 1.0
        _SmoothnessTextureChannel("Smoothness texture channel", Float) = 0
        [Gamma] _Metallic("Metallic", Range(0.0, 1.0)) = 0.0
        _MetallicGlossMap("Metallic", 2D) = "white" {}
        _BumpScale("Scale", Float) = 1.0
        _BumpMap("Normal Map", 2D) = "bump" {}
        _OcclusionStrength("Strength", Range(0.0, 1.0)) = 1.0
        _OcclusionMap("Occlusion", 2D) = "white" {}
        _EmissionColor("Color", Color) = (0, 0, 0)
        _EmissionMap("Emission", 2D) = "white" {}
        // 2026-12-13: Koikatsu's studio items: how strongly they glow (the item panel's slider sets it by this name); 1 for all others
        _EmissionPower("Studio glow strength", Float) = 1
        _KKSU_StudioGlow("KKSU a studio item made to glow", Float) = 0
        // x _NORMALMAP, y _METALLICGLOSSMAP, z _EMISSION, w _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A (set by the plugin)
        _KKSU_RoomFlags("KKSU room flags", Vector) = (0, 0, 0, 0)
        // 2026-11-17: 1 = the normal map by its own tiling (_BumpMap_ST, set by the plugin for a material taken by its
        // properties: Shader Forge and the like transform each texture by its own); 0 = by the main texture's, as Standard
        _KKSU_BumpOwnST("KKSU normal map by its own tiling", Float) = 0
        // 0.9.14: 1 = cut out by the albedo's alpha at _Cutoff (Standard's cutout mode: plants, flowers, hedges, lattices)
        _KKSU_RoomCutout("KKSU room cutout", Float) = 0
        // 0.9.35: the material's class optics (set by the plugin): x smoothness, y metallic (-1: its own), z passes, w 1 = set
        _KKSU_Optics("KKSU optics", Vector) = (-1, -1, 0, 0)
        _KKSU_Coat ("Clear coat (weight, smoothness)", Vector) = (0, 0, 0, 0)
        _KKSU_Sheen ("Cloth sheen (weight, roughness)", Vector) = (0, 0, 0, 0)
        _KKSU_PartCount("KKSU parts", Float) = 0
        // 2026-11-11 the realistic style: what the material is made of as measured (the rule packs' kksrt.albedoMin / albedoMax /
        // relief, set by the plugin): x, y the albedo range (linear luminance), z the relief (mm), w 1 = given
        _KKSU_Measured("KKSU measured (albedo min, max, relief mm, set)", Vector) = (0, 0, 0, 0)
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        LOD 300

        Pass
        {
            Name "FORWARD"
            Tags { "LightMode" = "ForwardBase" }

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "RoomSurface.cginc"
            ENDCG
        }

        // the depth texture and Unity's shadow maps still see the room
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            CGPROGRAM
            #pragma vertex vertShadow
            #pragma fragment fragShadow
            #pragma target 3.0
            #pragma multi_compile_shadowcaster
            #include "UnityCG.cginc"
            #include "../KKSUMipBias.cginc" // 2026-11-13: tex2D with the super resolution mip bias

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;
            half _Cutoff;
            float _KKSU_RoomCutout;

            struct v2fShadow
            {
                V2F_SHADOW_CASTER;
                float2 uv : TEXCOORD1;
            };

            v2fShadow vertShadow(appdata_base v)
            {
                v2fShadow o;
                o.uv = TRANSFORM_TEX(v.texcoord, _MainTex);
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }

            float4 fragShadow(v2fShadow i) : SV_Target
            {
                // 0.9.14: cut-out materials as cut out in the depth texture too (the rays rebuild the surfaces from it)
                if (_KKSU_RoomCutout > 0.5)
                    clip(tex2D(_MainTex, i.uv).a * _Color.a - _Cutoff);
                SHADOW_CASTER_FRAGMENT(i)
            }
            ENDCG
        }
    }
}
