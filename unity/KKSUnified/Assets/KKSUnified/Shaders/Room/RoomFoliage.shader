// Upgrade NOTE: removed variant '__' where variant LOD_FADE_PERCENTAGE is used.

// KKS Unified, 0.9.13: the maps' SpeedTree trees, palms, grass and flowers (Nature/SpeedTree) under unified ray-traced
// lighting. Same properties and keywords as Unity's SpeedTree shader and its own vertex code (wind, LOD fading, leaves
// turned to the camera), so the bridge switches a material to it and back without losing anything. The lighting is the
// room's: every light of the plugin's list with its ray-traced visibility (Lambert; thin leaves let some of a light through
// from behind), the ray-traced bounce light (sky and bounces, already traced for these pixels from the depth) times the
// ray-traced occlusion as the only indirect light, one exposure. Unity lit them with its own flat ambient: a tree in the
// shade of a house was as bright as one in the open, and flowers at night kept their daytime colours.
Shader "KKSUnified/RoomFoliage"
{
    Properties
    {
        _Color ("Main Color", Color) = (1, 1, 1, 1)
        _HueVariation ("Hue Variation", Color) = (1.0, 0.5, 0.0, 0.1)
        _MainTex ("Base (RGB) Trans (A)", 2D) = "white" {}
        _DetailTex ("Detail", 2D) = "black" {}
        _BumpMap ("Normal Map", 2D) = "bump" {}
        _Cutoff ("Alpha Cutoff", Range(0, 1)) = 0.333
        [MaterialEnum(Off,0,Front,1,Back,2)] _Cull ("Cull", Int) = 2
        [MaterialEnum(None,0,Fastest,1,Fast,2,Better,3,Best,4,Palm,5)] _WindQuality ("Wind Quality", Range(0, 5)) = 0
        _KKSU_Optics("KKSU optics", Vector) = (-1, -1, 0, 0)
        // 2026-11-11 the realistic style: the measured albedo range (the rule packs, as RoomStandard's): x min, y max, w 1 given
        _KKSU_Measured("KKSU measured (albedo min, max, relief mm, set)", Vector) = (0, 0, 0, 0)
    }

    SubShader
    {
        Tags { "Queue" = "Geometry" "IgnoreProjector" = "True" "RenderType" = "Opaque" "DisableBatching" = "LODFading" }
        LOD 400
        Cull [_Cull]

        CGINCLUDE
        #include "UnityCG.cginc"
        #include "../KKSUMipBias.cginc" // 2026-11-13: tex2D with the super resolution mip bias
        #define SPEEDTREE_Y_UP
        #ifdef GEOM_TYPE_BRANCH_DETAIL
            #define GEOM_TYPE_BRANCH
        #endif
        #define ENABLE_WIND
        #include "SpeedTreeVertex.cginc"
        #if defined(GEOM_TYPE_FROND) || defined(GEOM_TYPE_LEAF) || defined(GEOM_TYPE_FACING_LEAF)
            #define SPEEDTREE_ALPHATEST
        #endif
        sampler2D _MainTex;
        float4 _MainTex_TexelSize; // 2026-11-11
        float4 _KKSU_Measured;     // 2026-11-11
        sampler2D _DetailTex;
        sampler2D _BumpMap;
        fixed _Cutoff;
        half4 _HueVariation;
        fixed4 _Color;
        ENDCG

        Pass
        {
            Name "FORWARD"
            Tags { "LightMode" = "ForwardBase" }

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            // multi_compile, not shader_feature: the bundle has no material of its own to keep these variants
            #pragma multi_compile_local __ GEOM_TYPE_BRANCH GEOM_TYPE_BRANCH_DETAIL GEOM_TYPE_FROND GEOM_TYPE_LEAF GEOM_TYPE_MESH
            #pragma multi_compile_vertex  LOD_FADE_PERCENTAGE
            #pragma multi_compile __ LOD_FADE_CROSSFADE
            #pragma multi_compile_instancing
            #pragma instancing_options assumeuniformscaling maxcount:50
            #pragma multi_compile_fog
            #include "../KKSULights.cginc"

            float4 _KKSU_RoomGI;
            float4 _KKSU_RoomAO;
            float _KKSU_RoomRealistic; // 2026-11-11: the realistic style (global, the plugin)
            float4 _KKSU_RTIndirectSize;
            float4 _KKSU_RTAOSize;
            Texture2D _KKSU_RTIndirect;
            Texture2D _KKSU_RTAO;

            struct v2f
            {
                float4 pos : SV_POSITION;
                float4 uvHue : TEXCOORD0;       // xy the texture, z how much of the hue variation
                float3 detail : TEXCOORD1;      // the branch detail's uv and blend
                float3 worldPos : TEXCOORD2;
                float3 worldNormal : TEXCOORD3;
                float4 worldTangent : TEXCOORD4;
                float4 screenPos : TEXCOORD5;
                UNITY_FOG_COORDS(6)
                fixed4 color : COLOR;           // the main colour times the tree's own baked occlusion
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert(SpeedTreeVB v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.uvHue.xy = v.texcoord.xy;
                o.color = _Color;
                o.color.rgb *= v.color.r;
                float hue = frac(unity_ObjectToWorld[0].w + unity_ObjectToWorld[1].w + unity_ObjectToWorld[2].w);
                hue += frac(v.vertex.x + v.normal.y + v.normal.x) * 0.5 - 0.3;
                o.uvHue.z = saturate(hue * _HueVariation.a);
                o.uvHue.w = 0.0;
                #ifdef GEOM_TYPE_BRANCH_DETAIL
                    o.detail.xy = v.texcoord2.xy;
                    o.detail.z = v.color.a == 0 ? v.texcoord2.z : 2.5;
                #endif
                OffsetSpeedTreeVertex(v, unity_LODFade.x);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                o.worldTangent = float4(UnityObjectToWorldDir(v.tangent.xyz), v.tangent.w * unity_WorldTransformParams.w);
                o.screenPos = ComputeScreenPos(o.pos);
                UNITY_TRANSFER_FOG(o, o.pos);
                return o;
            }

            // bilinear from the four nearest texels (Load: textures without samplers), as RoomStandard. 0.9.63: by depth too
            // (a leaf against the sky took the sky's texels), for the leaf's own normal n (directional indirect light: turn),
            // and turnBack for its other side (a thin leaf passes part of the light from behind, as it does the lamps')
            float3 RoomIndirect(float2 uv, float3 n, out float turn, out float turnBack)
            {
                turn = 1.0;
                turnBack = 1.0;
                if (_KKSU_RoomGI.x < 0.5 || _KKSU_RTIndirectSize.x < 1.0)
                    return float3(0.0, 0.0, 0.0);
                int2 last = int2(_KKSU_RTIndirectSize.xy) - 1;
                int2 b;
                float4 w = KKSU_HalfSizeWeights(uv, _KKSU_RTIndirectSize.xy, b);
                float3 a00 = _KKSU_RTIndirect.Load(int3(clamp(b, int2(0, 0), last), 0)).rgb;
                float3 a10 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0)).rgb;
                float3 a01 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0)).rgb;
                float3 a11 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0)).rgb;
                float3 light = max(a00 * w.x + a10 * w.y + a01 * w.z + a11 * w.w, 0.0);
                float4 d = KKSU_IndirectDirection(_KKSU_RTIndirect, b, last, w);
                float luma = KKSU_Luma(light);
                turn = KKSU_TurnFor(d, luma, n);
                turnBack = KKSU_TurnFor(d, luma, -n);
                // 0.10.29: and lights 4 - 15, direct (before: inside the indirect light)
                float3 manyDir;
                float manyFacing;
                return light + KKSU_ManyLight(uv, manyDir, manyFacing);
            }

            float RoomOcclusion(float2 uv)
            {
                if (_KKSU_RTAOSize.x < 1.0)
                    return 1.0;
                int2 last = int2(_KKSU_RTAOSize.xy) - 1;
                int2 b;
                float4 w = KKSU_HalfSizeWeights(uv, _KKSU_RTAOSize.xy, b); // 0.9.63: by depth too
                float a00 = _KKSU_RTAO.Load(int3(clamp(b, int2(0, 0), last), 0)).r;
                float a10 = _KKSU_RTAO.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0)).r;
                float a01 = _KKSU_RTAO.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0)).r;
                float a11 = _KKSU_RTAO.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0)).r;
                return saturate(dot(w, float4(a00, a10, a01, a11)));
            }

            float4 frag(v2f i, float facing : VFACE) : SV_Target
            {
                UNITY_APPLY_DITHER_CROSSFADE(i.pos.xy);
                half4 diffuseColor = tex2D(_MainTex, i.uvHue.xy);
                #ifdef SPEEDTREE_ALPHATEST
                    clip(diffuseColor.a * _Color.a - _Cutoff);
                #endif
                #ifdef GEOM_TYPE_BRANCH_DETAIL
                    half4 detailColor = tex2D(_DetailTex, i.detail.xy);
                    diffuseColor.rgb = lerp(diffuseColor.rgb, detailColor.rgb, i.detail.z < 2.0 ? saturate(i.detail.z) : detailColor.a);
                #endif
                // SpeedTree's hue variation (its brightness kept)
                half3 shifted = lerp(diffuseColor.rgb, _HueVariation.rgb, i.uvHue.z);
                half maxBase = max(diffuseColor.r, max(diffuseColor.g, diffuseColor.b));
                half newMaxBase = max(shifted.r, max(shifted.g, shifted.b));
                maxBase = maxBase / max(newMaxBase, 1e-4) * 0.5 + 0.5;
                float3 albedo = KKSU_BaseTint(saturate(shifted * maxBase) * i.color.rgb);
                // 2026-11-11, the realistic style (as RoomStandard): the texture's mean round here brought into the measured
                // albedo range of what it is - the rule packs' where they name it, else by what SpeedTree draws: leaves 0.08 - 0.18
                // (conifers to deciduous summer leaves), trunks and branches as bark 0.1 - 0.25 (an estimate). The maps' foliage
                // is painted a light lime; real leaves are a dark green whose light comes through them from behind
                if (_KKSU_RoomRealistic > 0.5)
                {
                    const float3 lw = float3(0.2126, 0.7152, 0.0722);
                    #ifdef SPEEDTREE_ALPHATEST
                        float2 range = float2(0.08, 0.18);
                    #else
                        float2 range = float2(0.10, 0.25);
                    #endif
                    range = _KKSU_Measured.w > 0.5 ? _KKSU_Measured.xy : range;
                    float texSize = max(_MainTex_TexelSize.z, _MainTex_TexelSize.w);
                    float3 around = tex2Dlod(_MainTex, float4(i.uvHue.xy, 0.0, max(log2(max(texSize, 1.0)) - 3.0, 0.0))).rgb;
                    float mean = max(dot(around * _Color.rgb, lw), 1e-4); // without the tree's baked occlusion (i.color): that stays a factor
                    albedo *= clamp(mean, range.x, range.y) / mean;
                }

                // two-sided cards: the back face's normal turned towards the viewer
                float3 n = normalize(i.worldNormal) * (facing > 0.0 ? 1.0 : -1.0);
                if (dot(i.worldTangent.xyz, i.worldTangent.xyz) > 1e-8)
                {
                    float3 t = normalize(i.worldTangent.xyz);
                    float3 bt = cross(n, t) * (i.worldTangent.w < 0.0 ? -1.0 : 1.0);
                    float3 tn = UnpackNormal(tex2D(_BumpMap, i.uvHue.xy));
                    n = normalize(t * tn.x + bt * tn.y + n * tn.z);
                }

                float2 screenUV = i.screenPos.xy / max(i.screenPos.w, 1e-5);
                kksu_EyeDepth = KKSU_EyeDepthOf(i.worldPos); // 0.9.63: the ray-traced textures read by depth
                float4 visibility = KKSU_LightVisibility(screenUV);
                float3 color = float3(0.0, 0.0, 0.0);
                // what a thin leaf passes of the light behind it: a third of it, tinted by the leaf. 2026-11-11, the realistic
                // style: as a leaf measures - in the green about 0.8 of what it reflects, in the red and blue less (its
                // pigments absorb there on the way through: a leaf's transmittance against its reflectance at 550 nm about
                // 0.8, at 650 and 450 nm 0.4 and 0.2, PROSPECT, Jacquemoud and Baret 1990): the leaf's colour once more over
                // its brightest channel, x 0.8 - a lit leaf from behind a deeper, yellower green than from the front
                float3 leafThrough = albedo * 0.35;
                if (_KKSU_RoomRealistic > 0.5)
                    leafThrough = 0.8 * albedo * albedo / max(max(albedo.r, max(albedo.g, albedo.b)), 1e-3);
                int count = (int)_KKSU_LightParams.x;
                [loop]
                for (int k = 0; k < 8; k++)
                {
                    // 0.9.63: lights 4 - 7 come with the ray-traced indirect light (their own shadow rays), as in RoomStandard
                    // (the foliage added them a second time, unshadowed)
                    if (k >= count || (k >= 4 && _KKSU_Unified.x > 0.5))
                        break;
                    float3 toLight;
                    float3 c = KKSU_LightAt(k, i.worldPos, toLight);
                    if (k == 0 && _KKSU_LightParams.y > 0.5)
                        c *= _KKSU_LightParams.z;
                    if (k < 4)
                        c *= visibility[k];
                    float ndl = dot(n, toLight);
                    color += albedo * c * saturate(ndl);
                    #ifdef SPEEDTREE_ALPHATEST
                        // a thin leaf lit from behind glows through (leafThrough above)
                        color += leafThrough * c * saturate(-ndl);
                    #endif
                }
                // the bounce light (sky and bounces), the only indirect light, darkened by the ray-traced occlusion
                float occlusion = RoomOcclusion(screenUV);
                float turn, turnBack;
                float3 around = RoomIndirect(screenUV, n, turn, turnBack) * _KKSU_Unified.z * lerp(1.0, occlusion, saturate(_KKSU_RoomAO.x));
                float3 indirect = around * turn;
                color += albedo * indirect;
                #ifdef SPEEDTREE_ALPHATEST
                    color += leafThrough * around * turnBack; // as the lamps' light above
                #endif
                color *= KKSU_UnifiedExposure();
                if (_KKSU_RoomDebug.x > 0.5)
                {
                    // 0.9.63: 16 the directional indirect light's factor (grey 0.5 = 1), as the room
                    if (_KKSU_RoomDebug.x > 15.5 && _KKSU_RoomDebug.x < 16.5)
                        return float4((0.5 * turn).xxx / KKSU_CameraExposure(), 1.0);
                    float3 d = _KKSU_RoomDebug.x < 1.5 ? indirect : _KKSU_RoomDebug.x < 2.5 ? occlusion.xxx : visibility.xxx;
                    return float4(d / KKSU_CameraExposure(), 1.0);
                }
                // 0.9.22: no fog, as the room's other materials (RoomStandard): within the traced 100 m the air adds next to
                // nothing, and the game's fog colour laid on trees now lit by the rays (dark in their own shade) turned them
                // navy blue while the houses beside them stayed clear
                return float4(color, 1.0);
            }
            ENDCG
        }

        // the depth texture and Unity's shadow maps see the trees as SpeedTree's own pass does (wind, cut-out leaves)
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            CGPROGRAM
            #pragma vertex vertShadow
            #pragma fragment fragShadow
            #pragma target 3.0
            #pragma multi_compile_local __ GEOM_TYPE_BRANCH GEOM_TYPE_BRANCH_DETAIL GEOM_TYPE_FROND GEOM_TYPE_LEAF GEOM_TYPE_MESH
            #pragma multi_compile_vertex  LOD_FADE_PERCENTAGE LOD_FADE_CROSSFADE
            #pragma multi_compile_fragment __ LOD_FADE_CROSSFADE
            #pragma multi_compile_instancing
            #pragma instancing_options assumeuniformscaling maxcount:50
            #pragma multi_compile_shadowcaster

            struct v2fShadow
            {
                V2F_SHADOW_CASTER;
                #ifdef SPEEDTREE_ALPHATEST
                    float2 uv : TEXCOORD1;
                #endif
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2fShadow vertShadow(SpeedTreeVB v)
            {
                v2fShadow o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2fShadow, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                #ifdef SPEEDTREE_ALPHATEST
                    o.uv = v.texcoord.xy;
                #endif
                OffsetSpeedTreeVertex(v, unity_LODFade.x);
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }

            float4 fragShadow(v2fShadow i) : SV_Target
            {
                #ifdef SPEEDTREE_ALPHATEST
                    clip(tex2D(_MainTex, i.uv).a * _Color.a - _Cutoff);
                #endif
                UNITY_APPLY_DITHER_CROSSFADE(i.pos.xy);
                SHADOW_CASTER_FRAGMENT(i)
            }
            ENDCG
        }
    }
    Fallback Off
}
