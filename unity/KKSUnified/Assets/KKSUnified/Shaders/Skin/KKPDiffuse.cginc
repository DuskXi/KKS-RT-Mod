#ifndef KKP_DIFFUSE_INC
#define KKP_DIFFUSE_INC

//Some color adjustment for shading
void MapValuesMain(float3 col, out float3 a, out float3 b){
	float3 u_xlat0 = col;
	bool u_xlatb0;
	float4 u_xlat1;
	float4 u_xlat2;
	float u_xlat11;
	float u_xlat30;
	bool u_xlatb30;

	u_xlatb30 = u_xlat0.y>=u_xlat0.z;
	u_xlat30 = u_xlatb30 ? 1.0 : float(0.0);
	u_xlat1.xy = u_xlat0.zy;
	u_xlat2.xy = u_xlat0.yz + (-u_xlat1.xy);	
	u_xlat1.z = float(-1.0);
	u_xlat1.w = float(0.666666687);
	u_xlat2.z = float(1.0);
	u_xlat2.w = float(-1.0);
	u_xlat1 = float4(u_xlat30, u_xlat30, u_xlat30, u_xlat30) * u_xlat2.xywz + u_xlat1.xywz;
	u_xlatb30 = u_xlat0.x>=u_xlat1.x;
	u_xlat30 = u_xlatb30 ? 1.0 : float(0.0);
	u_xlat2.z = u_xlat1.w;
	u_xlat1.w = u_xlat0.x;
	u_xlat2.xyw = u_xlat1.wyx;
	u_xlat2 = (-u_xlat1) + u_xlat2;
	u_xlat1 = float4(u_xlat30, u_xlat30, u_xlat30, u_xlat30) * u_xlat2 + u_xlat1;
	u_xlat30 = min(u_xlat1.y, u_xlat1.w);
	u_xlat30 = (-u_xlat30) + u_xlat1.x;
	u_xlat2.x = u_xlat30 * 6.0 + 1.00000001e-10;
	u_xlat11 = (-u_xlat1.y) + u_xlat1.w;
	u_xlat11 = u_xlat11 / u_xlat2.x;
	u_xlat11 = u_xlat11 + u_xlat1.z;
	u_xlat1.x = u_xlat1.x + 1.00000001e-10;
	u_xlat30 = u_xlat30 / u_xlat1.x;
	u_xlat30 = u_xlat30 * 0.660000026;
	u_xlat1.xzw = abs(float3(u_xlat11, u_xlat11, u_xlat11)) + float3(-0.0799999982, -0.413333356, 0.25333333);
	u_xlat2.xyz = abs(float3(u_xlat11, u_xlat11, u_xlat11)) + float3(0.0, -0.333333343, 0.333333343);
	u_xlat2.xyz = frac(u_xlat2.xyz);
	u_xlat2.xyz = (-u_xlat2.xyz) * float3(2.0, 2.0, 2.0) + float3(1.0, 1.0, 1.0);
	u_xlat2.xyz = abs(u_xlat2.xyz) * float3(3.0, 3.0, 3.0) + float3(-1.0, -1.0, -1.0);
	u_xlat2.xyz = clamp(u_xlat2.xyz, 0.0, 1.0);
	u_xlat2.xyz = u_xlat2.xyz + float3(-1.0, -1.0, -1.0);
	u_xlat2.xyz = float3(u_xlat30, u_xlat30, u_xlat30) * u_xlat2.xyz + float3(1.0, 1.0, 1.0);
	u_xlat1.xyz = frac(u_xlat1.xzw);
	u_xlat1.xyz = (-u_xlat1.xyz) * float3(2.0, 2.0, 2.0) + float3(1.0, 1.0, 1.0);
	u_xlat1.xyz = abs(u_xlat1.xyz) * float3(3.0, 3.0, 3.0) + float3(-1.0, -1.0, -1.0);
	u_xlat1.xyz = clamp(u_xlat1.xyz, 0.0, 1.0);
	u_xlat1.xyz = u_xlat1.xyz + float3(-1.0, -1.0, -1.0);
	u_xlat1.xyz = u_xlat1.xyz * float3(0.400000006, 0.400000006, 0.400000006) + float3(1.0, 1.0, 1.0);
	u_xlat1.xyz = u_xlat1.xyz * float3(0.970000029, 0.970000029, 0.970000029) + float3(-1.0, -1.0, -1.0);
	a = u_xlat1.xyz;
	b = u_xlat2.xyz;
}

