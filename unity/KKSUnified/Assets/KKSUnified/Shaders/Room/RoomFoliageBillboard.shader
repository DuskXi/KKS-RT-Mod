// KKS Unified, 0.9.77: SpeedTree's far LOD, the billboards (Nature/SpeedTree Billboard: a BillboardRenderer drawing its
// BillboardAsset's material), under unified ray-traced lighting as RoomFoliage lights the trees' meshes. Unity's own vertex
// code (SpeedTreeBillboardCommon.cginc: the slice that faces the camera, wind, the atlas uv, hue variation) and the same
// properties and keywords, so the bridge switches the asset's material to it and back. Before: the billboards kept Unity's
// lighting at the maps' own intensities, out of the bridge's units and exposure: the stone-wall path's cane glowed green at
// night (387 billboards there), and by day the far trees did not match the near ones.
Shader "KKSUnified/RoomFoliageBillboard"
{
    Properties
    {
        _Color ("Main Color", Color) = (1, 1, 1, 1)
        _HueVariation ("Hue Variation", Color) = (1.0, 0.5, 0.0, 0.1)
        _MainTex ("Base (RGB) Trans (A)", 2D) = "white" {}
        _BumpMap ("Normal Map", 2D) = "bump" {}
        _Cutoff ("Alpha Cutoff", Range(0, 1)) = 0.5
        [MaterialEnum(None,0,Fastest,1)] _WindQuality ("Wind Quality", Range(0, 1)) = 0
    }

    SubShader
    {
        Tags { "Queue" = "AlphaTest" "IgnoreProjector" = "True" "RenderType" = "TransparentCutout" "DisableBatching" = "LODFading" }
        LOD 400

        CGINCLUDE
        #define ENABLE_WIND
        #include "SpeedTreeBillboardCommon.cginc"
        #include "../KKSUMipBias.cginc" // 2026-11-13: tex2D with the super resolution mip bias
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
            #pragma multi_compile_local __ EFFECT_BUMP
            #pragma multi_compile_local __ EFFECT_HUE_VARIATION
            #pragma multi_compile __ LOD_FADE_CROSSFADE
            #pragma multi_compile __ BILLBOARD_FACE_CAMERA_POS
            #include "../KKSULights.cginc"

            float4 _KKSU_RoomGI;
            float4 _KKSU_RoomAO;
            float4 _KKSU_RTIndirectSize;
            float4 _KKSU_RTAOSize;
            Texture2D _KKSU_RTIndirect;
            Texture2D _KKSU_RTAO;

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 uvHue : TEXCOORD0;      // xy the atlas, z how much of the hue variation
                float3 worldPos : TEXCOORD1;
                float3 worldNormal : TEXCOORD2;
                float4 worldTangent : TEXCOORD3;
                float4 screenPos : TEXCOORD4;
                fixed4 color : COLOR;
            };

            v2f vert(SpeedTreeBillboardData v)
            {
                v2f o;
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                Input data;
                SpeedTreeBillboardVert(v, data);
                o.uvHue.xy = data.mainTexUV;
                #ifdef EFFECT_HUE_VARIATION
                    o.uvHue.z = data.HueVariationAmount;
                #endif
                o.color = data.color;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                o.worldTangent = float4(UnityObjectToWorldDir(v.tangent.xyz), v.tangent.w * unity_WorldTransformParams.w);
                o.screenPos = ComputeScreenPos(o.pos);
                return o;
            }

            // as RoomFoliage: the bounce light from the four nearest half-size texels, by depth, for the card's normal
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
                float4 w = KKSU_HalfSizeWeights(uv, _KKSU_RTAOSize.xy, b);
                float a00 = _KKSU_RTAO.Load(int3(clamp(b, int2(0, 0), last), 0)).r;
                float a10 = _KKSU_RTAO.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0)).r;
                float a01 = _KKSU_RTAO.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0)).r;
                float a11 = _KKSU_RTAO.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0)).r;
                return saturate(dot(w, float4(a00, a10, a01, a11)));
            }

            float4 frag(v2f i) : SV_Target
            {
                UNITY_APPLY_DITHER_CROSSFADE(i.pos.xy);
                half4 diffuseColor = tex2D(_MainTex, i.uvHue.xy);
                clip(diffuseColor.a * _Color.a - _Cutoff);
                #ifdef EFFECT_HUE_VARIATION
                    half3 shifted = lerp(diffuseColor.rgb, _HueVariation.rgb, i.uvHue.z);
                    half maxBase = max(diffuseColor.r, max(diffuseColor.g, diffuseColor.b));
                    half newMaxBase = max(shifted.r, max(shifted.g, shifted.b));
                    maxBase = maxBase / max(newMaxBase, 1e-4) * 0.5 + 0.5;
                    diffuseColor.rgb = saturate(shifted * maxBase);
                #endif
                float3 albedo = KKSU_BaseTint(diffuseColor.rgb * i.color.rgb);

                // the slice's normal (it faces the camera), bent by the impostor's baked normals
                float3 n = normalize(i.worldNormal);
                #ifdef EFFECT_BUMP
                    if (dot(i.worldTangent.xyz, i.worldTangent.xyz) > 1e-8)
                    {
                        float3 t = normalize(i.worldTangent.xyz);
                        float3 bt = cross(n, t) * (i.worldTangent.w < 0.0 ? -1.0 : 1.0);
                        float3 tn = UnpackNormal(tex2D(_BumpMap, i.uvHue.xy));
                        n = normalize(t * tn.x + bt * tn.y + n * tn.z);
                    }
                #endif

                float2 screenUV = i.screenPos.xy / max(i.screenPos.w, 1e-5);
                kksu_EyeDepth = KKSU_EyeDepthOf(i.worldPos);
                float4 visibility = KKSU_LightVisibility(screenUV);
                float3 color = float3(0.0, 0.0, 0.0);
                int count = (int)_KKSU_LightParams.x;
                [loop]
                for (int k = 0; k < 8; k++)
                {
                    // lights 4 - 7 come with the ray-traced indirect light, as in RoomFoliage
                    if (k >= count || (k >= 4 && _KKSU_Unified.x > 0.5))
                        break;
                    float3 toLight;
                    float3 c = KKSU_LightAt(k, i.worldPos, toLight);
                    if (k == 0 && _KKSU_LightParams.y > 0.5)
                        c *= _KKSU_LightParams.z;
                    if (k < 4)
                        c *= visibility[k];
                    float ndl = dot(n, toLight);
                    // a far tree's foliage: lit in front, a third of a light from behind through its leaves
                    color += albedo * c * (saturate(ndl) + saturate(-ndl) * 0.35);
                }
                float occlusion = RoomOcclusion(screenUV);
                float turn, turnBack;
                float3 around = RoomIndirect(screenUV, n, turn, turnBack) * _KKSU_Unified.z * lerp(1.0, occlusion, saturate(_KKSU_RoomAO.x));
                float3 indirect = around * (turn + 0.35 * turnBack);
                color += albedo * indirect;
                color *= KKSU_UnifiedExposure();
                if (_KKSU_RoomDebug.x > 0.5)
                {
                    if (_KKSU_RoomDebug.x > 15.5 && _KKSU_RoomDebug.x < 16.5)
                        return float4((0.5 * turn).xxx / KKSU_CameraExposure(), 1.0);
                    if (_KKSU_RoomDebug.x > 13.5 && _KKSU_RoomDebug.x < 14.5)
                        return float4(albedo / KKSU_CameraExposure(), 1.0);
                    float3 d = _KKSU_RoomDebug.x < 1.5 ? indirect : _KKSU_RoomDebug.x < 2.5 ? occlusion.xxx : visibility.xxx;
                    return float4(d / KKSU_CameraExposure(), 1.0);
                }
                return float4(color, 1.0);
            }
            ENDCG
        }

        // the depth texture (the rays' primary hits and the depth-weighted sampling) and Unity's shadow maps see the
        // billboards as Unity's own pass does
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            CGPROGRAM
            #pragma vertex vertShadow
            #pragma fragment fragShadow
            #pragma target 3.0
            #pragma multi_compile __ LOD_FADE_CROSSFADE
            #pragma multi_compile __ BILLBOARD_FACE_CAMERA_POS
            #pragma multi_compile_shadowcaster

            struct v2fShadow
            {
                V2F_SHADOW_CASTER;
                float2 uv : TEXCOORD1;
            };

            v2fShadow vertShadow(SpeedTreeBillboardData v)
            {
                v2fShadow o;
                UNITY_INITIALIZE_OUTPUT(v2fShadow, o);
                Input data;
                SpeedTreeBillboardVert(v, data);
                o.uv = data.mainTexUV;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }

            float4 fragShadow(v2fShadow i) : SV_Target
            {
                clip(tex2D(_MainTex, i.uv).a * _Color.a - _Cutoff);
                UNITY_APPLY_DITHER_CROSSFADE(i.pos.xy);
                SHADOW_CASTER_FRAGMENT(i)
            }
            ENDCG
        }
    }
    Fallback Off
}
