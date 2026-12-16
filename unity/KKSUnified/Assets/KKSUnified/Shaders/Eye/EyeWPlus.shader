Shader "KKSUnified/EyeWPlus"
{
	Properties
	{
		[Gamma]_Color ("Color", Vector) = (0.5,0.5,0.5,1)
		_MainTex ("MainTex", 2D) = "white" {}
		[Gamma]_shadowcolor ("shadowcolor", Vector) = (0.6298235,0.6403289,0.747,1)
		[HideInInspector] _Cutoff ("Alpha cutoff", Range(0, 1)) = 0.5
		[Gamma]_CustomAmbient("Custom Ambient", Color) = (0.666666666, 0.666666666, 0.666666666, 1)
		[MaterialToggle] _UseRampForLights ("Use Ramp For Light", Float) = 1
	}
	SubShader
	{
		LOD 600
		Tags {"IgnoreProjector" = "true"
			  "Queue" = "Transparent-1" 
			  "RenderType" = "Transparent" }
		//Main Pass
		Pass
		{
			Name "Forward"
			LOD 600
			Tags { 	"IgnoreProjector" = "true"
					"LightMode" = "ForwardBase" 
					"Queue" = "Transparent-1" 
			  		"RenderType" = "Transparent"
					"ShadowSupport" = "true" }

			ZWrite Off
			Stencil {
				Ref 2
				Comp Always
				Pass Replace
				Fail Keep
				ZFail Keep
			}


			CGPROGRAM
			#pragma vertex vert
			#pragma fragment frag
			#pragma multi_compile _ VERTEXLIGHT_ON
			
			#define KKP_EXPENSIVE_RAMP
			
			//Unity Includes
			#include "UnityCG.cginc"
			#include "../KKSUMipBias.cginc" // 2026-11-13: tex2D with the super resolution mip bias
			#include "AutoLight.cginc"
			#include "Lighting.cginc"


			#include "KKPEyeInput.cginc"
			#include "../KKSUnified.cginc"
			#include "..//KKPVertexLights.cginc"

			Varyings vert (VertexData v)
			{
				Varyings o;
				o.posWS = mul(unity_ObjectToWorld, v.vertex);
				o.posCS = mul(UNITY_MATRIX_VP, o.posWS);
				o.normalWS = UnityObjectToWorldNormal(v.normal);
				o.uv0 = v.uv0;
				return o;
			}


			fixed4 frag (Varyings i) : SV_Target
			{

				float4 mainTex = tex2D(_MainTex, i.uv0 * _MainTex_ST.xy + _MainTex_ST.zw);
				float alpha = mainTex.a - 0.5;

				//Because of the stencil the shader needs to alpha cilp otherwise the whole mesh shows over the hair
				float clipVal = alpha < 0.0f;
				if(clipVal * int(0xffffffffu) != 0)
					discard;
				alpha = mainTex.a;

				float4 ambientShadow = 1 - _ambientshadowG.wxyz;
				float3 ambientShadowIntensity = -ambientShadow.x * ambientShadow.yzw + 1;
				float ambientShadowAdjust = _ambientshadowG.w * 0.5 + 0.5;
				float ambientShadowAdjustDoubled = ambientShadowAdjust + ambientShadowAdjust;
				bool ambientShadowAdjustShow = 0.5 < ambientShadowAdjust;
				ambientShadow.rgb = ambientShadowAdjustDoubled * _ambientshadowG.rgb;
				float3 finalAmbientShadow = ambientShadowAdjustShow ? ambientShadowIntensity : ambientShadow.rgb;
				finalAmbientShadow = saturate(finalAmbientShadow);
				float3 invertFinalAmbientShadow = 1 - finalAmbientShadow;

				finalAmbientShadow *= _shadowcolor.xyz;
				finalAmbientShadow = finalAmbientShadow + finalAmbientShadow;

				//This gives a /slightly/ different color than just a one minus for whatever reason
				//The KK shader does this so it's staying in
				float3 shadowColor = _shadowcolor.xyz - 0.5;
				shadowColor = -shadowColor * 2 + 1;
				invertFinalAmbientShadow = -shadowColor * invertFinalAmbientShadow + 1;
				bool3 shadowCheck = 0.5 < _shadowcolor;
				{
					float3 hlslcc_movcTemp = finalAmbientShadow;
					hlslcc_movcTemp.x = (shadowCheck.x) ? invertFinalAmbientShadow.x : finalAmbientShadow.x;
					hlslcc_movcTemp.y = (shadowCheck.y) ? invertFinalAmbientShadow.y : finalAmbientShadow.y;
					hlslcc_movcTemp.z = (shadowCheck.z) ? invertFinalAmbientShadow.z : finalAmbientShadow.z;
					finalAmbientShadow = hlslcc_movcTemp;
				}
				finalAmbientShadow = saturate(finalAmbientShadow);

				float3 diffuse = mainTex.rgb * _Color.rgb;

				// KKS Unified style 1 (modern anime), 0.6.5: the eye white takes the face's light as the iris does (EyePlus):
				// where the head faces against the light, through the skin row's terminator, as dark as the skin's shadow side.
				// Unlit, it stayed white against a face in shadow and the eyes seemed to glow. Only eye whites come here
				// (UnifiedShading: the cf_Ohitomi_L / _R renderers); this pass is alpha-tested and opaque, wrong for the
				// translucent eye shadow and lines, which stay on the game's shader.
				if (KKSU_UseStyle(1.0))
				{
					float3 kksuViewDir = normalize(_WorldSpaceCameraPos.xyz - i.posWS.xyz);
					// 0.9.50: characters shaded as the room: the white takes the face's light under the wet surface (KKSUnified)
					if (_KKSU_Unified.x > 0.5 && _KKSU_PhysicalChara > 0.5)
					{
						float3 kksuWetN = normalize(i.normalWS);
						if (dot(kksuWetN, kksuViewDir) < 0.0)
							kksuWetN = -kksuWetN;
						return float4(KKSU_ShadeEyePhysical(diffuse, i.posWS.xyz, kksuViewDir, kksuWetN), 1);
					}
					float3 kksuToward = _KKSU_HeadForward.w > 0.5 ? normalize(_KKSU_HeadForward.xyz) : kksuViewDir;
					float4 kksuSkin = _KKSU_ClassA[KKSU_CLASS_SKIN];
					// 0.9.1: under unified lighting the characters' key light of the scene, with its ray-traced visibility
					float3 kksuSceneKey, kksuSceneDir;
					bool kksuScene = KKSU_SceneKey(i.posWS.xyz, kksuSceneKey, kksuSceneDir) > 0.5;
					float kksuHalf = dot(kksuToward, kksuScene ? kksuSceneDir : normalize(_WorldSpaceLightPos0.xyz)) * 0.5 + 0.5;
					float kksuLit = smoothstep(kksuSkin.x - kksuSkin.y - 0.15, kksuSkin.x + kksuSkin.y + 0.15, kksuHalf);
					float kksuShade = lerp(saturate(kksuSkin.z), 1.0, kksuLit);
					float3 kksuLightCol = _LightColor0.rgb * 0.600000024 + KKSU_AmbientFor(KKSU_ScreenUVOf(i.posWS.xyz), 1.0, _CustomAmbient.rgb);
					float3 kksuWhite = diffuse * kksuLightCol * kksuShade;
					if (kksuScene)
						kksuWhite = diffuse * (kksuSceneKey * kksuLit + KKSU_AmbientFor(KKSU_ScreenUVOf(i.posWS.xyz), 1.0, _CustomAmbient.rgb));
					kksuWhite *= (_KKSU_Tone.x > 0.0 ? _KKSU_Tone.x : 1.0) * KKSU_UnifiedExposure();
					return float4(KKSU_Highlights(kksuWhite), 1);
				}

				float3 shadedDiffuse = diffuse * finalAmbientShadow;
				float3 finalCol = mainTex.rgb * _Color.rgb - shadedDiffuse;



				KKVertexLight vertexLights[4];
				#ifdef VERTEXLIGHT_ON
					GetVertexLights(vertexLights, i.posWS);	
				#endif
					float4 vertexLighting = 0.0;
					float vertexLightRamp = 1.0;
				#ifdef VERTEXLIGHT_ON
					vertexLighting = GetVertexLighting(vertexLights, i.normalWS);
					float2 vertexLightRampUV = vertexLighting.a * _RampG_ST.xy + _RampG_ST.zw;
					vertexLightRamp = tex2D(_RampG, vertexLightRampUV).x;
					float3 rampLighting = GetRampLighting(vertexLights, i.normalWS, vertexLightRamp);
					vertexLighting.rgb = _UseRampForLights ? rampLighting : vertexLighting.rgb;
				#endif

				float lambert =	dot(_WorldSpaceLightPos0.xyz, i.normalWS.xyz) + vertexLighting.a;;
				float ramp = tex2D(_RampG, lambert * _RampG_ST.xy + _RampG_ST.zw);
				finalCol = ramp * finalCol + shadedDiffuse;

				float3 lightCol = (_LightColor0.xyz + vertexLighting.rgb * vertexLightRamp) * float3(0.600000024, 0.600000024, 0.600000024) + _CustomAmbient;
				lightCol = max(lightCol, _ambientshadowG.xyz);
				finalCol *= lightCol;
				
				return float4(finalCol, 1);
			}

			
			ENDCG
		}
		//ShadowCaster
		Pass
		{
			Name "ShadowCaster"
			LOD 600
			Tags { "IgnoerProjector" = "true" "LightMode" = "ShadowCaster" "Queue" = "Transparent--1" "RenderType" = "Transparent" "ShadowSupport" = "true" }
			Offset 1, 1
			Cull Back

			CGPROGRAM
			#pragma vertex vert
			#pragma fragment frag
			#pragma multi_compile_shadowcaster

			#include "UnityCG.cginc"
			#include "../KKSUMipBias.cginc" // 2026-11-13: tex2D with the super resolution mip bias

			sampler2D _MainTex;
			float4 _MainTex_ST;

            struct v2f { 
				float2 uv0 : TEXCOORD1;
                V2F_SHADOW_CASTER;
            };

            v2f vert(appdata_base v)
            {
                v2f o;
				o.uv0 = v.texcoord;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {

				float4 mainTex = tex2D(_MainTex, i.uv0 * _MainTex_ST.xy + _MainTex_ST.zw);
				float alphaVal = mainTex.a;
				float clipVal = (alphaVal.x - 0.5) < 0.0f;
				if(clipVal * int(0xffffffffu) != 0)
					discard;

                SHADOW_CASTER_FRAGMENT(i)
            }

			
			ENDCG
		}


		
	}
	Fallback "Diffuse"
}