void MapValuesOutline(float3 col, out float3 a){
	float3 u_xlat0 = col;
	bool u_xlatb18;
	float4 u_xlat1;
	float4 u_xlat2;
	float u_xlat18;
	float u_xlat7;
	u_xlatb18 = u_xlat0.y>=u_xlat0.z;
	u_xlat18 = u_xlatb18 ? 1.0 : float(0.0);
	u_xlat1.xy = u_xlat0.zy;
	u_xlat2.xy = u_xlat0.yz + (-u_xlat1.xy);
	u_xlat1.z = float(-1.0);
	u_xlat1.w = float(0.666666687);
	u_xlat2.z = float(1.0);
	u_xlat2.w = float(-1.0);
	u_xlat1 = (u_xlat18) * u_xlat2.xywz + u_xlat1.xywz;
	u_xlatb18 = u_xlat0.x>=u_xlat1.x;
	u_xlat18 = u_xlatb18 ? 1.0 : float(0.0);
	u_xlat2.z = u_xlat1.w;
	u_xlat1.w = u_xlat0.x;
	u_xlat0.xyz = u_xlat0.xyz * _LineColorG.xyz;
	u_xlat2.xyw = u_xlat1.wyx;
	u_xlat2 = (-u_xlat1) + u_xlat2;
	u_xlat1 = (u_xlat18) * u_xlat2 + u_xlat1;
	u_xlat18 = min(u_xlat1.y, u_xlat1.w);
	u_xlat18 = (-u_xlat18) + u_xlat1.x;
	u_xlat2.x = u_xlat18 * 6.0 + 1.00000001e-10;
	u_xlat7 = (-u_xlat1.y) + u_xlat1.w;
	u_xlat7 = u_xlat7 / u_xlat2.x;
	u_xlat7 = u_xlat7 + u_xlat1.z;
	u_xlat1.x = u_xlat1.x + 1.00000001e-10;
	u_xlat18 = u_xlat18 / u_xlat1.x;
	u_xlat18 = u_xlat18 * 0.660000026;
	u_xlat1.xyz = abs((u_xlat7)) + float3(0.0, -0.333333343, 0.333333343);
	u_xlat1.xyz = frac(u_xlat1.xyz);
	u_xlat1.xyz = (-u_xlat1.xyz) * float3(2.0, 2.0, 2.0) + float3(1.0, 1.0, 1.0);
	u_xlat1.xyz = abs(u_xlat1.xyz) * float3(3.0, 3.0, 3.0) + float3(-1.0, -1.0, -1.0);
	u_xlat1.xyz = clamp(u_xlat1.xyz, 0.0, 1.0);
	u_xlat1.xyz = u_xlat1.xyz + float3(-1.0, -1.0, -1.0);
	u_xlat1.xyz = (u_xlat18) * u_xlat1.xyz + float3(1.0, 1.0, 1.0);
	a = u_xlat1.xyz;
}

void AlphaClip(float2 uv, bool outline){
	//Body alpha mask from outfits
	float2 alphaUV = uv * _AlphaMask_ST.xy + _AlphaMask_ST.zw;
	float4 alphaMask = tex2D(_AlphaMask, alphaUV);
	float2 alphaVal = -float2(_alpha_a, _alpha_b) + float2(1.0f, 1.0f);
	alphaVal = max(alphaVal, alphaMask.xy);
	alphaVal = min(alphaVal.y, alphaVal.x) * outline;
	alphaVal.x -= 0.5f;
	float clipVal = alphaVal.x < 0.0f;
	if(clipVal * int(0xffffffffu) != 0)
		discard;
}

// KKS RT Bridge, stage 2 (the skin line): the nipple overlay's coordinates as GetDiffuse below reads them: on the body overtex1
// is the nipple and areola, placed by the vertex colour (r: the breast), _nip and _nipsize (on the face it is the lipstick)
float4 _overtex1_TexelSize;

float2 KKSU_NippleUV(Varyings i)
{
	float2 boobUV = i.uv1 - 0.5f;
	float uvLength = saturate(length(boobUV) * 16.6666698 + -1.0);
	float2 nippleScale = _nipsize * float2(-1.39999998, 0.699999988) + float2(2.0, -0.5);
	float2 nippleUV = i.uv1 * nippleScale.xx + nippleScale.yy - i.uv1;
	float2 nippleMaskUV = i.uv1 * i.color.xx;
	float2 nippleUV2 = (uvLength * nippleUV + i.uv1) * i.color.xx - nippleMaskUV;
	return (_nip * nippleUV2 + nippleMaskUV) * _overtex1_ST.xy + _overtex1_ST.zw;
}

