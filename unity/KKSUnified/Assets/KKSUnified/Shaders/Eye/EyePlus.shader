Shader "KKSUnified/EyePlus"
{
	Properties
	{
		_MainTex ("MainTex", 2D) = "white" {}
		[Gamma]_overcolor1 ("overcolor1", Vector) = (1,1,1,1)
		_overtex1 ("overtex1", 2D) = "black" {}
		[Gamma]_overcolor2 ("overcolor2", Vector) = (1,1,1,1)
		_overtex2 ("overtex2", 2D) = "black" {}
		[MaterialToggle] _isHighLight ("isHighLight", Float) = 0
		_expression ("expression", 2D) = "black" {}
		_exppower ("exppower", Range(0, 1)) = 1
		_ExpressionSize ("Expression Size", Range(0, 1)) = 0.35
		_ExpressionDepth ("Expression Depth", Range(0, 2)) = 1
		[Gamma]_shadowcolor ("shadowcolor", Vector) = (0.6298235,0.6403289,0.747,1)
		_rotation ("rotation", Range(0, 1)) = 0
		[HideInInspector] _Cutoff ("Alpha cutoff", Range(0, 1)) = 0.5
		_EmissionMask ("Emission Mask", 2D) = "black" {}
		[Gamma]_EmissionColor("Emission Color", Color) = (1, 1, 1, 1)
		_EmissionIntensity("Emission Intensity", Float) = 1
		[Gamma]_CustomAmbient("Custom Ambient", Color) = (0.666666666, 0.666666666, 0.666666666, 1)
		[MaterialToggle] _UseRampForLights ("Use Ramp For Light", Float) = 1
		// 0.10.64: 1 on an eye white the card drew with this (iris) shader (set by the plugin on cf_Ohitomi_L / _R)
		[HideInInspector] _KKSU_Sclera ("Eye white", Float) = 0
		// 2026-12-14: a card's Az/StandardEye iris keeps these two of its own (the names are that shader's; other eyes: 1 and white)
		_HighlightLevel ("Highlight level (Az/StandardEye)", Float) = 1
		[Gamma]_BaseColor ("Base colour (Az/StandardEye)", Color) = (1,1,1,1)
	}
	SubShader
	{
		LOD 600
		Tags {"IgnoreProjector" = "true"
			  "Queue" = "Transparent" 
			  "RenderType" = "Transparent" }
		//Main Pass
		Pass
		{
			Name "Forward"
			LOD 600
			Tags { 	"IgnoreProjector" = "true"
					"LightMode" = "ForwardBase" 
					"Queue" = "Transparent" 
			  		"RenderType" = "Transparent"
					"ShadowSupport" = "true" }

			Blend SrcAlpha OneMinusSrcAlpha, SrcAlpha OneMinusSrcAlpha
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
			#include "../KKPVertexLights.cginc"
			#include "../KKPEmission.cginc"

			float _KKSU_Sclera; // 0.10.64
			float _KKSU_DebugOldEyeEmission; // 2026-11-13: [Debug] Eye emission the old way (1: the fork's older coordinates and blend)


			Varyings vert (VertexData v)
			{
				Varyings o;
				o.posWS = mul(unity_ObjectToWorld, v.vertex);
				o.posCS = mul(UNITY_MATRIX_VP, o.posWS);
				o.normalWS = UnityObjectToWorldNormal(v.normal);
				o.tanWS = float4(UnityObjectToWorldDir(v.tangent.xyz), v.tangent.w);
				float3 biTan = cross(o.tanWS, o.normalWS);
				o.bitanWS = normalize(biTan);
				o.uv0 = v.uv0;
				o.uv1 = v.uv1;
				o.uv2 = v.uv2;
				return o;
			}


			fixed4 frag (Varyings i) : SV_Target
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
				// realistic (2026-11-10, KKSUnified.cginc _KKSU_Realistic): the iris seen through the cornea. The view ray bent where
				// it enters the cornea's dome (IOR 1.376, the dome as the catchlight below takes it) and carried down to the iris,
				// _KKSU_IrisDepth under the surface in the iris texture's coordinates: the iris shifts against the eye's outline as
				// the eye is seen from the side (parallax refraction, as in Jimenez et al. 2012's eyes). Only the iris moves: the
				// expression overlay and the drawn highlights lie on the surface. The frame from screen derivatives, taken out of
				// the branch
				float2 kksuIrisUV = i.uv0;
				{
					float3 rV = normalize(_WorldSpaceCameraPos - i.posWS.xyz);
					float3 rN = normalize(i.normalWS);
					rN = dot(rN, rV) < 0.0 ? -rN : rN;
					float3 rDp1 = ddx(i.posWS.xyz), rDp2 = ddy(i.posWS.xyz);
					float2 rDuv1 = ddx(i.uv0), rDuv2 = ddy(i.uv0);
					float3 rP2 = cross(rDp2, rN), rP1 = cross(rN, rDp1);
					float3 rT = rP2 * rDuv1.x + rP1 * rDuv2.x;
					float3 rB = rP2 * rDuv1.y + rP1 * rDuv2.y;
					if (_KKSU_Realistic > 0.5 && _KKSU_Unified.x > 0.5 && _KKSU_PhysicalChara > 0.5 && _KKSU_IrisDepth > 0.0)
					{
						float rScale = rsqrt(max(max(dot(rT, rT), dot(rB, rB)), 1e-12));
						float2 rD = (i.uv0 - 0.5) * 2.0;
						float3 rDome = normalize(rN + (rT * rD.x + rB * rD.y) * rScale * 0.7);
						float3 rRay = refract(-rV, rDome, 1.0 / 1.376);
						float rDown = max(dot(rRay, -rN), 0.2);
						float3 rTu = rT * rsqrt(max(dot(rT, rT), 1e-12));
						float3 rBu = rB * rsqrt(max(dot(rB, rB), 1e-12));
						kksuIrisUV += float2(dot(rRay, rTu), dot(rRay, rBu)) * (_KKSU_IrisDepth / rDown);
					}
				}
				float2 uv = kksuIrisUV - 0.5;
				float angle = _rotation * 6.28318548;
				float rotCos = cos(angle);
				float rotSin = sin(angle);
				float3 rotation = float3(-rotSin, rotCos, rotSin);
				float2 dotRot = float2(dot(uv, rotation.yz), dot(uv, rotation.xy));
				uv = dotRot + 0.5;
				uv = uv * _MainTex_ST.xy + _MainTex_ST.zw;
				float4 iris = tex2D(_MainTex, uv);
				float3 viewDir = normalize(_WorldSpaceCameraPos - i.posWS);
				float2 expressionUV = float2(dot(i.tanWS, viewDir),
									   dot(i.bitanWS, viewDir));
				//Gives some depth
				float2 kksuDepthShift = expressionUV * -0.059999998 * _ExpressionDepth; // 2026-11-13: kept for the emission
				expressionUV = expressionUV * -0.059999998 * _ExpressionDepth + i.uv0;
				expressionUV = expressionUV * _MainTex_ST.xy + _MainTex_ST.zw; //Makes expression follow eye
				expressionUV -= 0.5;
				expressionUV /= max(0.1, _ExpressionSize);
				expressionUV += 0.5;
				float4 expression = tex2D(_expression, expressionUV + float2(0, 0.1));
				expression.rgb =  expression.rgb - iris.rgb;
				expression.a *= _exppower;
				float3 diffuse = expression.a * expression.rgb + iris.rgb;
				// 2026-12-14: Az/StandardEye's tint over its iris (Shu: 0.90 / 0.95 / 0.90). The anime styles only: the realistic
				// style and photoreal (frozen) keep the iris as they had it
				if (!KKSU_REALISTIC_CHARA)
					diffuse *= _BaseColor.rgb;
				// 2026-11-13: the emission mask as the game's Vanilla Plus (xukmi/EyePlus 1.5.3, read from its compiled shader) draws
				// it: on the iris's own coordinates (turned with it, the expression's depth shift, _MainTex_ST, then _EmissionMask_ST),
				// added to the colour where the iris is (mask alpha x colour alpha x iris alpha). This fork's older code put it on the
				// expression's coordinates (shrunk by _ExpressionSize) and laid it over the colour: 庄方宜's pink iris (a pink glow
				// over a green iris) came out green, the pink in her pupil only
				float4 kksuEmission = GetEmission((dotRot + 0.5 + kksuDepthShift) * _MainTex_ST.xy + _MainTex_ST.zw);
				kksuEmission.a *= iris.a;
				// the debug switch: the older coordinates, laid over the colour (kksuOver 1) instead of added (0)
				float kksuOver = _KKSU_DebugOldEyeEmission > 0.5 ? 1.0 : 0.0;
				if (kksuOver > 0.5)
					kksuEmission = GetEmission(expressionUV);


				float4 overTex1 = tex2D(_overtex1, i.uv1 * _overtex1_ST + _overtex1_ST.zw);
				overTex1 = overTex1.a * _overcolor1.rgba;
				float4 overTex2 = tex2D(_overtex2, i.uv2 * _overtex2_ST + _overtex2_ST.zw);
				overTex2 = overTex2.a * _overcolor2.rgba;
				float4 overTex = max(overTex1, overTex2);
				float3 blendOverTex = overTex.rgb - diffuse;
				overTex.a *= _isHighLight;
				// realistic: the drawn highlights are the cornea's reflections drawn in; the cornea's own (KKSU_ShadeEyePhysical) stay
				if (_KKSU_Realistic > 0.5 && _KKSU_Unified.x > 0.5 && _KKSU_PhysicalChara > 0.5)
					overTex.a = 0.0;
				diffuse = overTex.a * blendOverTex + diffuse;
				float alpha = max(max(overTex.a, expression.a), iris.a);

				// KKS Unified style 1 (modern anime), 0.6.2: the iris takes the face's light, so it darkens and brightens with
				// the face instead of staying the same everywhere (the game's own eye shader is unlit: the eyes looked pasted
				// on; a PBR eye glowed). Where the head faces against the light, through the skin row's terminator, softer,
				// and never as dark as the skin's shadow side; the scene light's colour; the card's highlights and the
				// expression overlay stay at full brightness.
				if (KKSU_UseStyle(1.0))
				{
					// 0.9.1: under unified lighting the characters' key light of the scene, with its ray-traced visibility
					float3 kksuSceneKey, kksuSceneDir;
					bool kksuScene = KKSU_SceneKey(i.posWS.xyz, kksuSceneKey, kksuSceneDir) > 0.5;
					float3 kksuLightDir = kksuScene ? kksuSceneDir : normalize(_WorldSpaceLightPos0.xyz);
					float3 kksuToward = _KKSU_HeadForward.w > 0.5 ? normalize(_KKSU_HeadForward.xyz) : viewDir;
					float4 kksuSkin = _KKSU_ClassA[KKSU_CLASS_SKIN];
					float kksuHalf = dot(kksuToward, kksuLightDir) * 0.5 + 0.5;
					float kksuLit = smoothstep(kksuSkin.x - kksuSkin.y - 0.15, kksuSkin.x + kksuSkin.y + 0.15, kksuHalf);
					// 0.6.4: as dark as the skin's shadow side (0.6.2 kept the eyes 40 % brighter there and the drawn highlights
					// at full brightness whatever the light: in shadow and in a dark room the eyes glowed)
					float kksuShade = lerp(saturate(kksuSkin.z), 1.0, kksuLit);
					float3 kksuLightCol = _LightColor0.rgb * 0.600000024 + KKSU_AmbientFor(KKSU_ScreenUVOf(i.posWS.xyz), 1.0, _CustomAmbient.rgb);
					float kksuBright = saturate(expression.a + overTex.a);
					// the drawn highlights and the expression a little brighter than the iris, still following the light
					float3 kksuEye = diffuse * kksuLightCol * lerp(kksuShade, lerp(kksuShade, 1.0, 0.35), kksuBright);
					if (kksuScene)
					{
						// 0.9.1: only light that is there: the key light where it reaches, the scattered light
						float3 kksuIndirect = KKSU_AmbientFor(KKSU_ScreenUVOf(i.posWS.xyz), 1.0, _CustomAmbient.rgb);
						kksuLightCol = kksuSceneKey + kksuIndirect;
						kksuEye = diffuse * (kksuSceneKey * lerp(kksuLit, lerp(kksuLit, 1.0, 0.35), kksuBright) + kksuIndirect);
					}
					// 0.6.3: a catchlight that follows the key light: the iris as a slightly domed cap (its uv centre the top of
					// the dome, the tangent frame from screen derivatives, so meshes without tangents work), a small sharp
					// reflection of the light on it. With the light in front it sits near the pupil; it moves as the light or
					// the camera moves and goes out when the face turns away from the light.
					float3 kksuN = normalize(i.normalWS);
					if (dot(kksuN, viewDir) < 0.0)
						kksuN = -kksuN;
					float3 kksuDp1 = ddx(i.posWS.xyz), kksuDp2 = ddy(i.posWS.xyz);
					float2 kksuDuv1 = ddx(i.uv0), kksuDuv2 = ddy(i.uv0);
					float3 kksuP2 = cross(kksuDp2, kksuN), kksuP1 = cross(kksuN, kksuDp1);
					float3 kksuT = kksuP2 * kksuDuv1.x + kksuP1 * kksuDuv2.x;
					float3 kksuB = kksuP2 * kksuDuv1.y + kksuP1 * kksuDuv2.y;
					float kksuScale = rsqrt(max(max(dot(kksuT, kksuT), dot(kksuB, kksuB)), 1e-12));
					float2 kksuD = (i.uv0 - 0.5) * 2.0;
					float3 kksuDome = normalize(kksuN + (kksuT * kksuD.x + kksuB * kksuD.y) * kksuScale * 0.7);
					// 0.9.50: characters shaded as the room: the eye takes the face's light and the cornea reflects (KKSUnified)
					if (_KKSU_Unified.x > 0.5 && _KKSU_PhysicalChara > 0.5)
					{
						float4 kksuGlow = kksuEmission; // 2026-11-13: Vanilla Plus 1.5.3's coordinates, added (above)
						// 2026-12-12: cards use the emission to colour the iris (庄方宜's pink over a green one), not to make light. Added
						// after the light it kept its full brightness on the screen whatever fell on the face: in the shade the eyes
						// shone. It is the drawn colour's part now, lit with it ([Skin] Eyes lit as the face off: a glow as before)
						if (_KKSU_EyesAsFace > 0.0 && kksuOver < 0.5)
						{
							// 2026-12-13: an eye white's too: 庄方宜's near-white emission lies over the blue-grey shadow drawn on her white (the
							// game shows it plain white); left out, the drawn shadow came through as a hard-edged grey wedge. Lit with the
							// rest it cannot shine in the dark, which is what it was left out for (0.10.64, below)
							// An iris's sum above 1 is scaled down whole, not cut per channel: her pale iris plus the pink (1.24, 0.86, 0.91) cut
							// to 1 was white, and beige in the street's warm light (the game's shading darkens the base first and its pink holds)
							float3 kksuDrawn = diffuse + kksuGlow.a * kksuGlow.rgb;
							float kksuPeak = max(1.0, max(kksuDrawn.r, max(kksuDrawn.g, kksuDrawn.b)));
							diffuse = _KKSU_Sclera > 0.5 ? saturate(kksuDrawn) : kksuDrawn / kksuPeak;
							kksuGlow.a = 0.0;
						}
						// 2026-12-14 (Shu's eyes unlike Vulpisfoglia's from light to light): her iris is Az/StandardEye in the
						// original, drawn with its highlight level at 4 - the drawn catchlights four times a lit white, which is what
						// they are (a reflection of the light, far brighter than what scatters). Taken over here they were a white
						// paint at most. The level's excess added as drawn colour, so lit with the rest: nothing shines in the dark
						// (the anime styles only: the realistic style and photoreal, frozen, as they were)
						float3 kksuCatch = KKSU_REALISTIC_CHARA ? float3(0.0, 0.0, 0.0) : max(_HighlightLevel - 1.0, 0.0) * overTex.a * overTex.rgb;
						float3 kksuPhys = KKSU_ShadeEyePhysical(diffuse + kksuCatch, i.posWS.xyz, viewDir, kksuDome);
						// 0.10.64: no glow on an eye white. Cards drawing the white with this shader set a near-white emission
						// over all of it (0.94: kept white whatever Koikatsu's light); under the scene's light that was a fixed
						// brightness, and at night, the exposure raised thousands of times, the whites shone against a dark face.
						// A sclera gives back light, it makes none (an iris's glow, a robot's eyes, stays)
						kksuGlow.a *= saturate(1.0 - _KKSU_Sclera);
						return float4(kksuPhys * (1.0 - kksuGlow.a * kksuOver) + kksuGlow.a * kksuGlow.rgb, alpha);
					}
					float kksuGlint = pow(saturate(dot(kksuDome, normalize(kksuLightDir + viewDir))), 350.0);
					kksuGlint = smoothstep(0.2, 0.6, kksuGlint) * iris.a * kksuLit * _KKSU_EyeGlint;
					kksuEye += kksuGlint * (kksuScene ? kksuSceneKey : max(kksuLightCol, 0.8));
					kksuEye *= (_KKSU_Tone.x > 0.0 ? _KKSU_Tone.x : 1.0) * KKSU_UnifiedExposure();
					kksuEye = KKSU_Highlights(kksuEye);
					kksuEye = kksuEye * (1.0 - kksuEmission.a * kksuOver) + kksuEmission.a * kksuEmission.rgb; // 2026-11-13: added, as Vanilla Plus 1.5.3 (above)
					return float4(kksuEye, alpha);
				}

				float3 shadedDiffuse = diffuse * finalAmbientShadow;
				finalAmbientShadow = -diffuse * finalAmbientShadow + diffuse;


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
				float lambert = max(dot(_WorldSpaceLightPos0.xyz, i.normalWS.xyz), 0.0) + vertexLighting.a;
				lambert = saturate(expression.a + overTex.a + lambert);
				finalAmbientShadow = lambert * finalAmbientShadow + shadedDiffuse;

				float3 lightCol = (_LightColor0.xyz + vertexLighting.rgb * vertexLightRamp) * float3(0.600000024, 0.600000024, 0.600000024) + _CustomAmbient;
				lightCol = max(lightCol, _ambientshadowG.xyz);
				float3 finalCol = saturate(finalAmbientShadow * lightCol);

				finalCol = finalCol * (1.0 - kksuEmission.a * kksuOver) + kksuEmission.a * kksuEmission.rgb; // 2026-11-13: as Vanilla Plus 1.5.3 (above)

				return float4(finalCol, alpha);
			}

			
			ENDCG
		}

		
	}
	Fallback "Diffuse"
}
