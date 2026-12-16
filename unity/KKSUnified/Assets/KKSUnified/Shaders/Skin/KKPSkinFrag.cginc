#ifndef KKP_SKINFRAG_INC
#define KKP_SKINFRAG_INC
// Rotation with angle (in radians) and axis
float3x3 AngleAxis3x3(float angle, float3 axis)
{
    float c, s;
    sincos(angle, s, c);

    float t = 1 - c;
    float x = axis.x;
    float y = axis.y;
    float z = axis.z;

    return float3x3(
        t * x * x + c,      t * x * y - s * z,  t * x * z + s * y,
        t * x * y + s * z,  t * y * y + c,      t * y * z - s * x,
        t * x * z - s * y,  t * y * z + s * x,  t * z * z + c
    );
}
			float4 _LineMask_TexelSize;

			// stage 2: the card's drawn shadow for the unified light, its masks smoothed (3 x 3 bilinear taps two texels apart, weights
			// 1-2-1: a tent about five texels wide). The masks are compressed textures (4 x 4 blocks) and low in resolution: magnified
			// near to, the blocks of the body's muscle lines showed as a mosaic in the shade, where the drawn shadow darkens the light
			// around (the abdomen's mosaic only in the shade; 20261102_070029 debug view "drawn": square blocks of about 30 pixels;
			// four taps one texel apart still left them, abs_mosaic_after). The muscle lines span many texels and stay; the light under
			// the skin spreads such a shading anyway.
			// Each tap weighed also by how close its value is to the centre's (a bilateral tent, falling off over 0.15): the blocks'
			// small errors still average out, a large step is kept. Plain, the taps reached across UV seams into the padding or
			// another island and drew a dark line along every seam (the side of the torso from armpit to hip, skin_side_seam,
			// 20261102_140554: UV view a seam there, the albedo continuous, the drawn shadow a dark band)
			float KKSU_SmoothDrawnShadow(float2 detailUV, float2 lineUV)
			{
				float detailCentre = 1.0 - tex2D(_DetailMask, detailUV).y;
				float linesCentre = 1.0 - tex2D(_LineMask, lineUV).z * _DetailNormalMapScale;
				float detail = 0.0, lines = 0.0, detailWeight = 0.0, linesWeight = 0.0;
				[unroll]
				for (int k = 0; k < 9; k++)
				{
					float2 o = float2(k % 3 - 1, k / 3 - 1) * 2.0;
					float w = (o.x == 0.0 ? 2.0 : 1.0) * (o.y == 0.0 ? 2.0 : 1.0);
					float d = 1.0 - tex2D(_DetailMask, detailUV + o * _DetailMask_TexelSize.xy).y;
					float l = 1.0 - tex2D(_LineMask, lineUV + o * _LineMask_TexelSize.xy).z * _DetailNormalMapScale;
					float wd = w * exp(-(d - detailCentre) * (d - detailCentre) / 0.0225);
					float wl = w * exp(-(l - linesCentre) * (l - linesCentre) / 0.0225);
					detail += wd * d;
					lines += wl * l;
					detailWeight += wd;
					linesWeight += wl;
				}
				float drawn = min(detail / max(detailWeight, 1e-4), lines / max(linesWeight, 1e-4));
				float extend = _ShadowExtend * -1.20000005 + 1.0;
				return drawn * (1.0 - extend) + extend;
			}

			fixed4 frag (Varyings i, int frontFace : VFACE) : SV_Target
			{
				//Clips based on alpha texture
				AlphaClip(i.uv0, 1);


				//Used in various things so calculating them here
				float3 worldLightPos = normalize(_WorldSpaceLightPos0.xyz);
				float3 viewDir = normalize(_WorldSpaceCameraPos.xyz - i.posWS);

				//Diffuse and color maps KK uses for shading I assume
				float3 diffuse = GetDiffuse(i);
				float3 specularAdjustment; //Adjustments for specular from detailmap
				float3 shadingAdjustment; //Adjustments for shading
				MapValuesMain(diffuse, specularAdjustment, shadingAdjustment);





				//Normals from texture
				float3 normal = GetNormal(i);

				//return float4(normal, 1);
				// Cum
				float liquidFinalMask;
				float3 liquidNormal;
				GetCumVals(i.uv0, liquidFinalMask, liquidNormal);
				
				//Combines normals from cum then adjusts to WS from TS
				float3 finalCombinedNormal = lerp(normal, liquidNormal, liquidFinalMask);
				float3 kksuSkinNormal = NormalAdjust(i, normal); // stage 2: the skin's own, under the liquid (unified path below)
				normal = NormalAdjust(i, finalCombinedNormal);
				//Detailmask channels:
				//Red 	: Specular
				//Green : Drawn shadows
				//Blue 	:  Something with rim light
				//Alpha : Specular Intensity, Black = Nails White = body
				float2 detailMaskUV = i.uv0 * _DetailMask_ST.xy + _DetailMask_ST.zw;
				float4 detailMask = tex2D(_DetailMask, detailMaskUV);

				float specularMap = _UseDetailRAsSpecularMap ? detailMask.r : 1;
				_SpecularPower *= specularMap * KKSU_Or(_KKSU_Specular, 1.0);
				detailMask.xyz = 1 - detailMask.ywz;

				float2 lineMaskUV = i.uv0 * _LineMask_ST.xy + _LineMask_ST.zw;
				float4 lineMask = tex2D(_LineMask, lineMaskUV);
				lineMask.xz = -lineMask.zx * _DetailNormalMapScale + 1;


				float3x3 rotX = AngleAxis3x3(_KKPRimRotateX, float3(0, 1, 0));
				float3x3 rotY = AngleAxis3x3(_KKPRimRotateY, float3(1, 0, 0));
				float3 adjustedViewDir = frontFace == 1 ? viewDir : -viewDir;
				float3 rotView = mul(adjustedViewDir, mul(rotX, rotY));
				float fresnel = dot(normal, rotView);
				float bodyFres = fresnel;
				bodyFres = saturate(pow(1-bodyFres, _KKPRimSoft) * _KKPRimIntensity);
				_KKPRimColor.a *= (_UseKKPRim);
				float3 bodyFresCol = bodyFres * _KKPRimColor;

				diffuse = lerp(diffuse, bodyFresCol, _KKPRimColor.a * bodyFres * _KKPRimAsDiffuse);

				//Lighting begins here

				//Because of how Koikatsu lighting works, the ForwardAdd pass method isn't going to look right with Koikatsu's shading
				//It's are limited to 4 pointlights + 1 directional light because we're using Unity's vertex lights which is capped at 4 + the Forward Light pass
				KKVertexLight vertexLights[4];
			#ifdef VERTEXLIGHT_ON
				GetVertexLights(vertexLights, i.posWS);	
			#endif
				float4 vertexLighting = 0.0;
				float vertexLightRamp = 1.0;
			#ifdef VERTEXLIGHT_ON
				vertexLighting = GetVertexLighting(vertexLights, normal);
				float2 vertexLightRampUV = vertexLighting.a * _RampG_ST.xy + _RampG_ST.zw;
				vertexLightRamp = tex2D(_RampG, vertexLightRampUV).x;
				float3 rampLighting = GetRampLighting(vertexLights, normal, vertexLightRamp);
				vertexLighting.rgb = _UseRampForLights ? rampLighting : vertexLighting.rgb;
			#endif
				

				//Shadows used as a map for the darker shade
				float shadowExtend = _ShadowExtend * -1.20000005 + 1.0;
				float drawnShadows = min(detailMask.x, lineMask.x);
				float shadowAttenuation = GetShadowAttenuation(i, vertexLighting.a, normal, worldLightPos, viewDir);
				float oneMinusShadowExtend = 1 - shadowExtend;
				shadowExtend = drawnShadows * oneMinusShadowExtend + shadowExtend;
				shadowAttenuation *= shadowExtend;

				// KKS Unified style 1 (modern anime): one lighting model for skin, hair and clothes (KKSUnified.cginc)
				if (KKSU_UseStyle(1.0))
				{
					KKSUSurface s = KKSU_NewSurface();
					// stage 2: liquid on the skin (Koikatsu's liquid mask; SkinEffects' sweat drops) is a layer with a body over it - the
					// stock path below replaces the colour with about 0.85 white where it lies. Its colour: a scattering slab as thick as
					// the mask says over the skin (KKPNormals.cginc KKSU_LiquidLayerAlbedo; [Skin] Liquid as a layer off: 0.7 of a grey
					// white). Its surface - the liquid normal map's ripples, the bead's rise over the skin (KKSU_SkinLiquidSurface) - tilts
					// the highlight only (s.skinPore below): the skin under the clear layer is lit by its own facing. Lit with the liquid's
					// bumps, the skin's diffuse and scattered light drew dark crack-like lines along every drip's edge (skin_siru,
					// 20261102_130434)
					float kksuLiquidMm;
					float3 kksuLiquidSurface = KKSU_SkinLiquidSurface(normal, i.uv0, ddx(i.uv0), ddy(i.uv0), ddx(i.posWS.xyz), ddy(i.posWS.xyz), kksuLiquidMm);
					// stage 2 (2026-11-04, default 0.6): the card's skin colour is the colour it is drawn in, not a reflectance - a
					// pale card's is about (0.95, 0.75, 0.64) linear, where fair human skin reflects about 0.55 - 0.65 / 0.40 - 0.50 /
					// 0.30 - 0.40 (实测). Any white layer on so white a ground cannot show: semen at 2 /mm scattering stayed a faint
					// bluish veil (renders 20261104_*_optic_w20). [Skin] Skin reflectance scale takes the card's colour down to a real
					// reflectance, its hue kept (the eye adaptation keeps the picture's brightness); 0.6 the default, 1 the card's colour as before
					// the skin's regions and area here (stage 2; worked out before the colour since 2026-11-11: the lips' and mucosa's
					// hyperemia below needs which tissue this is, under any liquid laid over it)
					float4 kksuSkinRegion = KKSU_SkinRegions(i, detailMask.a, KKSU_SkinWet(i.uv0, liquidFinalMask)); // w: the liquid, sweat drops
					float4 kksuSkinArea = KKSU_SkinArea(i.uv0, _KKSU_IsFace > 0.5); // sebum, vellus, pores (SkinBodyMask.cs)
					float3 kksuSkinBase = diffuse * (_KKSU_SkinAlbedo.x > 0.0 ? _KKSU_SkinAlbedo.x : 1.0);
					// stage 2 (2026-11-11): the skin colour's gain per character (SkinColour.cs): the realistic style into real skin's gamut
					// (real skin data is the realistic shader's), anime-plus a look's saturation and hue (as drawn by default)
					// (per texel in CIELAB: each texel's lightness kept, the drawn contrasts - tan lines, areolae - keep their size)
					if (_KKSU_SkinGain.w > 0.5)
						kksuSkinBase = KKSU_SkinColourChange(kksuSkinBase); // per texel in CIELAB (KKSUSkin.cginc)
					// stage 2 (2026-11-11, docs/skin/黏膜.md 9): the lips and the genital mucosa as their blood is now (arousal's
					// hyperemia, TissueFlush.cs): the drawn colour taken as at rest, scaled by the change of its diffuse reflectance
					// 2026-11-12 (docs/skin/私处与乳房.md 2.4, 2.12, 2.16, 2.17): and the mucosa's own colour, the areolae only where the
					// nipple overlay draws them unlike the skin, the vulva's skin around by its distance from the vulva (KKPDiffuse.cginc)
					kksuSkinBase *= KKSU_IntimateColour(i, kksuSkinRegion, kksuSkinArea, _KKSU_IsFace > 0.5, kksuSkinBase);
					// 2026-11-12: the flush by region (the cheeks, the nose, the ears redder; KKSUSkin.cginc KKSU_SkinBloodColour)
					kksuSkinBase *= KKSU_SkinBloodColour(i.uv0, _KKSU_IsFace > 0.5);
					s.albedo = KKSU_LiquidLayerAlbedo(_KKSU_SkinLiquid.x > 0.5 ? kksuSkinBase : lerp(kksuSkinBase, float3(0.80, 0.80, 0.78), saturate(liquidFinalMask) * 0.7),
					                                  kksuLiquidMm); // the milky layer: the game's liquid (x), SkinEffects' semen
					// stage 2 (the liquid engine): the turbid film the liquid simulation left here, at its own thickness and optics
					// (KKPNormals.cginc KKSU_SkinFilmAlbedo; its mirror surface: KKSU_SkinWet)
					float2 kksuAtlasFilm = KKSU_SkinAtlasFilm(i.uv0); // micrometres: x clear, y turbid
					s.albedo = KKSU_SkinFilmAlbedo(s.albedo, i.uv0, kksuAtlasFilm.y);
					// stage 2: the nipple type's painted relief as real relief (KKPNormals.cginc KKSU_NippleRelief)
					float2 kksuNippleUV = KKSU_NippleUV(i);
					float kksuNippleCavity;
					s.normal = KKSU_NippleRelief(i, kksuSkinNormal, kksuNippleUV, ddx(kksuNippleUV), ddy(kksuNippleUV), ddx(i.posWS.xyz),
					                             ddy(i.posWS.xyz), _KKSU_IsFace > 0.5, kksuNippleCavity);
					s.normalSmooth = normalize(i.normalWS); // stage 2: the light around's normal-map detail (KKSU_SkinAroundDetail)
					s.viewDir = viewDir;
					s.lightDir = worldLightPos;
					s.ambientLight = _CustomAmbient.rgb; s.worldPos = i.posWS.xyz; s.lightColor = _LightColor0.rgb * 0.600000024 + _CustomAmbient.rgb; // Koikatsu's own light scale: its colours are made for it
				#ifdef SHADOWS_SCREEN
					// 0.6.0: where Unity samples the screen-space shadow mask, also where the ray-traced occlusion is read
					s.screenUV = i.shadowCoordinate.xy / i.shadowCoordinate.ww;
					s.screenUVValid = 1;
					s.castShadow = tex2D(_ShadowMapTexture, s.screenUV).x;
				#endif
					s.drawnShadow = KKSU_SmoothDrawnShadow(detailMaskUV, lineMaskUV);
					s.specMask = saturate((1 - detailMask.y) * _SpecularPower * 4.0);
					s.rimMask = detailMask.x;
					float3 kksuFaceMask = tex2D(_NormalMask, i.uv0 * _NormalMask_ST.xy + _NormalMask_ST.zw).rgb;
					s.faceMaskG = kksuFaceMask.g * _KKSU_IsFace;
					s.faceMaskB = kksuFaceMask.b * _KKSU_IsFace;
					// Koikatsu's drawn lines, as the stock path below draws them
					float kksuLineB = lineMask.z * 0.5 + 0.5;
					float kksuLine = 1 - (_linewidthG);
					kksuLine = exp2(log2(kksuLine * 0.800000012 + 0.200000003) * lineMask.y);
					kksuLine = _linetexon * (min(kksuLine, kksuLineB) - 1) + 1.0;
					s.lines = kksuLine;
					s.screenPixel = i.posCS.xy;
					s.skinRegion = kksuSkinRegion; // stage 2 (w: the liquid, sweat drops)
					s.skinArea = kksuSkinArea; // stage 2: the skin region (sebum, vellus, pores; SkinBodyMask.cs)
					s.skinPore = KKSU_SkinPoreOffset(i.uv0, i.tanWS.xyz, i.bitanWS, _KKSU_IsFace > 0.5, s.skinArea, s.skinRegion, s.skinCavity); // stage 2: pores (off unless set)
					s.skinPore += kksuLiquidSurface - kksuSkinNormal; // stage 2: the liquid's surface, for the highlight only (above)
					// 2026-11-03: under a liquid thicker than the nipple's and areola's relief (its folds a tenth of a millimetre, the
					// nipple's creases more) the liquid's surface is its own, not the relief's: the relief out of the highlight's normal,
					// all of it under 0.3 mm of liquid (the semen on the areola glittered along its folds; renders 20261103_231051). The
					// skin seen through the liquid keeps it (s.normal, the diffuse)
					float kksuFilmMm = max(kksuLiquidMm, (kksuAtlasFilm.x + kksuAtlasFilm.y) * 0.001);
					s.skinPore += (kksuSkinNormal - s.normal) * saturate(kksuFilmMm / 0.3);
					s.skinCavity *= kksuNippleCavity; // stage 2: the nipple relief's painted creases
					// stage 2 (2026-11-11, docs/skin/黏膜.md 7): the lip lines (KKSUSkin.cginc KKSU_LipLines) in the tissue's highlight and
					// the light around, gone under a liquid deeper than they are (some tens of micrometres); the water film's own levelled
					// surface for its lobe (KKPNormals.cginc KKSU_FilmNormal: the normal maps at about a millimetre)
					float kksuLipCavity;
					float3 kksuLipTilt = KKSU_LipLines(i.uv0, i.tanWS.xyz, i.bitanWS, _KKSU_IsFace > 0.5 ? kksuSkinRegion.y : 0.0, kksuLipCavity);
					float kksuLipsDry = 1.0 - saturate(kksuFilmMm / 0.04);
					s.skinPore += kksuLipTilt * kksuLipsDry;
					s.skinCavity *= lerp(1.0, kksuLipCavity, kksuLipsDry);
					// 2026-11-12 (docs/skin/私处与乳房.md 2.9): the vulva's cleft skin's rugae, in the highlight and the light around, gone
					// under a liquid deeper than they are, as the lip lines
					float kksuRugaeCavity;
					float3 kksuRugae = KKSU_CleftRugae(i.uv0, KKSU_SkinCleft(kksuSkinArea, _KKSU_IsFace > 0.5), i.tanWS.xyz, i.bitanWS, kksuRugaeCavity);
					s.skinPore += kksuRugae * kksuLipsDry;
					s.skinCavity *= lerp(1.0, kksuRugaeCavity, kksuLipsDry);
					// 2026-11-12 (docs/skin/私处与乳房.md 2.18): the mucosa's folds and papillae, in the tissue's normal and the mucus film's
					// (the film follows them, below), levelled under the game's liquid deeper than they are; finer than the pixel, a
					// spread of the film's normals (KKSUSkin.cginc KKSU_SkinFilm)
					float kksuMucosaSpread;
					float3 kksuMucosaTilt = KKSU_MucosaRelief(i.uv0, _KKSU_IsFace > 0.5 ? 0.0 : saturate(kksuSkinArea.x - 1.0), i.tanWS.xyz, i.bitanWS,
					                                          kksuMucosaSpread);
					float kksuMucosaDry = 1.0 - saturate(kksuFilmMm / 0.1);
					s.skinPore += kksuMucosaTilt * kksuMucosaDry;
					s.skinFilmSpread = kksuMucosaSpread * kksuMucosaDry;
					// stage 2 (2026-11-12): the sweat's beads (KKPNormals.cginc KKSU_SweatBeads): their share, and their round surface
					// in the film's normal where they are resolved
					// the realistic style has none (the realistic line's skin, 2026-11-12): 823a03c
					// took them out of its film's smoothness, they still knocked its broad lobe out (KKSU_SkinWetFilm) and tilted its
					// film's normal - one sparkle a bead
					float3 kksuBeadTilt = float3(0.0, 0.0, 1.0);
					if (!KKSU_REALISTIC_CHARA)
						s.skinBead = KKSU_SweatBeads(i.uv0, _KKSU_IsFace > 0.5, kksuSkinArea.x, kksuBeadTilt);
					float3 kksuFilmTS = KKSU_FilmNormal(i);
					kksuFilmTS = lerp(kksuFilmTS, BlendNormals(kksuFilmTS, kksuBeadTilt), saturate(s.skinBead.x) * s.skinBead.y);
					s.skinFilmNormal = NormalAdjust(i, normalize(kksuFilmTS));
					s.skinFilmNormal = normalize(s.skinFilmNormal + kksuMucosaTilt * kksuMucosaDry); // 2.18: the film over the mucosa's folds
					// stage 2 (2026-11-11): an applied oil's uneven film; 2026-12-15 a layer with a thickness (KKPNormals.cginc
					// KKSU_AppliedOilMicrometres): what it fills of the relief, its own surface, the skin's colour under it
					float kksuOilUm = KKSU_AppliedOilMicrometres(i.uv0);
					s.skinOil = KKSU_FilmCover(kksuOilUm, KKSU_SKIN_RELIEF_UM);
					// only where oil lies: without any the skin is what it was to the bit (photoreal and realistic v1 are kept looks);
					// the derivatives outside the branch (uniform control flow)
					float3 kksuOilBent = KKSU_BumpByScreen(s.skinFilmNormal, ddx(kksuOilUm) * 1e-6, ddy(kksuOilUm) * 1e-6, ddx(i.posWS.xyz), ddy(i.posWS.xyz));
					if (kksuOilUm > 0.0)
					{
						s.skinFilmNormal = kksuOilBent;
						s.albedo = KKSU_SkinUnderOil(s.albedo, s.skinOil);
					}
					// stage 2 (2026-11-11, anime-plus): the card's drawn shade colour on the light around ([Skin] Drawn shade colour)
					s.skinShadeTint = KKSU_SkinShadeTint(shadingAdjustment, _ShadowColor);
					s.skinVein = KKSU_SkinVeinAt(i.uv0, _KKSU_IsFace > 0.5); // stage 2: the veins under the skin (off unless set)
					s.skinGloss = float4(_SpecularPower, _SpecularPowerNail, _nip_specular, 1.0); // stage 2: the card's gloss sliders (KKSU_SkinSmoothness)
					// 2026-11-11, the realistic style: the skin's oily film as droplets (KKSUSkin.cginc KKSU_SkinDroplets) - taken out
					// 2026-11-13 (a live test: in the realistic and photoreal styles the whole body looked covered in goose
					// bumps from afar, flat beads of water near). Those droplets were drawn a millimetre apart and up to 0.7 mm across,
					// with a glitter of their counts at the pixel's scale; sebum is a film of 1 - 2 um, its droplets micrometres: always
					// far finer than a pixel. What a pixel shows of them is their mean - the film's broad lobe of the domes' normals,
					// which KKSU_SkinFilm already gives without them (s.skinDrop.w 0: no dome, no glitter)
					float3 kksuColor = KKSU_ShadeAnime(s);
					float4 kksuEmission = GetEmission(i.uv0);
					kksuColor = kksuColor * (1 - kksuEmission.a) + (kksuEmission.a * kksuEmission.rgb);
					// stage 2: skin debug view 6, the texture coordinates (to draw region masks in them): red u, green v, blue on
					// the face; black lines every 0.1, white every 0.5
					if (_KKSU_SkinSSS.z > 5.5 && _KKSU_SkinSSS.z < 6.5)
					{
						float2 uvd = frac(i.uv0.xy);
						float2 cell = abs(frac(uvd * 10.0 + 0.5) - 0.5) / max(fwidth(uvd * 10.0), 1e-5);
						float2 half5 = abs(frac(uvd * 2.0 + 0.5) - 0.5) / max(fwidth(uvd * 2.0), 1e-5);
						float3 uvColor = float3(uvd, _KKSU_IsFace > 0.5 ? 1.0 : 0.0);
						uvColor *= saturate(min(cell.x, cell.y) - 0.5);
						uvColor = lerp(float3(1.0, 1.0, 1.0), uvColor, saturate(min(half5.x, half5.y) - 1.0));
						return float4(uvColor / KKSU_CameraExposure(), 1);
					}
					// 皮肤调试视图 7：部位（每个部位一种颜色，手掌脚底白色）；8：部位参数（红 皮脂，绿 绒毛，蓝 毛孔概率 x2）
					if (_KKSU_SkinSSS.z > 6.5 && _KKSU_SkinSSS.z < 7.5)
					{
						bool regionFace = _KKSU_IsFace > 0.5;
						bool have = regionFace ? _KKSU_SkinRegionOn.y > 0.5 : _KKSU_SkinRegionOn.x > 0.5;
						float3 regionColor = float3(0.3, 0.0, 0.3);
						if (have && regionFace) regionColor = KKSU_RegionLoad(_KKSU_SkinRegionColorsFace, i.uv0).rgb;
						else if (have) regionColor = KKSU_RegionLoad(_KKSU_SkinRegionColorsBody, i.uv0).rgb;
						return float4(regionColor / KKSU_CameraExposure(), 1);
					}
					if (_KKSU_SkinSSS.z > 7.5 && _KKSU_SkinSSS.z < 8.5)
					{
						float4 a = KKSU_SkinArea(i.uv0, _KKSU_IsFace > 0.5);
						return float4(float3(saturate(0.5 + 0.5 * a.x), saturate(a.y * 0.5), saturate(a.z * 2.0)) / KKSU_CameraExposure(), 1);
					}
					// 皮肤调试视图 9：静脉图（亮度 = 强度 x 部位可见度；浅的偏红、深的偏蓝；没有静脉图时紫色）
					if (_KKSU_SkinSSS.z > 8.5 && _KKSU_SkinSSS.z < 9.5)
					{
						float3 veinColor = float3(0.3, 0.0, 0.3);
						bool veinFace = _KKSU_IsFace > 0.5;
						if (veinFace ? _KKSU_SkinRegionOn.w > 0.5 : _KKSU_SkinRegionOn.z > 0.5)
						{
							float2 vein = KKSU_SkinVeinAt(i.uv0, veinFace);
							veinColor = 0.08 + saturate(vein.x) * lerp(float3(1.0, 0.35, 0.25), float3(0.25, 0.45, 1.0), saturate(vein.y / 3.0));
						}
						return float4(veinColor / KKSU_CameraExposure(), 1);
					}
					// 皮肤调试视图 15：液体（只画液体模拟留在皮肤上的：乳白的品红，清亮的青，干后的残留橙，渗进去的蓝；亮度随厚度）
					if (_KKSU_SkinSSS.z > 14.5 && _KKSU_SkinSSS.z < 15.5)
						return float4(KKSU_SkinLiquidHighlight(i.uv0, kksuColor * KKSU_CameraExposure()) / KKSU_CameraExposure(), 1);
					return float4(kksuColor, 1);
				}

				//FIGURE OUT BETTER SPECULAR MESH
				//Specular values
				float3 drawnSpecularColor;
				float drawnSpecular = GetDrawnSpecular(i, detailMask, shadowAttenuation, viewDir, drawnSpecularColor);
				float3 specularFromDetail = drawnSpecular * specularAdjustment.xyz + 1;
				specularFromDetail = diffuse.rgb * specularFromDetail.xyz + drawnSpecularColor;
				
				float3 specularColorMesh;
				float specularMesh = GetMeshSpecular(vertexLights, normal, viewDir, worldLightPos, specularColorMesh);
				float3 specularDiffuse = saturate((1 - _notusetexspecular) * specularFromDetail.xyz) + (_notusetexspecular * (specularColorMesh + diffuse));	
			
				//Shading
				float3 diffuseShaded = shadingAdjustment * 0.899999976 - 0.5;
				diffuseShaded = -diffuseShaded * 2 + 1;
				
				float4 ambientShadow = 1 - _ambientshadowG.wxyz;
				float3 ambientShadowIntensity = -ambientShadow.x * ambientShadow.yzw + 1;
				float ambientShadowAdjust = _ambientshadowG.w * 0.5 + 0.5;
				float ambientShadowAdjustDoubled = ambientShadowAdjust + ambientShadowAdjust;
				bool ambientShadowAdjustShow = 0.5 < ambientShadowAdjust;
				ambientShadow.rgb = ambientShadowAdjustDoubled * _ambientshadowG.rgb;
				float3 finalAmbientShadow = ambientShadowAdjustShow ? ambientShadowIntensity : ambientShadow.rgb;
				finalAmbientShadow = saturate(finalAmbientShadow);
				float3 invertFinalAmbientShadow = 1 - finalAmbientShadow;
				
				bool3 compTest = 0.555555582 < shadingAdjustment;
				shadingAdjustment *= finalAmbientShadow;
				shadingAdjustment *= 1.79999995;
				diffuseShaded = -diffuseShaded * invertFinalAmbientShadow + 1;
				{
					float3 hlslcc_movcTemp = shadingAdjustment;
					hlslcc_movcTemp.x = (compTest.x) ? diffuseShaded.x : shadingAdjustment.x;
					hlslcc_movcTemp.y = (compTest.y) ? diffuseShaded.y : shadingAdjustment.y;
					hlslcc_movcTemp.z = (compTest.z) ? diffuseShaded.z : shadingAdjustment.z;
					float3 shadowCol = lerp(1, _ShadowColor.rgb, 1 - saturate(_ShadowColor.a));
					shadingAdjustment = saturate(hlslcc_movcTemp * shadowCol);
				}
				float3 finalDiffuse = specularDiffuse * shadingAdjustment;
				specularDiffuse = -specularDiffuse * shadingAdjustment + specularDiffuse;
				specularDiffuse = specularDiffuse * shadowAttenuation + finalDiffuse;
				finalDiffuse = liquidFinalMask * float3(0.350000024, 0.45294112, 0.607352912) + float3(0.5, 0.397058904, 0.242647097);
				
				float3 cumCol = (GetLambert(worldLightPos, normal) + vertexLighting.a + 0.5) * float3(0.149999976, 0.199999988, 0.300000012) + float3(.850000024, 0.800000012, 0.699999988);
				float3 bodyShine = finalDiffuse * cumCol + specularMesh;

				//Rimlight
				

				fresnel = max(fresnel, 0.0);
				fresnel = log2(1 - fresnel);
				float rimLight = _rimpower * 9 + 1;
				rimLight *= exp2(fresnel) * 5 - 2;
				float2 detailMaskAdjusted = detailMask.xz * float2(0.5, 2.5) + float2(0.5, -1.5);
				rimLight = saturate(min(rimLight, detailMaskAdjusted.y));
				rimLight *= detailMask.x * (1-_UseKKPRim);

				bodyShine = rimLight * _rimV * KKSU_Or(_KKSU_Rim, 1.0) + bodyShine;
				bodyShine = bodyShine - specularDiffuse;
				specularDiffuse = liquidFinalMask * bodyShine + specularDiffuse;
				//Final lighting colors
				bodyShine = (_LightColor0.rgb + vertexLighting.rgb * vertexLightRamp) * float3(0.600000024, 0.600000024, 0.600000024) + _CustomAmbient.rgb;
				float3 ambientCol = max(bodyShine, _ambientshadowG.xyz);
				specularDiffuse *= ambientCol;
				float3 diffuseAdjusted = diffuse * shadingAdjustment;


				//Final combine with drawn lines
				float3 coolVal = -diffuseAdjusted * detailMaskAdjusted.x + 1;
				diffuseAdjusted = detailMaskAdjusted.x * diffuseAdjusted;
				float lineColAlpha = _LineColorG.a - 0.5;
				lineColAlpha = -lineColAlpha * 2.0 + 1.0;
				float3 someValue = -lineColAlpha * coolVal + 1;
				lineColAlpha = _LineColorG.a * 2;
				diffuseAdjusted *= lineColAlpha;
				diffuseAdjusted = 0.5 < _LineColorG.a ? someValue : diffuseAdjusted;
				diffuseAdjusted = saturate(diffuseAdjusted) * bodyShine;
				
				float3 invertShadingAdjustment = 1 - shadingAdjustment;
				shadingAdjustment = shadowExtend * invertShadingAdjustment + shadingAdjustment;
				specularDiffuse = specularDiffuse * shadingAdjustment - diffuseAdjusted;

				float lineMaskB = lineMask.z * 0.5 + 0.5;
				float lineWidth = 1 - (_linewidthG);
				lineWidth = lineWidth * 0.800000012 + 0.200000003;
				lineWidth = log2(lineWidth) * lineMask.y;
				lineWidth = exp2(lineWidth);
				lineWidth = min(lineWidth, lineMaskB) - 1;
				lineWidth = _linetexon * lineWidth + 1.0;


				float3 finalCol = (lineWidth * specularDiffuse + diffuseAdjusted);


				finalCol = lerp(finalCol, bodyFresCol, _KKPRimColor.a * bodyFres * (1 - _KKPRimAsDiffuse));

				//Overlay Emission over everything
				float4 emission = GetEmission(i.uv0);
				finalCol = finalCol * (1 - emission.a) + (emission.a*emission.rgb);

				return float4(finalCol, 1);
			}


#endif