// stage 2: the scale the nipple overlay is read at for what is around a point: 0.03 of its coordinates, about 4 mm on a breast
// (Nipple_2 and mt_nipple_kannbotsu, the overlays dumped 2026-11-02: their areolae 0.27 - 0.43 of the texture across, their
// painted creases and tubercles 0.007 - 0.015)
#define KKSU_NIPPLE_AROUND 0.03

// stage 2: the overlay's colour around a point (rgb, weighted by its alpha) and its alpha there: four taps that far away, each
// the mean of a box that wide (the mip level whose texel is that wide)
float4 KKSU_NippleAround(float2 uv)
{
	float R = KKSU_NIPPLE_AROUND;
	float lod = log2(R * max(_overtex1_TexelSize.z, _overtex1_TexelSize.w));
	float4 a = tex2Dlod(_overtex1, float4(uv + float2(R, 0.0), 0.0, lod));
	float4 b = tex2Dlod(_overtex1, float4(uv - float2(R, 0.0), 0.0, lod));
	float4 c = tex2Dlod(_overtex1, float4(uv + float2(0.0, R), 0.0, lod));
	float4 d = tex2Dlod(_overtex1, float4(uv - float2(0.0, R), 0.0, lod));
	float alpha = a.a + b.a + c.a + d.a;
	float3 rgb = (a.rgb * a.a + b.rgb * b.a + c.rgb * c.a + d.rgb * d.a) / max(alpha, 1e-3);
	return float4(rgb, 0.25 * alpha);
}

// stage 2: light painted into the nipple overlay. Its glints and sheen (white streaks on the areola, dots on the nipple: Nipple_2,
// mt_nipple_kannbotsu) are the painter's highlight, there under any light and from any side; physically lit, the highlight is
// the surface's own (its gloss, KKSU_SkinSmoothness, and the type's relief, KKSU_NippleRelief). Found as paint whiter than the
// areola around it (its least channel raised: white added to the pink), and given the colour around
float4 KKSU_NippleDelight(float2 uv, float4 t)
{
	float4 around = KKSU_NippleAround(uv);
	float white = min(t.r, min(t.g, t.b));
	float whiteAround = min(around.r, min(around.g, around.b));
	float painted = saturate((white - whiteAround) / max(1.0 - whiteAround, 0.05) * 3.0) * saturate(around.a * 4.0);
	t.rgb = lerp(t.rgb, around.rgb, painted);
	return t;
}

// stage 2: the SkinEffects mod's liquids (managed/SkinEffectsLiquids.cs, per renderer): the textures it lays over the main texture
// (sweat drops: a white core, a grey rim, a faint trail; tears, saliva, love juice, semen; drawn into the main texture's
// coordinates by KoiSkinOverlayX) combined into one, r the clear liquids' alpha, g the milky one's (SkinLiquidOverlay.shader), and
// _KKSU_SweatDropsOn (x 1 when there is one, y z its size, w its mip levels). _KKSU_SkinLiquid: x the game's liquid as a layer
// ([Skin] Liquid as a layer: KKPNormals.cginc KKSU_SkinLiquidSurface), y the drops as water ([Skin] Sweat drops as water).
// Read with Load: the skin's shaders already use all 16 of D3D11's samplers (a sampler2D here failed to compile)
Texture2D _KKSU_SweatDrops;
float4 _KKSU_SweatDropsOn;
float4 _KKSU_SkinLiquid;
float4 _KKSU_SkinAlbedo; // x [Skin] Skin reflectance scale (KKPSkinFrag.cginc; 0 unset: 1)
float4 _MainTex_TexelSize;
// stage 2 (the skin line, 2026-11-04): 1 on a body whose pubic hair is drawn as strands (PubicHair.cs, PubicStrands.shader):
// the type's painted hair (_overtex2 on the body; on the face it is the blush) then stays off the skin
float _KKSU_UnderhairStrands;

float2 KKSU_DropsUV(float2 uv0)
{
	return uv0 * _MainTex_ST.xy + _MainTex_ST.zw;
}

