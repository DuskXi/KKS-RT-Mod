Shader "KKSUnified/FaceOverlayPlus"
{
	// 0.10.35: the face's overlays the game draws with its eye-white shader (eyelines, eyebrows, the eyeline's shadow:
	// Koikano/main_eyew, Shader Forge/toon_eyew_lod0, xukmi/EyeWPlus on the face's child renderers). On the card's shader
	// they kept the game's own light, and the camera's exposure on top turned them white at night (the eyes looked
	// out of place against the light and at night). Here they take the light the face takes at that point (KKSU_ShadeOverlayPhysical),
	// blended by their texture's alpha (EyeWPlus is alpha-tested and opaque: the lines' soft edges went hard), with the
	// eye white's stencil (the eyebrows still show through the front hair).
	Properties
	{
		// white by default: the item shaders mapped here (V+ MainAlphaPlus) have no _Color, their lines' colour is the texture's
		[Gamma]_Color ("Color", Vector) = (1,1,1,1)
		_MainTex ("MainTex", 2D) = "white" {}
		[Gamma]_shadowcolor ("shadowcolor", Vector) = (0.6298235,0.6403289,0.747,1)
		[HideInInspector] _Cutoff ("Alpha cutoff", Range(0, 1)) = 0.5
		// 2026-12-12: a layer on the face mesh drawn by Koikatsu's eye white shader (UnifiedShading.cs
		// SwitchFaceMeshLayer) - its drawn shade as the original's, lit as the face (see frag)
		[HideInInspector] _KKSU_ToonAlbedo ("Toon albedo", Float) = 0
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
			Blend SrcAlpha OneMinusSrcAlpha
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

			float _Cutoff;
			float _KKSU_ToonAlbedo;

			// Koikatsu's eye white lighting (Shader Forge/toon_eyew_lod0, Koikano/main_eyew; as xukmi's EyeWPlus has it) up to its
			// light: the drawn colour where the ramp lights it, its drawn shade colour (from _shadowcolor and the game's ambient
			// shadow) where it does not. The game then multiplies by its light (lightCol below)
			// lightDir: the light the ramp is taken against (the original: _WorldSpaceLightPos0, its character light); shadowColour:
			// the material's _shadowcolor (a face layer's capped at a half: below)
			float3 KKSU_EyeWToonShade(float3 diffuse, float3 normalWS, float3 lightDir, float3 shadowColour)
			{
				float4 ambientShadow = 1 - _ambientshadowG.wxyz;
				float3 ambientShadowIntensity = -ambientShadow.x * ambientShadow.yzw + 1;
				float ambientShadowAdjust = _ambientshadowG.w * 0.5 + 0.5;
				float ambientShadowAdjustDoubled = ambientShadowAdjust + ambientShadowAdjust;
				bool ambientShadowAdjustShow = 0.5 < ambientShadowAdjust;
				ambientShadow.rgb = ambientShadowAdjustDoubled * _ambientshadowG.rgb;
				float3 finalAmbientShadow = ambientShadowAdjustShow ? ambientShadowIntensity : ambientShadow.rgb;
				finalAmbientShadow = saturate(finalAmbientShadow);
				float3 invertFinalAmbientShadow = 1 - finalAmbientShadow;
				finalAmbientShadow *= shadowColour;
				finalAmbientShadow = finalAmbientShadow + finalAmbientShadow;
				float3 shadowColor = shadowColour - 0.5;
				shadowColor = -shadowColor * 2 + 1;
				invertFinalAmbientShadow = -shadowColor * invertFinalAmbientShadow + 1;
				bool3 shadowCheck = 0.5 < shadowColour;
				finalAmbientShadow.x = shadowCheck.x ? invertFinalAmbientShadow.x : finalAmbientShadow.x;
				finalAmbientShadow.y = shadowCheck.y ? invertFinalAmbientShadow.y : finalAmbientShadow.y;
				finalAmbientShadow.z = shadowCheck.z ? invertFinalAmbientShadow.z : finalAmbientShadow.z;
				finalAmbientShadow = saturate(finalAmbientShadow);
				float3 shadedDiffuse = diffuse * finalAmbientShadow;
				float lambert = dot(lightDir, normalWS);
				float ramp = tex2D(_RampG, lambert * _RampG_ST.xy + _RampG_ST.zw);
				return ramp * (diffuse - shadedDiffuse) + shadedDiffuse;
			}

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
				float alpha = saturate(mainTex.a);
				// 2026-12-12 (the skin line's marks / fb runs): a layer on the face mesh drawn by the eye white's
				// shader (Angelina's liner, brows and the lower lid's marks: a white texture, their colour from the shading - the
				// drawn shade colour where the game's ramp leaves them unlit). Lit as the face with the texture's colour they came
				// out grey-cyan (11-14, the (a) triple); left on the game's shader they took its own light, not the rays' - in the
				// sun's ray-traced shadow over the face, raised by the eye's exposure, the marks went pale. Here: cut as the original
				// cuts (_Cutoff, solid), the colour of its drawn shade (KKSU_EyeWToonShade at the ramp's darkest), then lit by the
				// light the face takes at this point (KKSU_ShadeOverlayPhysical: each light with its ray-traced visibility)
				bool kksuToon = _KKSU_ToonAlbedo > 0.5;
				if (kksuToon)
				{
					if (alpha < _Cutoff)
						discard;
					alpha = 1.0;
				}
				// the stencil marks where the line is (the front hair lets it through there): only the empty texels left out,
				// the soft edges kept and blended
				if (alpha < 0.05)
					discard;
				float3 diffuse = mainTex.rgb * _Color.rgb;

				if (KKSU_UseStyle(1.0))
				{
					// characters shaded as the room: the face's light at this point, nothing glossy on top
					if (_KKSU_Unified.x > 0.5 && _KKSU_PhysicalChara > 0.5)
					{
						// the toon colour is its drawn shade (the ramp at its darkest): in the original such a layer reads in its
						// drawn shade in every light (Angelina's liner and marks dark navy by day, at night, in the sunlit street).
						// Its ramp taken against our lights lit it white - against the scene's key by day in the H room (c1), against
						// the camera's side everywhere (c2): the layer faces the eye
						// Its shade colour capped at a half, as the Leftovers cap a face layer's eye white shader (Leftovers.cs
						// CapShadowColour, fe5629e): above it the eye white's shade brightens towards lavender - an eye white's, not a
						// line's (c4: uncapped, the liner in the H room came out a mid grey, the original's dark navy)
						if (kksuToon)
							diffuse = KKSU_EyeWToonShade(diffuse, i.normalWS.xyz, -normalize(i.normalWS.xyz), min(_shadowcolor.xyz, 0.5));
						return float4(KKSU_ShadeOverlayPhysical(diffuse, i.posWS.xyz), alpha);
					}
					// otherwise as the eye white takes the face's light (EyeWPlus, style 1)
					float3 kksuViewDir = normalize(_WorldSpaceCameraPos.xyz - i.posWS.xyz);
					float3 kksuToward = _KKSU_HeadForward.w > 0.5 ? normalize(_KKSU_HeadForward.xyz) : kksuViewDir;
					float4 kksuSkin = _KKSU_ClassA[KKSU_CLASS_SKIN];
					float3 kksuSceneKey, kksuSceneDir;
					bool kksuScene = KKSU_SceneKey(i.posWS.xyz, kksuSceneKey, kksuSceneDir) > 0.5;
					float kksuHalf = dot(kksuToward, kksuScene ? kksuSceneDir : normalize(_WorldSpaceLightPos0.xyz)) * 0.5 + 0.5;
					float kksuLit = smoothstep(kksuSkin.x - kksuSkin.y - 0.15, kksuSkin.x + kksuSkin.y + 0.15, kksuHalf);
					float kksuShade = lerp(saturate(kksuSkin.z), 1.0, kksuLit);
					float3 kksuLightCol = _LightColor0.rgb * 0.600000024 + KKSU_AmbientFor(KKSU_ScreenUVOf(i.posWS.xyz), 1.0, _CustomAmbient.rgb);
					float3 kksuLine = diffuse * kksuLightCol * kksuShade;
					if (kksuScene)
						kksuLine = diffuse * (kksuSceneKey * kksuLit + KKSU_AmbientFor(KKSU_ScreenUVOf(i.posWS.xyz), 1.0, _CustomAmbient.rgb));
					kksuLine *= (_KKSU_Tone.x > 0.0 ? _KKSU_Tone.x : 1.0) * KKSU_UnifiedExposure();
					return float4(KKSU_Highlights(kksuLine), alpha);
				}

				// the game's own look (unified shading off for this material's style): its eye-white lighting
				float3 finalCol = KKSU_EyeWToonShade(diffuse, i.normalWS.xyz, _WorldSpaceLightPos0.xyz, _shadowcolor.xyz);
				float3 lightCol = _LightColor0.xyz * float3(0.600000024, 0.600000024, 0.600000024) + _CustomAmbient;
				lightCol = max(lightCol, _ambientshadowG.xyz);
				finalCol *= lightCol;
				return float4(finalCol, alpha);
			}


			ENDCG
		}
	}
	// no shadow caster: a line drawn on the face casts no shadow (Diffuse's would have cast its whole quad)
	Fallback Off
}