// SkinEffects' liquids at uv (the main texture's coordinates): x the clear ones' alpha, y the milky one's, bilinear on the mip level
// nearest lod
float2 KKSU_DropsAlphaAt(float2 uv, float lod)
{
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
	if (_KKSU_SweatDropsOn.x < 0.5 || _KKSU_SweatDropsOn.y < 1.0)
		return float2(0.0, 0.0);
	int mip = (int)clamp(floor(lod + 0.5), 0.0, max(_KKSU_SweatDropsOn.w - 1.0, 0.0));
	float2 size = max(floor(_KKSU_SweatDropsOn.yz / exp2((float)mip)), 1.0);
	int2 last = int2(size) - 1;
	float2 p = frac(uv) * size - 0.5;
	float2 f = p - floor(p);
	int2 t = int2(floor(p));
	float2 a00 = _KKSU_SweatDrops.Load(int3(clamp(t, int2(0, 0), last), mip)).rg;
	float2 a10 = _KKSU_SweatDrops.Load(int3(clamp(t + int2(1, 0), int2(0, 0), last), mip)).rg;
	float2 a01 = _KKSU_SweatDrops.Load(int3(clamp(t + int2(0, 1), int2(0, 0), last), mip)).rg;
	float2 a11 = _KKSU_SweatDrops.Load(int3(clamp(t + int2(1, 1), int2(0, 0), last), mip)).rg;
	return lerp(lerp(a00, a10, f.x), lerp(a01, a11, f.x), f.y);
#else
	return float2(0.0, 0.0);
#endif
}

// stage 2: a sweat drop's paint taken back out of the main texture. The drop is clear water: what shows through it is the skin
// under it, its light the water's own surface (KKSU_SkinLiquid: a wet film, a bead's dome). The skin under the paint is the main
// texture around the drop (four taps 0.008 of its coordinates away, each the mean of a box that wide, other drops left out),
// given where the drop's paint is (its alpha, KoiSkinOverlayX's blend). mainUV: the main texture's coordinates
float3 KKSU_UnpaintDrops(float2 mainUV, float3 painted)
{
	if (_KKSU_SweatDropsOn.x < 0.5 || _KKSU_SweatDropsOn.y < 4.5 || _MainTex_TexelSize.z < 4.5)
		return painted;
	// the drop's paint where the main texture holds it: at the main texture's resolution (KoiSkinOverlayX drew it in at that size)
	float2 liquids = KKSU_DropsAlphaAt(mainUV, log2(max(_KKSU_SweatDropsOn.y, _KKSU_SweatDropsOn.z) / max(_MainTex_TexelSize.z, _MainTex_TexelSize.w)));
	float a = max(liquids.x, liquids.y);
	if (a < 0.004)
		return painted;
	const float R = 0.008;
	float lod = log2(R * max(_MainTex_TexelSize.z, _MainTex_TexelSize.w));
	float lodDrops = log2(R * max(_KKSU_SweatDropsOn.y, _KKSU_SweatDropsOn.z));
	float3 sum = float3(0.0, 0.0, 0.0);
	float weight = 0.0;
	[unroll]
	for (int k = 0; k < 4; k++)
	{
		float2 o = R * float2(k == 0 ? 1.0 : k == 1 ? -1.0 : 0.0, k == 2 ? 1.0 : k == 3 ? -1.0 : 0.0);
		float3 c = tex2Dlod(_MainTex, float4(mainUV + o, 0.0, lod)).rgb;
		float2 there = KKSU_DropsAlphaAt(mainUV + o, lodDrops);
		float w = 1.0 - saturate(max(there.x, there.y) * 4.0);
		sum += c * w;
		weight += w;
	}
	float3 around = weight > 0.01 ? sum / weight : painted;
	// the whole drop out, its faint rim too (at 1.5 x its alpha the grey rim stayed: an embossed outline where the drop was,
	// 2026-11-02)
	return lerp(painted, around, saturate(a * 4.0));
}

// 2026-12-14 (a card's drawn blush, its hatching and the white dots under the eyes gone from the anime face; the
// card against the game's own drawing, 4K): they are in the main texture, as faint as the game's toon shading needs them - it
// draws the skin by its shade colour's curve, which about doubles what is drawn (linear G, the cheek of Vulpisfoglia: blush over
// skin 0.909 in the texture, 0.829 on the game's screen; hatching over blush 0.915 and 0.821; the dots over their surround 1.135
// and 1.287: a power of 1.97, 2.22, 1.99). [Skin] Drawn detail contrast (_KKSU_SkinLocalOn.x, per renderer; 1 off): each texel's
// ratio to the skin's colour around it (_KKSU_SkinLocal, SkinColour.cs: 16 x 16 over the atlas, linear, read with Load - the
// skin's shaders have no sampler left) to that power, fading out for what is no detail of the skin (a ratio of 2 in two channels
// a seventh of it: lips, eye shadow, tattoos keep their size). The colour around, not one colour for the whole skin: against
// one, a face's broad painted gradients moved too and the whole face went pale against its body. Laid on the main texture alone, before the card's overlays (the
// nipples and areolae, the lips, eye shadow: the areolae changed more than the skin with the contrast on the
// composed colour - a pale areola is near the skin's colour and its whole disc was taken for a detail)
Texture2D _KKSU_SkinLocal;
float4 _KKSU_SkinLocalOn;

float3 KKSU_SkinDrawnDetail(float3 rgb, float2 uv, float scale)
{
    if (_KKSU_SkinLocalOn.x <= 1.001 || KKSU_REALISTIC_CHARA)
        return rgb;
    float2 p = saturate(uv) * 16.0 - 0.5;
    int2 t = (int2)floor(p);
    float2 f = p - t;
    float3 a00 = _KKSU_SkinLocal.Load(int3(clamp(t, 0, 15), 0)).rgb;
    float3 a10 = _KKSU_SkinLocal.Load(int3(clamp(t + int2(1, 0), 0, 15), 0)).rgb;
    float3 a01 = _KKSU_SkinLocal.Load(int3(clamp(t + int2(0, 1), 0, 15), 0)).rgb;
    float3 a11 = _KKSU_SkinLocal.Load(int3(clamp(t + int2(1, 1), 0, 15), 0)).rgb;
    float3 around = lerp(lerp(a00, a10, f.x), lerp(a01, a11, f.x), f.y) * scale;
    float3 d = log2(max(rgb, 1e-4) / max(around, 1e-4));
    return rgb * exp2(d * (_KKSU_SkinLocalOn.x - 1.0) * exp(-dot(d, d)));
}

//Anything affected by lighting
float3 GetDiffuse(Varyings i){
	//Nipple params
	float2 boobUV = i.uv1 - 0.5f;
	float uvLength = saturate(length(boobUV) * 16.6666698 + -1.0);
	float2 nippleScale = _nipsize * float2(-1.39999998, 0.699999988) + float2(2.0, -0.5);
	float2 nippleUV = i.uv1 *  nippleScale.xx + nippleScale.yy;
	nippleUV -= i.uv1;
	float2 nippleUV2 = uvLength * nippleUV + i.uv1;
	float2 nippleMaskUV = i.uv1 * i.color.xx;
	nippleUV2 = nippleUV2 * i.color.xx - nippleMaskUV;

	//Nipple for body, lipstick for face 
	float2 overtex1UV = _nip * nippleUV2 + nippleMaskUV;
	overtex1UV = overtex1UV * _overtex1_ST.xy + _overtex1_ST.zw;
	float4 overTex1 = tex2D(_overtex1, overtex1UV);
	float nipGloss = _nip_specular;
	// stage 2 (the skin line), lit physically: the nipple's gloss slider whitens the overlay where its green is high - its painted
	// glints most - by up to a third of the slider (0.66 at 2, 庄方宜 and Vulpisfoglia: their areolae nearly white). Up to the
	// game's default (0.5) that is the colour every card was made under, and stays; above it the slider is the surface's gloss
	// (KKSU_SkinSmoothness: the nipples 0.50 - 0.60), not paint. The painted glints themselves go (KKSU_NippleDelight)
	if (KKSU_UseStyle(1.0) && _KKSU_IsFace < 0.5 && _KKSU_SkinSpecAA.z > 0.5 && i.color.x > 0.01) // z: [Skin] Nipple painted light off
	{
		nipGloss = min(nipGloss, 0.5);
		if (overTex1.a > 0.004 && _overtex1_TexelSize.z > 4.5)
			overTex1 = KKSU_NippleDelight(overtex1UV, overTex1);
	}
	float nipSpec = overTex1.y * nipGloss;
	float3 overTex1Spec = nipSpec * float3(0.330000013, 0.330000013, 0.330000013) + _overcolor1.xyz;
	float4 overTex1Col = overTex1 * _overcolor1;
	overTex1.rgb = overTex1.x * overTex1Spec - overTex1Col.rgb;
	float mask = saturate(_tex1mask);
	overTex1.rgb = mask * overTex1.rgb + overTex1Col;

	//Maintex and blend overTex1
	float2 mainTexUV = i.uv0 * _MainTex_ST.xy + _MainTex_ST.zw;
	float4 mainTex = tex2D(_MainTex, mainTexUV);
	// stage 2 (the skin line), lit physically: SkinEffects' painted sweat drops out of the colour (they are water: KKSU_SkinLiquid)
	if (KKSU_UseStyle(1.0) && _KKSU_SkinLiquid.y > 0.5)
		mainTex.rgb = KKSU_UnpaintDrops(mainTexUV, mainTex.rgb);
	mainTex.rgb = KKSU_SkinDrawnDetail(mainTex.rgb, mainTexUV, 1.0); // 2026-12-14: [Skin] Drawn detail contrast
	overTex1.rgb -= mainTex.rgb;
	overTex1.rgb = overTex1Col.a * overTex1.rgb + mainTex.rgb;

	//Pubes for body, blush for face
	float2 overTex2UV = i.uv2 * i.color.b;
	overTex2UV = overTex2UV * _overtex2_ST.xy + _overtex2_ST.zw;
	float4 overTex2 = tex2D(_overtex2, overTex2UV); 
	overTex2.rgb = _overcolor2.rgb * overTex2.rgb - overTex1.rgb;
	float overTex2Blend = overTex2.a * _overcolor2.a;
	if (_KKSU_IsFace < 0.5) // the pubic hair as strands: not painted as well (_KKSU_UnderhairStrands)
		overTex2Blend *= 1.0 - saturate(_KKSU_UnderhairStrands);
	overTex1.rgb = overTex2Blend * overTex2.rgb + overTex1.rgb;

	//Eyeshadow for face, seems to just be another nipple for the body
	float2 overTex3UV = i.uv3 * _overtex3_ST.xy + _overtex3_ST.zw;
	float4 overTex3 = tex2D(_overtex3, overTex3UV);
	overTex3.rgb = overTex3.rgb * _overcolor3.rgb - overTex1.rgb;
	float overTex3Blend = overTex3.a * _overcolor3.a;
	overTex1.rgb = overTex3Blend * overTex3.rgb + overTex1.rgb;

	return overTex1.rgb;
}

// 2026-11-12 (docs/skin/私处与乳房.md 2.16; a line-art nipple type: the areola's flush only over the drawn area): how far the
// nipple overlay draws the skin here as something other than skin - the skin as the overlay leaves it (its paint laid on at its
// alpha, as GetDiffuse does) against the skin under it, in CIE L*a*b*: 0 up to dE 5, 1 from dE 11. A line-art type (722000: a
// circle and a cross in dark lines) lays a wide disc of faint pink at low alpha and draws only its lines, and its whole disc
// flushed red at arousal - a rash-like patch far past the drawn circle. Measured on the c3 renders (lit and tone-mapped,
// 2026-11-12): that disc dE 3.3 from the skin round it, a pale areola (Franka, 747) 13.3, a usual one 15.3; in the textures,
// unlit, somewhat more. The first try took the paint against the skin without its alpha and the disc still flushed whole.
// The paint's colour as GetDiffuse shows it (the nipple colour, the gloss's whitening up to the game's default), the skin's the
// main texture. Times the vertex colour (the breast), as the region's share is
float KKSU_NippleDrawn(Varyings i)
{
	float4 over = tex2D(_overtex1, KKSU_NippleUV(i));
	float3 plain = over.rgb * _overcolor1.rgb;
	float3 masked = over.x * (_overcolor1.rgb + 0.33 * over.y * min(_nip_specular, 0.5));
	float3 paint = lerp(plain, masked, saturate(_tex1mask));
	float3 skin = tex2D(_MainTex, i.uv0 * _MainTex_ST.xy + _MainTex_ST.zw).rgb;
	float3 drawn = lerp(skin, paint, saturate(over.a * _overcolor1.a));
	float dE = length(KKSU_LinearToLab(max(drawn, 0.0)) - KKSU_LinearToLab(max(skin, 0.0)));
	return smoothstep(5.0, 11.0, dE) * saturate(i.color.x);
}


#endif