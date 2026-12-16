#ifndef KKP_NORMAL_INC
#define KKP_NORMAL_INC

float3 GetNormal(Varyings i){	
	//Normals
	float2 detailNormalUV = i.uv0 * _NormalMapDetail_ST.xy + _NormalMapDetail_ST.zw;
	float normalStrength = KKSU_Or(_KKSU_NormalStrength, 1.0);
	float3 detailNormal = UnpackScaleNormal(tex2D(_NormalMapDetail, detailNormalUV), _DetailNormalMapScale * normalStrength);
	float2 normalUV = i.uv0 * _NormalMap_ST.xy + _NormalMap_ST.zw;
	float3 normalMap = UnpackScaleNormal(tex2D(_NormalMap, normalUV), _NormalMapScale * normalStrength);
	float3 mergedNormals = BlendNormals(normalMap, detailNormal);
	return mergedNormals;
}

// KKS RT Bridge, stage 2 (the skin line, 2026-11-11, docs/skin/黏膜.md 7): the surface of the saliva or mucus over the lips and
// mucosa. A film tens of micrometres thick (saliva 44 - 69 um measured inside the cheek and on the tongue) fills relief finer than
// about ten to twenty times its thickness - the furrows, the normal maps' fine detail, the pores - and follows the shape above
// that. So its lobe takes the normal maps read at the mip whose texel is about a millimetre on the skin (never finer than the
// pixel's own), as GetNormal blends them. Tangent space, as GetNormal
float4 _NormalMap_TexelSize;
float4 _NormalMapDetail_TexelSize;
// 2026-11-11 applied oil ([Skin] Applied oil; reference 4 oily and fleshy, ours a glaze): x how much (0..1), y its
// patches across a texture unit, z their stretch along v (spread by hand down the body), w 1 set
float4 _KKSU_SkinOil;
float _KKSU_SkinOilCells; // 2026-12-15, per renderer: the patches a texture unit for patches of one size in millimetres (0: _KKSU_SkinOil.y)

float KKSU_FilmNormalLod(float2 uv, float4 texelSize, float2 tiling, float metresPerUv)
{
	float2 texels = uv * texelSize.zw;
	float screen = log2(max(max(length(ddx(texels)), length(ddy(texels))), 1e-6));
	float texelMetres = metresPerUv / max(texelSize.z * max(abs(tiling.x), abs(tiling.y)), 1e-6);
	float film = log2(max(0.001 / max(texelMetres, 1e-9), 1.0));
	return max(screen, film);
}

// 2026-12-12: a normal map at a mip by a cubic B-spline (C1: no texel grid in a mirror's highlight; a bilinear read is only C0
// and a sharp lobe showed its texels' edges, sw9), from four bilinear reads (Sigg and Hadwiger 2005, "Fast Third-Order Texture
// Filtering", GPU Gems 2). size the map's texels at mip 0
float4 KKSU_BicubicLod(sampler2D map, float2 uv, float2 size, float lod)
{
	float mip = floor(lod + 0.5);
	float2 texels = size / exp2(mip);
	float2 p = uv * texels - 0.5;
	float2 i = floor(p), f = p - i;
	float2 f2 = f * f, f3 = f2 * f;
	float2 w0 = (1.0 - 3.0 * f + 3.0 * f2 - f3) / 6.0;
	float2 w1 = (4.0 - 6.0 * f2 + 3.0 * f3) / 6.0;
	float2 w2 = (1.0 + 3.0 * f + 3.0 * f2 - 3.0 * f3) / 6.0;
	float2 w3 = f3 / 6.0;
	float2 g0 = w0 + w1, g1 = w2 + w3;
	float2 t0 = (i - 1.0 + w1 / g0 + 0.5) / texels, t1 = (i + 1.0 + w3 / g1 + 0.5) / texels;
	return g0.y * (g0.x * tex2Dlod(map, float4(t0.x, t0.y, 0.0, mip)) + g1.x * tex2Dlod(map, float4(t1.x, t0.y, 0.0, mip))) +
	       g1.y * (g0.x * tex2Dlod(map, float4(t0.x, t1.y, 0.0, mip)) + g1.x * tex2Dlod(map, float4(t1.x, t1.y, 0.0, mip)));
}

// the normal maps as the skin's scattered light takes them (the irradiance pre-pass, KKPSkinIrradiance.cginc), blended as GetNormal
// does: magnified, by the cubic B-spline at mip 0, fading to the plain read between one and two mips of minification. A card's
// body map is often coarse (1.5 mm a texel) and block compressed: read bilinearly its 4 x 4 blocks stood as steps across the
// belly once the second axis was back (KKSU_HANDEDNESS below). The light under the skin averages over as much anyway
float4 KKSU_SmoothTexel(sampler2D map, float2 uv, float2 size)
{
	float2 texels = uv * size;
	float lod = log2(max(max(length(ddx(texels)), length(ddy(texels))), 1e-6));
	return lerp(tex2D(map, uv), KKSU_BicubicLod(map, uv, size, 0.0), saturate(2.0 - lod));
}

float3 KKSU_ScatterNormal(Varyings i)
{
	float normalStrength = KKSU_Or(_KKSU_NormalStrength, 1.0);
	float4 detailTexel = KKSU_SmoothTexel(_NormalMapDetail, i.uv0 * _NormalMapDetail_ST.xy + _NormalMapDetail_ST.zw, _NormalMapDetail_TexelSize.zw);
	float4 normalTexel = KKSU_SmoothTexel(_NormalMap, i.uv0 * _NormalMap_ST.xy + _NormalMap_ST.zw, _NormalMap_TexelSize.zw);
	return BlendNormals(UnpackScaleNormal(normalTexel, _NormalMapScale * normalStrength), UnpackScaleNormal(detailTexel, _DetailNormalMapScale * normalStrength));
}

float3 KKSU_FilmNormal(Varyings i)
{
	// metres a unit of uv0 spans here: the surface's area over its coordinates' within the pixel
	float3 dpx = ddx(i.posWS.xyz), dpy = ddy(i.posWS.xyz);
	float2 dux = ddx(i.uv0), duy = ddy(i.uv0);
	float metresPerUv = sqrt(length(cross(dpx, dpy)) / max(abs(dux.x * duy.y - dux.y * duy.x), 1e-12));
	float normalStrength = KKSU_Or(_KKSU_NormalStrength, 1.0);
	float2 detailUV = i.uv0 * _NormalMapDetail_ST.xy + _NormalMapDetail_ST.zw;
	float2 normalUV = i.uv0 * _NormalMap_ST.xy + _NormalMap_ST.zw;
	float detailLod = KKSU_FilmNormalLod(detailUV, _NormalMapDetail_TexelSize, _NormalMapDetail_ST.xy, metresPerUv);
	float normalLod = KKSU_FilmNormalLod(normalUV, _NormalMap_TexelSize, _NormalMap_ST.xy, metresPerUv);
	float4 detailTexel, normalTexel;
	// 2026-12-12: smooth (C1) where sweat-wet skin's highlight takes it ([Skin] Sweat-wet skin levels its normal map, the anime styles
	// only: KKSUnified.cginc), and in every style under an applied oil (its near-mirror highlight came out as broken squares on a
	// coarse body map); without oil the realistic style and photoreal as before (bilinear)
	if (_KKSU_SkinOil.x > 0.0 || (!KKSU_REALISTIC_CHARA && _KKSU_SkinGlossLevel.x > 0.5))
	{
		detailTexel = KKSU_BicubicLod(_NormalMapDetail, detailUV, _NormalMapDetail_TexelSize.zw, detailLod);
		normalTexel = KKSU_BicubicLod(_NormalMap, normalUV, _NormalMap_TexelSize.zw, normalLod);
	}
	else
	{
		detailTexel = tex2Dlod(_NormalMapDetail, float4(detailUV, 0.0, detailLod));
		normalTexel = tex2Dlod(_NormalMap, float4(normalUV, 0.0, normalLod));
	}
	float3 detailNormal = UnpackScaleNormal(detailTexel, _DetailNormalMapScale * normalStrength);
	float3 normalMap = UnpackScaleNormal(normalTexel, _NormalMapScale * normalStrength);
	return BlendNormals(normalMap, detailNormal);
}

// 2026-12-12: the object's handedness. In the skin's irradiance pre-pass (KKSU_SKIN_PREPASS: CommandBuffer.DrawRenderer, before
// the camera's own draws) unity_WorldTransformParams.w is not set: 0 took the normal map's second axis out of all the scattered
// light - every horizontal fold of a belly was gone with the scattering on, in every style (the body had no
// substance). There from the object's matrix itself
#ifdef KKSU_SKIN_PREPASS
#define KKSU_HANDEDNESS (determinant((float3x3)unity_ObjectToWorld) < 0.0 ? -1.0 : 1.0)
#else
#define KKSU_HANDEDNESS unity_WorldTransformParams.w
#endif

float3 CreateBinormal (float3 normal, float3 tangent, float binormalSign) {
	return cross(normal, tangent.xyz) *
		(binormalSign * KKSU_HANDEDNESS);
}

float3 NormalAdjust(Varyings i, float3 finalCombinedNormal){
	float3 normal = finalCombinedNormal;

	float3 binormal = CreateBinormal(i.normalWS, i.tanWS.xyz, i.tanWS.w);
	normal = normalize(
		finalCombinedNormal.x * i.tanWS +
		finalCombinedNormal.y * binormal +
		finalCombinedNormal.z * i.normalWS
	);

	//This give some items correct shading on backfaces but messes up mirror shading
	//adjustedNormal.z *= faceDir <= 0 ? -1 : 1;

	return normal;
}

// KKS RT Bridge, stage 2 (the skin line): the nipple overlay's ink at a point - how much its paint darkens the skin under it: the
// texture's luminance x the nipple colour (its painted shapes; with _tex1mask the game shows the red channel only, where a dark-red
// fold hardly differs from the pink around: 庄方宜's tip read flat), without the gloss's whitening - its painted light held to the
// colour around (most): a glint is not a bump. _KKSU_NippleDepth (per renderer, managed/NippleContrast.cs): x the areola's depth
// for full ink, y the nipple's, measured from the overlay's own contrast; zero: 1.5 / 5 mm
float4 _KKSU_NippleDepth;
// 2026-11-03: the relief worked out once per overlay (managed/NippleReliefBake.cs: metres, 512 x 512, mipmapped; painted light,
// glints and the paint's rim taken out), there where _KKSU_NippleDepth.z is 1. Read by Load with its own bilinear weights: a
// sampler of its own would be the skin shaders' seventeenth (ps_4_0 / ps_5_0 have 16)
Texture2D<float> _KKSU_NippleHeight;
#define KKSU_NIPPLE_BAKE_SIZE 512.0

// the baked height at uv on mip level mip (bilinear between its four texels, edges clamped)
float KKSU_NippleHeightAt(float2 uv, int mip)
{
	int size = (int)KKSU_NIPPLE_BAKE_SIZE >> mip;
	float2 p = uv * size - 0.5;
	float2 f = frac(p);
	int2 i0 = clamp(int2(floor(p)), int2(0, 0), int2(size - 1, size - 1));
	int2 i1 = clamp(int2(floor(p)) + int2(1, 1), int2(0, 0), int2(size - 1, size - 1));
	float a = _KKSU_NippleHeight.Load(int3(i0.x, i0.y, mip)), b = _KKSU_NippleHeight.Load(int3(i1.x, i0.y, mip));
	float c = _KKSU_NippleHeight.Load(int3(i0.x, i1.y, mip)), d = _KKSU_NippleHeight.Load(int3(i1.x, i1.y, mip));
	return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

float KKSU_NippleInk(float2 uv, float lod, float most)
{
	float4 t = tex2Dlod(_overtex1, float4(uv, 0.0, lod));
	const float3 lumW = float3(0.2126, 0.7152, 0.0722);
	return t.a * (1.0 - min(dot(t.rgb * _overcolor1.rgb, lumW), most));
}

// stage 2: a normal bent by a height's gradient over some texture coordinates (gradUV: metres per unit of them), by the surface
// gradient (Mikkelsen, "Bump Mapping Unparametrized Surfaces on the GPU", 2010): the screen derivatives of the coordinates
// (duvdx, duvdy) and of the position (dpdx, dpdy, taken in uniform control flow), no tangents needed
float3 KKSU_BumpByGradient(float3 n, float2 gradUV, float2 duvdx, float2 duvdy, float3 dpdx, float3 dpdy)
{
	float3 r1 = cross(dpdy, n), r2 = cross(n, dpdx);
	float det = dot(dpdx, r1);
	float3 surfaceGradient = sign(det) * (dot(gradUV, duvdx) * r1 + dot(gradUV, duvdy) * r2);
	float3 bent = normalize(abs(det) * n - surfaceGradient);
	return all(isfinite(bent)) && abs(det) > 1e-20 ? bent : n;
}

// stage 2: the relief the nipple's texture only paints. The game gives the nipple its swell and size in the mesh (its sliders),
// but each nipple type's bumps - Montgomery's tubercles on the areola, an inverted nipple's slit, the creases ringing the
// nipple's base - are drawn into the texture as light and shade, flat under the scene's light (2026-11-02). Read back as
// depth: the painted ink (KKSU_NippleInk), dark down, less its mean around (the areola's broad pigment is colour, not a pit);
// turned into the normal by the surface gradient (KKSU_BumpByGradient). The fine differences are a texel apart, or the pixel's
// footprint where that is wider (its mip level), so a far nipple's relief fades as its paint does, not as sparkle. The first
// version read texels six apart against one apart: on the 2048 overlay (Nipple_2) every painted crease is wider than that and
// cancelled, and it faded where a texel was under two pixels - nothing showed (skin_nipple, 20261102_152310). Where the ink is
// deeper than around it, its floor hides a little of the light around (cavity).
// Depth: 1.5 mm for full ink on the areola. The tubercles are holes in the paint's alpha (the skin shows through: the ink falls
// by a whole step) and came out strong; the nipple's own folds and slit are darker lines in the same paint (a fifth of a step)
// and stayed faint (2026-11-02: the areola's bumps plain, the nipple's hardly, though debug view 12 shows both). Real
// folds and an inverted nipple's slit run millimetres deep, the tubercles under one (estimates): on the nipple itself (the
// overlay's middle, 0.05 - 0.09 of its coordinates from the centre, where every type paints it) 5 mm for full ink (4 mm read
// as three-dimensional, a quarter more added, 2026-11-02), and the
// mean taken twice as far around (0.06: an inverted slit, 0.1 wide, is a hollow as a whole, not only its rim).
// stage 2: the areola's own skin, which no nipple overlay paints (2026-11-02: the game has none, so it is generated as anatomy
// defines it). Under the areola lies its smooth muscle, fibres running round the nipple and out from it; the skin over it lies
// in fine folds - creases along the radius from the radial fibres, finer rings from the circular ones, about a millimetre apart,
// a few hundredths of a millimetre to a tenth deep at rest, deeper when the muscle draws together (cold, arousal) - over the
// fine bumpy texture of its sebaceous glands (estimates). Montgomery's tubercles, the larger bumps nearer the rim, are left to
// the overlays that paint them (KKSU_NippleRelief). x of _KKSU_SkinAreola: 1 on ([Skin] Areola skin texture), y the folds' depth
// (1: at rest)
float4 _KKSU_SkinAreola;

float KKSU_Hash21(float2 p)
{
	p = frac(p * float2(123.34, 456.21));
	p += dot(p, p + 45.32);
	return frac(p.x * p.y);
}


// value noise, smooth, 0..1; x wraps every period cells (an angle all the way round)
float KKSU_AreolaNoise(float2 p, float period)
{
	float2 i = floor(p), f = frac(p);
	float2 u = f * f * (3.0 - 2.0 * f);
	float x0 = period > 0.0 ? fmod(i.x, period) : i.x, x1 = period > 0.0 ? fmod(i.x + 1.0, period) : i.x + 1.0;
	float a = KKSU_Hash21(float2(x0, i.y)), b = KKSU_Hash21(float2(x1, i.y));
	float c = KKSU_Hash21(float2(x0, i.y + 1.0)), d = KKSU_Hash21(float2(x1, i.y + 1.0));
	return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

// 2026-11-12: the character's sweat (_KKSU_SkinSweat, the game's skinTuyaRate) as what sweat is on skin: beads of water standing
// on the horny layer's sebum, not a film over it (the oily film stays between them; KKSUSkin.cginc KKSU_SkinWetFilm). Each a
// spherical cap of contact angle about 75 degrees (water on skin 75 - 90, more where oily; estimate), in cells about 4 mm across
// on the skin whatever the texture's scale (KKSUSkin.cginc KKSU_SkinMmPerUv) - sweat glands open every millimetre or so, the
// beads gather a few of them; more and bigger as the sweat rises (estimates; their placement: KKSU_SweatBeadsAt). Returns x the share of the pixel a bead covers, y how resolved (beads under about two pixels across fade to their
// mean share, no sparkle; their surface then a broad lobe, KKSU_SkinFilm); tilt: the bead's surface in tangent space (z up), to
// blend into the film's normal. _KKSU_SkinSweat: KKSUSkin.cginc
// the beads on one lattice of cells a unit of uv0 (KKSU_SweatBeads blends two)
// 2026-11-12 (second version; the first put a bead of one size in nearly every cell, kept inside it: a regular polka-dot grid
// over the chest even at arm's length): beads stand where sweat gathers, not on a grid - in patches, anywhere in their cell, few
// and of very unequal size.
// 2026-12-12 (third version; 2026-11-13: the beads were an even layer of fine bright points over the chest and the
// face, spread too evenly and without volume): fewer, larger and gathered.
//  - where: in patches about 2 cm across with sharp edges (few between them), and more where the skin's sweat glands
//    are dense - the regions' sebum stands for that (density: KKSU_SweatBeads; the forehead's glands are among the densest, the
//    limbs' the sparsest, 实测 - the sebum map runs in the same order)
//  - size: most small, a few large (the fourth power of a uniform number): about 0.8 - 4 mm across at full sweat, a typical one
//    about 1 mm (estimates)
//  - body: the cap's own normal is the film's, and its Fresnel too (KKSUnified.cginc filmNv): the rim mirrors the room and
//    keeps its light from the skin under it - the bead's outline
// Cells 4 mm across; a bead's radius is at most half a cell, so the 2 x 2 cells nearest the point hold every bead that reaches
// it (the second version searched 3 x 3)
float2 KKSU_SweatBeadsAt(float2 uv, float cellsPerUv, float amount, float density, out float3 tilt)
{
	tilt = float3(0.0, 0.0, 1.0);
	float2 p = frac(uv) * cellsPerUv;
	float footprint = max(length(ddx(p)), length(ddy(p))); // cells a pixel
	float patch = smoothstep(0.4, 0.75, KKSU_AreolaNoise(p / 5.0 + 11.7, 0.0)); // where the sweat gathers
	float chance = saturate(amount * density * (0.05 + 0.5 * patch)); // cells with a bead
	float base = 0.2 * (0.6 + 0.4 * amount); // a bead's radius in cells, x 0.5 - 2.5 below (at most half a cell)
	float meanCover = chance * 3.14159265 * base * base * 1.094; // 1.094 the mean of (0.5 + 2 h^4)^2
	// a typical bead's width in pixels: drawn one by one from about 6 (2026-11-12: from 2 - 3 pixels, under a room's lamps, each
	// bead's cap - normals up to 75 degrees off - was averaged by the highlight's antialiasing into a faint smear, its glint gone,
	// and it took the oily film's broad sheen away: dark specks like dirt; smaller, their mean share as one broad wet lobe)
	float resolved = smoothstep(4.0, 8.0, 1.7 * base / max(footprint, 1e-6));
	if (resolved <= 0.0 || chance <= 0.0)
		return float2(meanCover, 0.0);
	float2 cell = floor(p);
	float2 f = p - cell;
	float2 near = float2(f.x < 0.5 ? -1.0 : 0.0, f.y < 0.5 ? -1.0 : 0.0); // the 2 x 2 cells nearest the point
	float cover = 0.0;
	[unroll]
	for (int y = 0; y <= 1; y++)
	{
		[unroll]
		for (int x = 0; x <= 1; x++)
		{
			float2 o = near + float2(x, y);
			if (KKSU_Hash21(cell + o + 7.13) >= chance)
				continue;
			float h = KKSU_Hash21(cell + o + 3.71);
			h *= h;
			float r = base * (0.5 + 2.0 * h * h);
			float2 centre = o + float2(KKSU_Hash21(cell + o + 1.17), KKSU_Hash21(cell + o + 5.53));
			float2 d = f - centre;
			float rho = length(d);
			// its edge over about a pixel (the cap's rim, no stair-stepped outline)
			float inside = saturate((r - rho) / max(footprint, 1e-4) + 0.5);
			if (inside <= cover)
				continue;
			cover = inside;
			// the cap's surface: a sphere of radius R = r / sin(75 degrees) cut at the skin; its normal (d, sqrt(R^2 - rho^2)) / R
			float R = r / 0.9659258;
			tilt = normalize(float3(d, sqrt(max(R * R - rho * rho, 1e-6))));
		}
	}
	return float2(lerp(meanCover, cover, resolved), resolved);
}

// sebum: the regions' surface film here (KKSU_SkinArea x, -1 the limbs .. 1 the T-zone): the sweat's density, x 0.5 - 1.5
// (2026-12-12, sw1: at x 0.25 - 1.6 and 2 % of the cells outside the patches the belly in an H scene had none at all - the
// torso's sweat glands are not few where its sebum is; the sebum only leans the density)
float2 KKSU_SweatBeads(float2 uv, bool face, float sebum, out float3 tilt)
{
	tilt = float3(0.0, 0.0, 1.0);
	float amount = saturate(_KKSU_SkinSweat);
	if (amount <= 0.02)
		return float2(0.0, 0.0);
	float density = lerp(0.5, 1.5, saturate(0.5 + 0.5 * sebum));
	// cells about 4 mm across on the skin, whatever the texture's scale here (KKSUSkin.cginc KKSU_SkinMmPerUv): the lattice at
	// the two powers of two round it, blended (the scale changes smoothly over the body; one lattice would jump)
	float level = log2(max(KKSU_SkinMmPerUv(uv, face) / 4.0, 1.0));
	float lo = floor(level), t = level - lo;
	float3 tiltLo, tiltHi;
	float2 lo2 = KKSU_SweatBeadsAt(uv, exp2(lo), amount, density, tiltLo);
	float2 hi2 = KKSU_SweatBeadsAt(uv + 0.37, exp2(lo + 1.0), amount, density, tiltHi);
	float2 b = lerp(lo2, hi2, t);
	float wLo = lo2.x * (1.0 - t), wHi = hi2.x * t;
	tilt = normalize(tiltLo * wLo + tiltHi * wHi + float3(0.0, 0.0, 1e-4));
	return b;
}

// 2026-11-12 (docs/skin/私处与乳房.md 2.9): the rugae of the vulva's cleft skin - the labia minora's and the labia majora's inner
// faces are not smooth but finely wrinkled, a network of creases about a millimetre apart and some tens of micrometres deep
// (estimates). Height (mm) at p (mm in the texture's plane): creases where a smooth noise crosses its middle, two octaves (0.9 and
// 0.45 mm), narrow (the fourth power)
float KKSU_RugaeHeight(float2 p)
{
	float a = 1.0 - abs(2.0 * KKSU_AreolaNoise(p / 0.9, 0.0) - 1.0);
	float b = 1.0 - abs(2.0 * KKSU_AreolaNoise(p / 0.45 + 7.3, 0.0) - 1.0);
	return -0.04 * (0.7 * a * a * a * a + 0.3 * b * b * b * b);
}

// the creases' tilt of the highlight normal (world space, as KKSU_SkinPoreOffset's) where the cleft skin is (share), and in cavity
// what of the light around a crease's floor keeps. Scale: the mesh's own millimetres a texture unit there (_KKSU_VulvaScale), not
// the screen's derivatives (the pattern would swim from pixel to pixel). A crease narrower than about a pixel and a half fades
// out (noise is worse than blur)
float3 KKSU_CleftRugae(float2 uv, float share, float3 tangentWS, float3 bitangentWS, out float cavity)
{
	cavity = 1.0;
	float2 mm = frac(uv) * _KKSU_VulvaScale;
	float pixelMm = max(length(ddx(mm)), length(ddy(mm))); // before any branch
	float fade = saturate(2.0 - pixelMm / 0.09) * saturate(share);
	if (_KKSU_VulvaScale <= 0.0 || fade <= 0.0 || KKSU_REALISTIC_V1) // not in the realistic style as the realistic line has it (v1, b846559)
		return float3(0.0, 0.0, 0.0);
	const float e = 0.03; // mm
	float h = KKSU_RugaeHeight(mm);
	float2 slope = float2(KKSU_RugaeHeight(mm + float2(e, 0.0)) - KKSU_RugaeHeight(mm - float2(e, 0.0)),
	                      KKSU_RugaeHeight(mm + float2(0.0, e)) - KKSU_RugaeHeight(mm - float2(0.0, e))) / (2.0 * e);
	// a crease's floor sees the sky between its walls (as the lip lines': walls about 0.3 steep)
	cavity = 1.0 - 0.05 * saturate(-h / 0.04) * fade;
	return -(slope.x * normalize(tangentWS) + slope.y * normalize(bitangentWS)) * fade;
}

// 2026-11-12 (docs/skin/私处与乳房.md 2.18; the vulva's red had an amber or gummy-candy look, not blood and the body's
// tissue): the mucosa's own relief. The vestibule's and the labia minora's inner faces are not a smooth glaze: a net of fine
// folds a millimetre or so apart and some tens of micrometres deep, the epithelium's papillae under it (estimates; the vaginal
// introitus' rugae coarser). The mucus over it is tens of micrometres thick (saliva's films 44 - 69 um, 实测; the vaginal film
// thicker) and levels only what is finer than itself, so the film follows the folds and the room's reflection breaks into
// glints along them - before this, the film was one levelled surface (KKSU_FilmNormal: the card's normal maps only) and the
// whole vulva mirrored the room as a sheet: dark red under a smooth glaze, a gummy sweet. Height (mm) at p (mm in the texture's
// plane): folds where a smooth noise crosses its middle at 1.2 and 0.6 mm, 0.05 mm deep (squared: rounded ridges, broad
// valleys); papillae 0.3 mm, 0.015 mm
float KKSU_MucosaFold(float2 p)
{
	float a = 1.0 - abs(2.0 * KKSU_AreolaNoise(p / 1.2 + 31.7, 0.0) - 1.0);
	float b = 1.0 - abs(2.0 * KKSU_AreolaNoise(p / 0.6 + 47.3, 0.0) - 1.0);
	return 0.05 * (0.6 * a * a + 0.4 * b * b);
}

float KKSU_MucosaPapillae(float2 p)
{
	return 0.015 * KKSU_AreolaNoise(p / 0.3 + 13.9, 0.0);
}

// the relief's tilt of a normal (world space, as KKSU_CleftRugae's) where the mucosa is (share); spread: how much of the folds are
// finer than the pixel (KKSUSurface.skinFilmSpread). Each scale fades out under about a pixel and a half across (noise is worse
// than blur), the folds' slopes then going into the film's lobe as its spread instead. Scale: _KKSU_VulvaScale
float3 KKSU_MucosaRelief(float2 uv, float share, float3 tangentWS, float3 bitangentWS, out float spread)
{
	spread = 0.0;
	float2 mm = frac(uv) * _KKSU_VulvaScale;
	float pixelMm = max(length(ddx(mm)), length(ddy(mm))); // before any branch
	float fold = saturate(2.0 - pixelMm / 0.3);   // 0.6 mm folds over two pixels and more
	float fine = saturate(2.0 - pixelMm / 0.075); // 0.3 mm papillae likewise
	if (_KKSU_VulvaScale <= 0.0 || share <= 0.0 || _KKSU_Intimate.y < 0.5 || KKSU_REALISTIC_V1) // [Skin] Breast and vulva arousal response off: as before; not in the realistic style (v1)
		return float3(0.0, 0.0, 0.0);
	spread = saturate(share) * (1.0 - fold);
	if (fold <= 0.0)
		return float3(0.0, 0.0, 0.0);
	const float e = 0.04; // mm
	float2 slope = float2(KKSU_MucosaFold(mm + float2(e, 0.0)) - KKSU_MucosaFold(mm - float2(e, 0.0)),
	                      KKSU_MucosaFold(mm + float2(0.0, e)) - KKSU_MucosaFold(mm - float2(0.0, e))) / (2.0 * e) * fold;
	if (fine > 0.0)
		slope += float2(KKSU_MucosaPapillae(mm + float2(e, 0.0)) - KKSU_MucosaPapillae(mm - float2(e, 0.0)),
		                KKSU_MucosaPapillae(mm + float2(0.0, e)) - KKSU_MucosaPapillae(mm - float2(0.0, e))) / (2.0 * e) * fine;
	return -(slope.x * normalize(tangentWS) + slope.y * normalize(bitangentWS)) * saturate(share);
}

// 2026-11-12 (2.18): the blood in the mucosa and the cleft skin is not even - the capillary net under the epithelium runs denser
// and sparser, and living tissue shows it as a mottle of deeper and paler red (estimate: the blood's volume +- 20 % over 1 - 2.5
// mm; a uniform red is a jelly's). A factor on the blood's absorption (the measured colour's ratio taken to this power: its
// blood times it), 1 where the pattern is finer than about two pixels (no colour noise)
float KKSU_MucosaVessels(float2 uv)
{
	float2 mm = frac(uv) * _KKSU_VulvaScale;
	float pixelMm = max(length(ddx(mm)), length(ddy(mm)));
	float fade = saturate(2.0 - pixelMm / 0.5);
	if (_KKSU_VulvaScale <= 0.0 || fade <= 0.0)
		return 1.0;
	float n = 0.65 * KKSU_AreolaNoise(mm / 2.5 + 71.1, 0.0) + 0.35 * KKSU_AreolaNoise(mm / 1.0 + 5.3, 0.0);
	return 1.0 + 0.4 * (n - 0.5) * fade;
}

// 2026-11-12: the factor on the skin's colour for the lips', mucosa's and areolae's blood (the areolae where the nipple overlay
// draws them, KKPDiffuse.cginc KKSU_NippleDrawn; the mucosa's mottle, above) and the vulva's pigment - one place for the Forward pass (KKPSkinFrag.cginc) and the pre-pass that takes the
// paint's hue off the light through thin skin (KKPSkinIrradiance.cginc), which must make the same colour. drawn: the colour
// before it
float3 KKSU_IntimateColour(Varyings i, float4 region, float4 area, bool face, float3 drawn)
{
	if (KKSU_REALISTIC_V1) // the realistic style as the realistic line has it (v1, b846559): the flush alone (KKSUSkin.cginc KKSU_TissueFlush)
		return KKSU_TissueFlush(region, area, face, drawn, 1.0, float3(0.0, 0.0, 0.0));
	float4 flushRegion = region;
	if (!face && _KKSU_AreolaFlush.w > 0.5 && region.z > 0.004)
		flushRegion.z = KKSU_NippleDrawn(i); // what it draws, alpha within
	float vessels = face ? 1.0 : KKSU_MucosaVessels(i.uv0);
	// 2.19: the skin's drawn colour as this pass makes the skin's (the reflectance scale, the look's colour change)
	float3 skinRef = float3(0.0, 0.0, 0.0);
	if (!face && _KKSU_SkinDrawn.w > 0.5)
	{
		skinRef = max(_KKSU_SkinDrawn.rgb, 0.0) * (_KKSU_SkinAlbedo.x > 0.0 ? _KKSU_SkinAlbedo.x : 1.0);
		if (_KKSU_SkinGain.w > 0.5)
			skinRef = KKSU_SkinColourChange(skinRef);
	}
	return KKSU_TissueFlush(flushRegion, area, face, drawn, vessels, skinRef) * KKSU_VulvaPigment(area, face, i.posWS.xyz);
}

// 2026-12-15 (the oil was not a layer rendered on the skin, only a change of the highlight's and the reflection's
// parameters): the applied oil as a layer with a thickness, drawn as the liquid's films are - not simulated: it lies where the
// strokes left it. Its thickness here in micrometres: about 20 - 60 where it lies (estimate: 2 - 5 ml spread over a tenth of a
// square metre), drawn into streaks some 2 mm across by the fingers' and the palm's ridges (+- 6 um, estimate). From the
// thickness: how much of the skin's relief it fills (KKSU_AppliedOil: KKSU_FilmCover against KKSU_SKIN_RELIEF_UM, so its edge
// thins out instead of ending at a contour), its own surface (KKSU_BumpByScreen: the thickness's slope bends the film's
// normal - the highlight breaks along the streaks and rises at a patch's edge) and the skin's colour under it
// (KKSU_SkinUnderOil). Uniform control flow (fwidth)
#include "../KKSULiquidOptics.cginc"
#define KKSU_OIL_INDEX 1.47
float KKSU_AppliedOilMicrometres(float2 uv)
{
	float amount = _KKSU_SkinOil.w > 0.5 ? saturate(_KKSU_SkinOil.x) : 0.0;
	float cellsPerUv = _KKSU_SkinOilCells > 0.0 ? _KKSU_SkinOilCells : _KKSU_SkinOil.y;
	float2 p = uv * float2(cellsPerUv, cellsPerUv / max(_KKSU_SkinOil.z, 1.0));
	float n = 0.5 * KKSU_AreolaNoise(p, 0.0) + 0.3 * KKSU_AreolaNoise(p * 2.03 + 17.1, 0.0) + 0.2 * KKSU_AreolaNoise(p * 4.07 + 41.3, 0.0);
	float2 cells = fwidth(p * 4.07); // the finest octave's cells a pixel
	n = lerp(n, 0.5, saturate((max(cells.x, cells.y) - 0.25) * 2.0));
	float2 q = float2(p.x * 12.0 + 7.7, p.y * 1.5); // across the stroke 25 mm / 12: about 2 mm
	float streak = KKSU_AreolaNoise(q, 0.0) - 0.5;
	cells = fwidth(q);
	streak *= 1.0 - saturate((max(cells.x, cells.y) - 0.25) * 2.0);
	float lies = smoothstep(0.38, 0.62, n + amount - 0.5) * saturate(amount * 4.0);
	return amount > 0.0 ? lies * max(40.0 * (0.5 + n) + 12.0 * streak, 0.0) : 0.0;
}

// the normal n bent by a height's slope (metres, its screen derivatives dhdx, dhdy; KKSU_BumpByGradient's surface gradient)
float3 KKSU_BumpByScreen(float3 n, float dhdx, float dhdy, float3 dpdx, float3 dpdy)
{
	float3 r1 = cross(dpdy, n), r2 = cross(n, dpdx);
	float det = dot(dpdx, r1);
	float3 bent = normalize(abs(det) * n - sign(det) * (dhdx * r1 + dhdy * r2));
	return all(isfinite(bent)) && abs(det) > 1e-20 ? bent : n;
}

// the skin's colour under the oil (cover: how much of the relief it fills): the liquid layers' optics (KKSU_SkinUnderLayer) for a
// clear layer of the oil's index - the skin from inside the oil, the oil's surface on the way out and in. Tens of micrometres
// of a pale oil absorb next to nothing (left out)
float3 KKSU_SkinUnderOil(float3 skin, float cover)
{
	if (cover <= 0.0)
		return skin;
	// 2026-12-16: a drawn skin colour can be brighter than the skin's own surface lets any colour out (KKSU_SkinGroundInLiquid:
	// white under it comes out as n^2 (1 - ri) = 0.92). Above that the layer's optics gave one value whatever the colour: a pale
	// card's red channel (0.95) came down 4 %, its green and blue 2 % - the oiled skin went grey (实测 2026-12-16, a white-skinned
	// card in a room: the picture's red 0.90, green 0.97 of the bare skin's). So: what the layer does to the colour as a ratio,
	// taken within that limit, on the colour as drawn - its channels keep their order
	float riAir = KKSU_DiffuseInternalReflectance(KKSU_SKIN_INDEX);
	float3 within = clamp(skin, 1e-3, 0.98 * KKSU_SKIN_INDEX * KKSU_SKIN_INDEX * (1.0 - riAir));
	float3 under = KKSU_SkinUnderLayer(within, float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0), KKSU_OIL_INDEX);
	return lerp(skin, max(skin, 0.0) * under / within, saturate(cover));
}

// how much of the skin at uv an applied oil (a lotion, body oil) covers thickly enough to level its relief, 0..1. Oil spread by
// hand lies unevenly: thick patches and streaks drawn along the strokes, thin or bare skin between them - each its own
// highlight, not one even glaze over the body (a continuous film mirrors the room as a sheet: ceramic, not oiled flesh).
// Three octaves of value noise, stretched along v; finer than about two pixels it gives way to its mean (no sparkle)
float KKSU_AppliedOil(float2 uv)
{
	return KKSU_FilmCover(KKSU_AppliedOilMicrometres(uv), KKSU_SKIN_RELIEF_UM);
}

// the areola's folds at d (the overlay's coordinates from the nipple's centre), metresPerUV metres a unit of them: the height in
// metres (its mean does not matter, only its slopes)
float KKSU_AreolaHeight(float2 d, float metresPerUV)
{
	float rMm = length(d) * metresPerUV * 1000.0; // millimetres out from the nipple's centre
	float around = atan2(d.y, d.x) / 6.2831853 + 0.5; // 0..1 round the nipple
	const float creases = 96.0; // radial creases all the way round: about 0.8 mm apart halfway out on a 4 cm areola
	// along the radius, at random angles, wavering as they go out, each running a few millimetres and breaking off (a second
	// noise sets where it is): a ridge with its fold either side. Offline first (scratchpad areola_preview): unbroken they ran
	// the whole width as a few long lines, and full rings read as a tree's growth rings
	float waver = 1.2 * KKSU_AreolaNoise(float2(rMm * 0.5, 3.0), 0.0);
	float along = KKSU_AreolaNoise(float2(around * creases + waver, rMm * 0.35), creases);
	float radial = 1.0 - abs(2.0 * along - 1.0);
	radial *= radial * KKSU_AreolaNoise(float2(around * creases * 0.5, rMm * 0.6 + 11.0), creases * 0.5);
	// broken rings round the nipple, about 0.9 mm apart, fainter
	float ringAt = rMm / 0.9 + 1.5 * KKSU_AreolaNoise(float2(around * 24.0, 5.0), 24.0);
	float rings = 1.0 - abs(2.0 * KKSU_AreolaNoise(float2(ringAt, 9.0), 0.0) - 1.0);
	rings *= rings * KKSU_AreolaNoise(float2(around * 40.0, rMm * 0.5 + 23.0), 40.0);
	// the glands' fine bumps, about 0.35 mm
	float bumps = KKSU_AreolaNoise(d * metresPerUV * 1000.0 / 0.35 + 17.0, 0.0);
	// 2026-11-12 (docs/skin/私处与乳房.md; [Skin] Breast and vulva arousal response): the areola's smooth muscle draws together as
	// she is aroused (the nipple stands, the areola puckers): its folds deepen, x 1.6 at full arousal (estimate; at rest a few
	// hundredths to a tenth of a millimetre)
	float contract = _KKSU_Intimate.y > 0.5 && !KKSU_REALISTIC_V1 ? 1.0 + 0.6 * saturate(_KKSU_Intimate.x) : 1.0; // not in the realistic style (v1)
	return (0.09 * radial + 0.03 * rings + 0.025 * bumps) * 0.001 * max(_KKSU_SkinAreola.y, 0.0) * contract;
}

// 2026-11-12 (docs/skin/私处与乳房.md 2.15; the areola's relief strengthened to the measured values): Montgomery's tubercles - the areolar
// glands' raised papules, in virtually every woman: on average 10 - 15 an areola (0 - 40), 1 - 2 mm across (3 - 5 in pregnancy),
// more of them towards its rim (实测). Fourteen sectors round the nipple, each with one at 0.85 odds (about 12), 11 - 18 mm out
// from the nipple's centre (the outer part of a 3.5 - 4.5 cm areola), 1 - 2 mm across, a dome as high as 0.15 of its width
// (estimate: no measured height). Height in metres; d, metresPerUV as KKSU_AreolaHeight's. Where an overlay paints its own
// tubercles too (the bake reads them, KKSU_NippleRelief), the two lie together.
// Placed in the overlay's own coordinates, at 114 mm a unit of them (a 4 cm areola, 实测 3.5 - 4.5 cm, over the 0.27 - 0.43 of
// the overlay the dumped overlays' areolae take, 0.35 typical), not at the pixel's metresPerUV: that is the triangle's own and
// steps a few per cent from one to the next, and batch 10's first render cut tubercles in two along a triangle's edge (the
// areola's folds above show the same seam, as before this batch). Only each one's size is the pixel's millimetres (measured)
float KKSU_AreolaTubercles(float2 d, float metresPerUV)
{
	const float sectors = 14.0;
	const float nominalMm = 114.0; // the overlay's coordinates in millimetres, the same over the whole areola
	float2 pMm = d * nominalMm;
	float toNominal = nominalMm / max(metresPerUV * 1000.0, 1e-3); // a true millimetre in the placement's
	float at = (atan2(d.y, d.x) / 6.2831853 + 0.5) * sectors;
	float h = 0.0;
	[unroll]
	for (int k = -1; k <= 1; k++)
	{
		float c = fmod(floor(at) + k + sectors, sectors);
		if (KKSU_Hash21(float2(c, 1.7)) > 0.85)
			continue;
		float angle = (c + 0.2 + 0.6 * KKSU_Hash21(float2(c, 7.3))) / sectors * 6.2831853 - 3.14159265;
		float r = lerp(11.0, 18.0, KKSU_Hash21(float2(c, 3.1)));
		float radius = 0.5 * lerp(1.0, 2.0, KKSU_Hash21(float2(c, 11.9))); // true mm
		float2 centre = r * float2(cos(angle), sin(angle));
		float reach = radius * toNominal;
		float t = saturate(1.0 - dot(pMm - centre, pMm - centre) / (reach * reach));
		h = max(h, 0.3 * radius * t * t); // 0.15 x its width at the top
	}
	return h * 0.001;
}

// the folds' gradient (metres per unit of the overlay's coordinates), faded where they are under about three pixels apart; and
// (2026-11-12, 2.15) the tubercles', faded under about two and a half pixels across them; foldCavity: what of the light around
// a fold's floor keeps (below)
float2 KKSU_AreolaGradient(float2 uv, float2 duvdx, float2 duvdy, float3 dpdx, float3 dpdy, out float foldCavity)
{
	foldCavity = 1.0;
	float uvArea = abs(duvdx.x * duvdy.y - duvdx.y * duvdy.x);
	float posArea = length(cross(dpdx, dpdy));
	if (uvArea < 1e-20 || posArea < 1e-20)
		return float2(0.0, 0.0);
	float metresPerUV = sqrt(posArea / uvArea);
	float pixelMm = max(length(duvdx), length(duvdy)) * metresPerUV * 1000.0;
	float fade = 1.0 - smoothstep(0.2, 0.35, pixelMm); // the 0.8 - 1.2 mm folds over three to four pixels and more
	// the tubercles and the folds' floors with [Skin] Breast and vulva arousal response (its master switch: off, as before)
	bool measured = _KKSU_Intimate.y > 0.5 && !KKSU_REALISTIC_V1; // the realistic style as the realistic line has it (v1, b846559): neither
	float fadeTubercles = measured ? 1.0 - smoothstep(0.4, 0.7, pixelMm) : 0.0;
	if (fade <= 0.0 && fadeTubercles <= 0.0)
		return float2(0.0, 0.0);
	float2 d = uv - 0.5;
	float e = 0.08 / (metresPerUV * 1000.0); // 0.08 mm in the overlay's coordinates
	float2 grad = float2(0.0, 0.0);
	if (fade > 0.0)
	{
		float h0 = KKSU_AreolaHeight(d, metresPerUV);
		float hxp = KKSU_AreolaHeight(d + float2(e, 0.0), metresPerUV), hxn = KKSU_AreolaHeight(d - float2(e, 0.0), metresPerUV);
		float hyp = KKSU_AreolaHeight(d + float2(0.0, e), metresPerUV), hyn = KKSU_AreolaHeight(d - float2(0.0, e), metresPerUV);
		grad = float2(hxp - hxn, hyp - hyn) / (2.0 * e) * fade;
		// 2.15: a fold's floor sees the sky between its walls (batch 9: under a light from the front the folds hardly showed - the
		// relief only tilted the normal, and they read as gone). How concave the surface is here, its height's Laplacian over the 0.08 mm
		// step: at the floor of a fold 0.09 mm deep and some 0.15 mm wide at half its depth, (sum - 4 h0) about 0.06 mm. Its
		// walls there about 0.6 steep, the floor's sky cos-weighted 1 - 1 / sqrt(1 + 0.36): some 14 % of the light around
		// gone at the deepest (geometry; the depths are the estimates above). Deeper with the folds (arousal's x 1.6)
		float concave = saturate((hxp + hxn + hyp + hyn - 4.0 * h0) / 0.00006);
		foldCavity = measured ? 1.0 - 0.14 * concave * fade : 1.0;
	}
	if (fadeTubercles <= 0.0)
		return grad;
	float tx = KKSU_AreolaTubercles(d + float2(e, 0.0), metresPerUV) - KKSU_AreolaTubercles(d - float2(e, 0.0), metresPerUV);
	float ty = KKSU_AreolaTubercles(d + float2(0.0, e), metresPerUV) - KKSU_AreolaTubercles(d - float2(0.0, e), metresPerUV);
	return grad + float2(tx, ty) / (2.0 * e) * fadeTubercles;
}

// uv, duvdx, duvdy: KKSU_NippleUV and its screen derivatives; dpdx, dpdy: the position's (taken in uniform control flow)
float3 KKSU_NippleRelief(Varyings i, float3 n, float2 uv, float2 duvdx, float2 duvdy, float3 dpdx, float3 dpdy, bool face, out float cavity)
{
	cavity = 1.0;
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
	bool painted = _KKSU_SkinSpecAA.y > 0.5; // [Skin] Nipple relief
	bool areola = _KKSU_SkinAreola.x > 0.5;  // [Skin] Areola skin texture
	if (face || i.color.x < 0.01 || _overtex1_TexelSize.z < 4.5 || (!painted && !areola))
		return n;
	float weight = saturate(_overcolor1.a) * saturate(i.color.x);
	float4 around = KKSU_NippleAround(uv);
	if (around.a < 0.01 && tex2Dlod(_overtex1, float4(uv, 0.0, 0.0)).a < 0.01)
		return n;
	float head = 1.0 - smoothstep(0.05, 0.09, length(uv - 0.5)); // the nipple itself
	float2 gradUV = float2(0.0, 0.0); // the height's gradient, metres per unit of the overlay's coordinates
	if (painted && _KKSU_NippleDepth.z > 0.5)
	{
		// the baked relief: its slope a texel apart, or the pixel's footprint where that is wider (its mip level), as below
		float footprint = max(length(duvdx), length(duvdy)) * KKSU_NIPPLE_BAKE_SIZE;
		int mip = (int)clamp(floor(log2(max(footprint, 1.0))), 0.0, 8.0);
		float step = exp2((float)mip) / KKSU_NIPPLE_BAKE_SIZE;
		float hxp = KKSU_NippleHeightAt(uv + float2(step, 0.0), mip), hxn = KKSU_NippleHeightAt(uv - float2(step, 0.0), mip);
		float hyp = KKSU_NippleHeightAt(uv + float2(0.0, step), mip), hyn = KKSU_NippleHeightAt(uv - float2(0.0, step), mip);
		gradUV = float2(hxp - hxn, hyp - hyn) / (2.0 * step) * weight;
		// below the mean around it (the bake's height is that already): its floor hides a little of the light around, as below
		// (0.3 - 0.5 at about the type's 95th percentile and deeper)
		float centre = KKSU_NippleHeightAt(uv, mip);
		cavity = 1.0 - lerp(0.3, 0.5, head) * saturate(-centre / lerp(0.00027, 0.0033, head)) * weight;
	}
	else if (painted)
	{
		float R = KKSU_NIPPLE_AROUND * lerp(1.0, 2.0, head);
		float2 size = _overtex1_TexelSize.zw;
		float lodC = log2(R * max(size.x, size.y));
		float footprint = max(length(duvdx * size), length(duvdy * size)); // texels a pixel
		float lodF = clamp(log2(max(footprint, 1.0)), 0.0, lodC);
		float2 step = exp2(lodF) / size;
		const float3 lumW = float3(0.2126, 0.7152, 0.0722);
		float most = dot(around.rgb * _overcolor1.rgb, lumW) + 0.02;
		float2 fine = float2(KKSU_NippleInk(uv + float2(step.x, 0.0), lodF, most) - KKSU_NippleInk(uv - float2(step.x, 0.0), lodF, most),
		                     KKSU_NippleInk(uv + float2(0.0, step.y), lodF, most) - KKSU_NippleInk(uv - float2(0.0, step.y), lodF, most)) / (2.0 * step);
		float cxp = KKSU_NippleInk(uv + float2(R, 0.0), lodC, most), cxn = KKSU_NippleInk(uv - float2(R, 0.0), lodC, most);
		float cyp = KKSU_NippleInk(uv + float2(0.0, R), lodC, most), cyn = KKSU_NippleInk(uv - float2(0.0, R), lodC, most);
		float2 slope = fine - float2(cxp - cxn, cyp - cyn) / (2.0 * R);
		float2 depths = _KKSU_NippleDepth.y > 0.0 ? _KKSU_NippleDepth.xy : float2(0.0015, 0.005); // the type's own (NippleContrast)
		float depth = lerp(depths.x, depths.y, head); // metres for full ink
		gradUV = -depth * weight * slope;
		float centre = KKSU_NippleInk(uv, lodF, most);
		float inkAround = 0.25 * (cxp + cxn + cyp + cyn);
		cavity = 1.0 - lerp(0.3, 0.5, head) * saturate((centre - inkAround) * 3.0) * weight;
	}
	// the areola's own folds: where the overlay's paint is (its coarse alpha: the tubercles' holes do not break it), not on the
	// nipple itself
	if (areola)
	{
		float foldCavity;
		float areolaShare = saturate(around.a * 1.5) * (1.0 - head) * weight;
		gradUV += KKSU_AreolaGradient(uv, duvdx, duvdy, dpdx, dpdy, foldCavity) * areolaShare;
		cavity *= lerp(1.0, foldCavity, areolaShare); // 2026-11-12 (2.15): the folds' floors
	}
	return KKSU_BumpByGradient(n, gradUV, duvdx, duvdy, dpdx, dpdy);
#else
	return n;
#endif
}

// stage 2: liquid on the skin as what it is, a layer of water-based liquid with a body (2026-11-02: shaded physically).
// The game's liquid (semen and the like: the liquid mask, KKPCoom.cginc GetCumVals) up to 1 mm thick where its mask is full; the
// SkinEffects mod's liquids (KKPDiffuse.cginc _KKSU_SweatDrops): the clear ones beads up to 0.8 mm at their painted core, their
// semen a milky layer up to 1 mm as the game's own, a sweat drop's faint trail a
// film (estimates: beads a few millimetres across)
#define KKSU_FLUID_DEPTH 0.001
#define KKSU_DROP_DEPTH 0.0008

// the game's liquid mask at uv as GetCumVals (KKPCoom.cginc) reads it, with explicit gradients (dx, dy: uv's screen derivatives),
// for taps off the pixel
float KKSU_LiquidMaskGrad(float2 uv, float2 dx, float2 dy)
{
	float2 tiling = _LiquidTiling.zw * _Texture2_ST.xy;
	float2 liquidUV = (uv * _LiquidTiling.zw + _LiquidTiling.xy) * _Texture2_ST.xy + _Texture2_ST.zw;
	float4 liquidTex = tex2Dgrad(_Texture2, liquidUV, dx * tiling, dy * tiling);
	float liquidValTop = max(saturate(_liquidftop - 1.0) * liquidTex.y, saturate(_liquidftop) * liquidTex.x);
	float4 liquidMaskTex = tex2Dgrad(_liquidmask, uv * _liquidmask_ST.xy + _liquidmask_ST.zw, dx * _liquidmask_ST.xy, dy * _liquidmask_ST.xy);
	float3 liquidMaskVals = liquidMaskTex.rgb - max(liquidMaskTex.zzy, liquidMaskTex.yxx);
	liquidMaskTex.xy = min(liquidMaskTex.yz, liquidMaskTex.xy) * 1.11111104 - 0.111111097;
	liquidValTop = min(liquidValTop, liquidMaskVals.x);
	float4 levels = float4(_liquidfbot, _liquidbtop, _liquidbbot, _liquidface);
	float4 liquidValBot = max(saturate(levels - 1.0) * liquidTex.y, saturate(levels) * liquidTex.x);
	float2 liquidBackFLegs = min(liquidMaskVals.yz, liquidValBot.xy);
	float2 liquidButtBLegs = min(liquidMaskTex.xy, liquidValBot.zw);
	return max(max(liquidValTop, liquidBackFLegs.x), max(liquidBackFLegs.y, max(liquidButtBLegs.x, liquidButtBLegs.y)));
}

// SkinEffects' liquids' paint alpha at uv0: x the clear ones, y the milky one (0: none, or [Skin] SkinEffects liquids as liquid off)
float2 KKSU_DropsAlpha(float2 uv0, float2 dx, float2 dy)
{
	if (_KKSU_SweatDropsOn.x < 0.5 || _KKSU_SkinLiquid.y < 0.5)
		return float2(0.0, 0.0);
	float2 size = _KKSU_SweatDropsOn.yz;
	float footprint = max(length(dx * _MainTex_ST.xy * size), length(dy * _MainTex_ST.xy * size)); // texels a pixel
	return KKSU_DropsAlphaAt(KKSU_DropsUV(uv0), log2(max(footprint, 1.0)));
}

#include "../KKSULiquidOptics.cginc"

// stage 2 (the skin line on the liquid engine, 2026-11-03): the films the liquid simulation leaves on the skin, read from its
// wetness atlas (KKSULiquid.cginc; uv0, the body's own): x clear (water, sweat), y turbid (milky liquids), micrometres. A liquid
// that ran off leaves its film behind (a gel its yield-stress layer, tau_y / (rho g) about 0.4 mm for semen's coagulum; a thin
// liquid a Landau-Levich film) - the trace where it went, drawn at the film's own thickness with the liquid's own optics, never
// more for being seen (the rule: real values). 0 while there is no atlas or the body has no rectangle in it
// the skin's surface relief a film has to fill before its surface is its own: KKSU_SKIN_RELIEF_UM (KKSULiquidOptics.cginc)

// x clear, y turbid film (micrometres), z how much of the pixel is under a film whose surface is its own (it fills the skin's
// relief). A film ends at a contact line; the atlas (1 - 2 mm a texel on the body) cannot resolve its shape, which is rebuilt:
// w, the bilinear weight of the wet texels (over 1 um) round the point, is continuous across the texels - 1 along a whole wet
// side, 0 along a dry one - and the contact line its half; the film's thickness there rises from 0 at it over half a texel, the
// meniscus: the filtered thickness times saturate(2 w - 1) (a lone wet texel's T w saturate(2 w - 1), smoothly 0 to T). Before
// (2026-11-03 - 11-14) the contour sat at half the thickest texel's thickness, the film at least that thick up to it: a milky
// layer 1.15 mm thick at its edge, all but opaque, cut along the contour - white stickers (2026-11-14); and that
// thickest texel, the cell's own, jumped from cell to cell along a texel edge (the skin line's review). The contour antialiased
// over the pixel; the cover, and the optical thickness the colour takes, both from the meniscus thickness
float KKSU_SkinFilmWet(float4 corners, float2 f)
{
	float4 wet = step(1.0, corners);
	return lerp(lerp(wet.x, wet.y, f.x), lerp(wet.z, wet.w, f.x), f.y);
}

// how much of the pixel a layer (the films, or the residue) covers: inside its contact line (w 1/2), antialiased, as its
// meniscus thickness fills the relief. Uniform control flow (fwidth)
float KKSU_SkinFilmEdge(float wet, float thickness)
{
	float inside = saturate((wet - 0.5) / max(fwidth(wet), 1e-3) + 0.5);
	return inside * KKSU_FilmCover(thickness, KKSU_SKIN_RELIEF_UM);
}

float3 KKSU_SkinAtlasFilmCover(float2 uv0)
{
	if (_KKSU_WetAtlasOn < 0.5 || _KKSU_WetRect.x <= 0.0 || _KKSU_WetRect.y <= 0.0)
		return float3(0.0, 0.0, 0.0);
	// as KKSU_SampleWetness (KKSULiquid.cginc), keeping the four texels
	float2 inner = frac(uv0) * (_KKSU_WetRect.xy - _KKSU_WetAtlasSize.zw) + _KKSU_WetRect.zw + 0.5 * _KKSU_WetAtlasSize.zw;
	float2 p = inner * _KKSU_WetAtlasSize.xy - 0.5;
	int2 p0 = int2(floor(p));
	float2 f = p - floor(p);
	int2 last = int2(_KKSU_WetAtlasSize.xy) - 1;
	float4 t00 = _KKSU_WetAtlas.Load(int3(clamp(p0, int2(0, 0), last), 0));
	float4 t10 = _KKSU_WetAtlas.Load(int3(clamp(p0 + int2(1, 0), int2(0, 0), last), 0));
	float4 t01 = _KKSU_WetAtlas.Load(int3(clamp(p0 + int2(0, 1), int2(0, 0), last), 0));
	float4 t11 = _KKSU_WetAtlas.Load(int3(clamp(p0 + int2(1, 1), int2(0, 0), last), 0));
	float2 h00 = float2(KKSU_WetFilm(t00.r), KKSU_WetFilm(t00.g)), h10 = float2(KKSU_WetFilm(t10.r), KKSU_WetFilm(t10.g));
	float2 h01 = float2(KKSU_WetFilm(t01.r), KKSU_WetFilm(t01.g)), h11 = float2(KKSU_WetFilm(t11.r), KKSU_WetFilm(t11.g));
	float2 h = lerp(lerp(h00, h10, f.x), lerp(h01, h11, f.x), f.y);
	// the dried residue (a: micrometres of dry matter, the liquid's solids left as its water evaporated; liquid line 8e720d5): a
	// thin film of dried protein and salts, smooth where it covers the relief - the glaze a dried liquid leaves. It is no longer
	// water (dry protein's index about 1.5, F0 about 0.04); it shades as the water film (F0 0.02) until that lobe takes its own F0
	// Its own edge, apart from the films': read with them, it took every film off the skin (2026-11-03, renders 20261103_095643
	// against 105037: the films' contour went NaN where the residue channel read non-finite). Read as finite micrometres or none
	float4 residue = float4(KKSU_WetFilm(t00.a), KKSU_WetFilm(t10.a), KKSU_WetFilm(t01.a), KKSU_WetFilm(t11.a));
	residue = residue == residue && residue < 1e4 ? max(residue, 0.0) : 0.0;
	float4 total = float4(h00.x + h00.y, h10.x + h10.y, h01.x + h01.y, h11.x + h11.y);
	float wetFilm = KKSU_SkinFilmWet(total, f), wetResidue = KKSU_SkinFilmWet(residue, f);
	h *= saturate(2.0 * wetFilm - 1.0); // the meniscus: 0 at the contact line
	float residueHere = lerp(lerp(residue.x, residue.y, f.x), lerp(residue.z, residue.w, f.x), f.y) * saturate(2.0 * wetResidue - 1.0);
	float filmCover = KKSU_SkinFilmEdge(wetFilm, h.x + h.y);
	float residueCover = KKSU_SkinFilmEdge(wetResidue, residueHere);
	return float3(h, max(filmCover, residueCover));
}

// the films' thickness for their colour (micrometres: x clear, y turbid): their meniscus thickness, 0 outside the contact line
float2 KKSU_SkinAtlasFilm(float2 uv0)
{
	return KKSU_SkinAtlasFilmCover(uv0).xy;
}

// skin debug view 15 (液体): only what the liquid simulation left on this skin (the wetness atlas), over a dim grey skin. Each
// liquid its own colour: its rule pack's debugColor, from the atlas's per-texel liquid of the clear and of the turbid film
// (_KKSU_WetAtlasTypes, liquid line a397356); without that texture milky films magenta, clear ones cyan. The dried residue orange,
// what soaked in blue; brightness with the thickness, logarithmic from 0.05 um to 2 mm (a 1 um film still shows).
// The game's painted liquid, SkinEffects' beads and sweat are not the simulation's and are not drawn (2026-11-03: only
// the liquids our engine handles). _KKSU_WetAtlasTypes: KKSULiquidOptics.cginc
float4 _KKSU_LiquidDebug[16];   // each liquid type's debug colour (linear)

float3 KKSU_SkinLiquidColour(float encoded, float3 otherwise)
{
	int type = (int)round(encoded * 255.0) - 1;
	return _KKSU_WetAtlasTypesOn > 0.5 && type >= 0 && type < 16 ? max(_KKSU_LiquidDebug[type].rgb, 0.0) : otherwise;
}

float3 KKSU_SkinLiquidHighlight(float2 uv0, float3 shown)
{
	float grey = dot(shown, float3(0.2126, 0.7152, 0.0722));
	float3 color = (0.06 + 0.25 * saturate(grey)).xxx;
	if (_KKSU_WetAtlasOn < 0.5 || _KKSU_WetRect.x <= 0.0 || _KKSU_WetRect.y <= 0.0)
		return color;
	float2 inner = frac(uv0) * (_KKSU_WetRect.xy - _KKSU_WetAtlasSize.zw) + _KKSU_WetRect.zw + 0.5 * _KKSU_WetAtlasSize.zw;
	float2 p = inner * _KKSU_WetAtlasSize.xy - 0.5;
	int2 p0 = int2(floor(p));
	float2 f = p - floor(p);
	int2 last = int2(_KKSU_WetAtlasSize.xy) - 1;
	float4 t0 = _KKSU_WetAtlas.Load(int3(clamp(p0, int2(0, 0), last), 0));
	float4 t1 = _KKSU_WetAtlas.Load(int3(clamp(p0 + int2(1, 0), int2(0, 0), last), 0));
	float4 t2 = _KKSU_WetAtlas.Load(int3(clamp(p0 + int2(0, 1), int2(0, 0), last), 0));
	float4 t3 = _KKSU_WetAtlas.Load(int3(clamp(p0 + int2(1, 1), int2(0, 0), last), 0));
	// micrometres: clear, turbid, soaked (0 - 1), residue
	float4 u0 = float4(KKSU_WetFilm(t0.r), KKSU_WetFilm(t0.g), t0.b == t0.b ? saturate(t0.b) : 0.0, KKSU_WetFilm(t0.a));
	float4 u1 = float4(KKSU_WetFilm(t1.r), KKSU_WetFilm(t1.g), t1.b == t1.b ? saturate(t1.b) : 0.0, KKSU_WetFilm(t1.a));
	float4 u2 = float4(KKSU_WetFilm(t2.r), KKSU_WetFilm(t2.g), t2.b == t2.b ? saturate(t2.b) : 0.0, KKSU_WetFilm(t2.a));
	float4 u3 = float4(KKSU_WetFilm(t3.r), KKSU_WetFilm(t3.g), t3.b == t3.b ? saturate(t3.b) : 0.0, KKSU_WetFilm(t3.a));
	float4 v = lerp(lerp(u0, u1, f.x), lerp(u2, u3, f.x), f.y);
	float3 film = float3(v.x, v.y, v.w);
	film = film < 1e4 ? film : 0.0;
	float3 amount = saturate(log2(1.0 + film / 0.05) / log2(1.0 + 2000.0 / 0.05));
	amount = film > 0.05 ? max(amount, 0.3) : 0.0;
	float soak = saturate(v.z);
	// the liquid of each film at the nearest texel (the types are point-sampled: a liquid is not blended with its neighbour's)
	float2 types = _KKSU_WetAtlasTypes.Load(int3(clamp(int2(floor(p + 0.5)), int2(0, 0), last), 0)).rg;
	float3 clearColour = KKSU_SkinLiquidColour(types.x, float3(0.0, 0.9, 1.0));
	float3 turbidColour = KKSU_SkinLiquidColour(types.y, float3(1.0, 0.1, 0.9));
	float3 tint = amount.x * clearColour + amount.y * turbidColour + amount.z * float3(1.0, 0.55, 0.0) + soak * float3(0.15, 0.3, 1.0);
	return color * (1.0 - saturate(max(max(amount.x, amount.y), max(amount.z, soak)))) + tint;
}

// where the skin is wet (KKSUSurface.skinRegion.w): the game's liquid, a sweat drop's water and its trail (four times its paint),
// and the liquid simulation's films (the wetness atlas; how much of the relief they fill: a film's own mirror-smooth surface
// and its water-like Fresnel, KKSU_SkinWetFilm)
float KKSU_SkinWet(float2 uv0, float liquid)
{
	float2 drops = KKSU_DropsAlpha(uv0, ddx(uv0), ddy(uv0));
	float atlas = KKSU_SkinAtlasFilmCover(uv0).z;
	return saturate(max(max(liquid, atlas), max(drops.x, drops.y) * 4.0));
}

// the liquid simulation's films over the skin at uv0 (the wetness atlas: clear and turbid, micrometres - the film's free-surface
// height over the skin, texel-averaged, liquid line): x the height (metres), yz its slope (metres per unit of uv0), from a cubic
// B-spline through the 4 x 4 texels round it - a smooth height with a continuous slope (C2), where the bilinear one gave a slope
// constant over each texel and a crease at its edges, sharp in the film's near-mirror highlight (the liquid line's advice,
// 2026-11-03). The b-spline approximates (it smooths a single texel's bead a little); at a contact line the drop to 0 is a texel
// wide (the atlas's own scale, 1 - 2 mm on the body). texelUV: one atlas texel in uv0's units (0: no atlas). Load only: no
// derivatives (called in non-uniform control flow)
void KKSU_BSplineWeights(float f, out float4 w, out float4 dw)
{
	float f2 = f * f, f3 = f2 * f, g = 1.0 - f;
	w = float4(g * g * g, 3.0 * f3 - 6.0 * f2 + 4.0, -3.0 * f3 + 3.0 * f2 + 3.0 * f + 1.0, f3) / 6.0;
	dw = float4(-3.0 * g * g, 9.0 * f2 - 12.0 * f, -9.0 * f2 + 6.0 * f + 3.0, 3.0 * f2) / 6.0;
}

float3 KKSU_AtlasFilmSurface(float2 uv0, out float texelUV)
{
	texelUV = 0.0;
	if (_KKSU_WetAtlasOn < 0.5 || _KKSU_WetRect.x <= 0.0 || _KKSU_WetRect.y <= 0.0)
		return float3(0.0, 0.0, 0.0);
	float2 span = max(_KKSU_WetRect.xy - _KKSU_WetAtlasSize.zw, 1e-6);
	texelUV = max(_KKSU_WetAtlasSize.z / span.x, _KKSU_WetAtlasSize.w / span.y);
	float2 inner = frac(uv0) * span + _KKSU_WetRect.zw + 0.5 * _KKSU_WetAtlasSize.zw;
	float2 p = inner * _KKSU_WetAtlasSize.xy - 0.5;
	int2 p0 = int2(floor(p));
	float2 f = p - floor(p);
	int2 last = int2(_KKSU_WetAtlasSize.xy) - 1;
	float4 wx, dwx, wy, dwy;
	KKSU_BSplineWeights(f.x, wx, dwx);
	KKSU_BSplineWeights(f.y, wy, dwy);
	float h = 0.0, gx = 0.0, gy = 0.0;
	[unroll]
	for (int j = 0; j < 4; j++)
	{
		[unroll]
		for (int i = 0; i < 4; i++)
		{
			float4 t = _KKSU_WetAtlas.Load(int3(clamp(p0 + int2(i - 1, j - 1), int2(0, 0), last), 0));
			float v = KKSU_WetFilm(t.r) + KKSU_WetFilm(t.g);
			v = v == v && v < 1e5 ? max(v, 0.0) : 0.0;
			h += wx[i] * wy[j] * v;
			gx += dwx[i] * wy[j] * v;
			gy += wx[i] * dwy[j] * v;
		}
	}
	// micrometres a texel of the atlas -> metres a unit of uv0 (d texel / d uv0 = the atlas's size x the rectangle's span)
	return float3(h, float2(gx, gy) * _KKSU_WetAtlasSize.xy * span) * 1e-6;
}

// the liquid's height over the skin at uv0 (metres): the game's liquid (fluidDepth: 0 with [Skin] Liquid as a layer off),
// SkinEffects' clear beads and its milky layer
float KKSU_LiquidHeight(float2 uv0, float2 dx, float2 dy, float fluidDepth)
{
	float2 drops = KKSU_DropsAlpha(uv0, dx, dy);
	return saturate(KKSU_LiquidMaskGrad(uv0, dx, dy)) * fluidDepth + drops.x * KKSU_DROP_DEPTH + drops.y * KKSU_FLUID_DEPTH;
}

// the liquid's surface: the skin's normal (n: the mesh, its normal map, the game's liquid ripples) bent where the layer's
// thickness changes - a bead rises over the skin, its edges slope - by the surface gradient of its height (the liquid mask x
// 1 mm, a drop's alpha x 0.8 mm), differences a pixel's footprint apart (or 1/4096 of uv0) so a far bead's edge goes soft, not
// sparkling. For the highlight (s.skinPore): the skin under the clear layer is lit by its own facing. thickness: the game's
// liquid's in mm (KKSU_LiquidLayerAlbedo). uv0 and its, and the position's, screen derivatives taken in uniform control flow
float3 KKSU_SkinLiquidSurface(float3 n, float2 uv0, float2 dx, float2 dy, float3 dpdx, float3 dpdy, out float thickness)
{
	thickness = 0.0;
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
	// where the films cover the skin (their contact line, KKSU_SkinAtlasFilmCover; first, in uniform control flow: it takes
	// fwidth)
	float atlasCover = KKSU_SkinAtlasFilmCover(uv0).z;
	// x: [Skin] Liquid as a layer (the game's liquid), y: [Skin] Sweat drops as water (KKSU_DropsAlpha checks it)
	float fluidDepth = _KKSU_SkinLiquid.x > 0.5 ? KKSU_FLUID_DEPTH : 0.0;
	// 2026-11-03: the liquid simulation's films too (KKSU_AtlasFilmSurface). They had their own mirror-smooth lobe on the skin's
	// normal: a flat sheet with no rise and no edge, which read as a second picture laid over the skin (two layers)
	float atlasTexel;
	float3 atlasSurface = KKSU_AtlasFilmSurface(uv0, atlasTexel);
	bool atlas = atlasTexel > 0.0 && _KKSU_SkinLiquid.z > 0.5; // [Skin] Liquid layer with its surfaces (off: the flat sheet as before)
	if (fluidDepth <= 0.0 && (_KKSU_SkinLiquid.y < 0.5 || _KKSU_SweatDropsOn.x < 0.5) && !atlas)
		return n;
	// the milky layer's thickness (mm): the game's liquid and SkinEffects' semen
	thickness = (saturate(KKSU_LiquidMaskGrad(uv0, dx, dy)) * fluidDepth + KKSU_DropsAlpha(uv0, dx, dy).y * KKSU_FLUID_DEPTH) * 1000.0;
	// the films' rise over the skin and its slope (a cubic B-spline through the atlas's texels, KKSU_AtlasFilmSurface) - the film's own
	// surface: thicker in its middle, sloping down to its contact line at the edge
	// Only where the film is (x its coverage): the B-spline approximates, its height runs on a texel and a half past the contact
	// line, and there it bent the dry skin's own normal by the film's slope - a dark line along both edges of every streak a
	// run-off left (renders 20261104_*_semen_suite_trail2: skin debug view 12 tilted along the edges, the colour, view 13, not)
	float2 gradAtlas = atlas && atlasSurface.x > 2e-7 ? atlasSurface.yz * atlasCover : float2(0.0, 0.0);
	// any liquid within a few pixels (a coarse look first: the edge outside a bead slopes too)
	if (KKSU_LiquidHeight(uv0, dx * 8.0, dy * 8.0, fluidDepth) < 2e-6)
		return dot(gradAtlas, gradAtlas) > 0.0 ? KKSU_BumpByGradient(n, gradAtlas, dx, dy, dpdx, dpdy) : n;
	float s = max(max(length(dx), length(dy)), 1.0 / 4096.0);
	float2 ex = float2(s, 0.0), ey = float2(0.0, s);
	float hxp = KKSU_LiquidHeight(uv0 + ex, dx, dy, fluidDepth), hxn = KKSU_LiquidHeight(uv0 - ex, dx, dy, fluidDepth);
	float hyp = KKSU_LiquidHeight(uv0 + ey, dx, dy, fluidDepth), hyn = KKSU_LiquidHeight(uv0 - ey, dx, dy, fluidDepth);
	return KKSU_BumpByGradient(n, float2(hxp - hxn, hyp - hyn) / (2.0 * s) + gradAtlas, dx, dy, dpdx, dpdy);
#else
	return n;
#endif
}

// the colour of the game's liquid over the skin: a layer that scatters and absorbs (Kubelka-Munk, as computer graphics uses it
// for layered paint: Haase & Meyer, "Modeling Pigmented Materials for Realistic Image Synthesis", 1992). A slab d thick with
// scattering S and absorption K reflects R and lets T through; over the skin (albedo Rg) R + T^2 Rg / (1 - R Rg). A thin film is
// all but clear (the skin shows, a little paler), a thick bead whiter. Semen's, as rules/kksrt-default/body-fluids.yaml gives
// the coagulum (2026-11-03: real values, never chosen by look; estimates from its composition, docs/skin/
// 体液物性.md 2.6.3): sigma_s' 1.10 / 1.20 / 1.32 /mm since 2026-11-04 (chosen against the reference pictures: the
// top of the estimate's range, no human coagulum measured; 0.51 / 0.60 / 0.73 before), sigma_a 0.0003 / 0.0001 / 0.0008 /mm
// (below: S, K; R about 0.45 at 1 mm, 0.78 at 4 mm). 0.25 / 0.30 / 0.37 until 2026-11-03 rested on a misread source (a typo taken for a white
// reference), uncertain x/2.5 either way. The 2 /mm and 0.03 - 0.08 /mm it had before were chosen by look. A sweat drop is clear water (S 0): no colour of its own, the skin under
// it (KKSU_UnpaintDrops). Before: 0.7 of a flat grey-white (0.80 / 0.80 / 0.78) over the skin whatever its thickness, under a
// warm lamp and the camera's white balance a cold grey paint (2026-11-02)
// the Kubelka-Munk slab itself: KKSU_KubelkaMunkLayer (KKSULiquid.cginc, shared with the clothes and hair:
// cloth-wet); the liquid's optics per texel: KKSULiquidOptics.cginc
//
// The skin under a liquid (2026-11-03: the skin the semen lies on has to answer to optics' laws, maybe one reason the semen
// looked wrong). The skin's colour is as seen in air: its own surface (n 1.40) turns about half of the light coming back up out
// of it in again (its diffuse internal reflectance ri 0.53) before it gets out. Under a liquid of about its index (semen 1.344)
// that surface all but vanishes (ri 0.09): seen from inside the liquid the skin is lighter (KKSU_SkinGroundInLiquid). The
// liquid's surface to the air then turns back what the skin's did (ri 0.49 for the light coming up through the layer: the
// Kubelka-Munk layer's top, Saunderson's correction; KKSU_LiquidTopInterface), and between the two the turbid layer scatters
// and absorbs (Kubelka-Munk over that ground). Thin and clear it gives the skin's own colour back within a few percent (wet skin
// is not darker, only glossier); thick and turbid the skin's colour stays in it, saturated, under the layer's veil. Over the
// skin's colour as seen in air and without the liquid's surface the skin under semen went grey-white at once (4 mm of coagulum:
// saturation 0.09, here 0.19; 8 mm 0.03 for 0.11). The light the liquid's surface turns away on its way in (its diffuse Fresnel
// Fd, 0.07 for semen's 1.344) is counted here too: the film lobe's Fresnel in KKSU_ShadePhysical is taken at the view's angle
// (0.02 head-on) and alone left a thin film's skin about 5 % lighter than the dry skin round it - pale stains wherever the
// simulation left a film (renders 20261103_224928; wet skin is not lighter). ri: the diffuse Fresnel fit as Jensen et al. 2001 give
// it; through a boundary diffuse light keeps n^2 (1 - ri)^2 of itself (in and out)
// KKSU_SKIN_INDEX, KKSU_SKIN_RELIEF_UM, KKSU_DiffuseInternalReflectance, KKSU_LiquidTopInterface, KKSU_SkinGroundInLiquid,
// KKSU_SkinUnderLayer: KKSULiquidOptics.cginc (shared with the clothes and hair, and with LiquidSurface.shader)

// the skin under a liquid layer this thick (micrometres) with these Kubelka-Munk coefficients (per mm) and index; thinner than
// the skin's furrows it fades to the skin's own colour
float3 KKSU_SkinUnderLiquid(float3 skin, float micrometres, float3 S, float3 K, float nLiquid)
{
	if (!(micrometres > 0.1))
		return skin;
	if (_KKSU_SkinLiquid.z < 0.5) // [Skin] Liquid layer with its surfaces off: the layer over the skin's colour as seen in air
		return KKSU_KubelkaMunkLayer(skin, micrometres * 0.001, S, K);
	float3 R, T;
	KKSU_KubelkaMunkSlab(micrometres * 0.001, S, K, R, T);
	return lerp(skin, KKSU_SkinUnderLayer(skin, R, T, nLiquid), saturate(micrometres / KKSU_SKIN_RELIEF_UM));
}

float3 KKSU_LiquidLayerAlbedo(float3 skin, float thicknessMm)
{
	if (thicknessMm <= 1e-4)
		return skin;
	// per mm, semen's coagulum: sigma_s' 1.10 / 1.20 / 1.32 (2026-11-04, chosen against the reference pictures: the
	// top of the estimate's range, its spectrum flatter; 0.51 / 0.60 / 0.73 before), sigma_a 0.00034 / 0.00006 / 0.00076. Kubelka-Munk's
	// coefficients from them for diffuse light (its attenuation set equal to diffusion theory's): K = 2 sigma_a,
	// S = 3/4 sigma_s' - 1/4 sigma_a (S = sigma_s' counts a third too much scattering); as the liquid line's LiquidSurface.shader.
	// Its index 1.344 (body-fluids.yaml)
	return KKSU_SkinUnderLiquid(skin, thicknessMm * 1000.0, float3(0.8249, 0.9000, 0.9898), float3(0.00068, 0.00012, 0.00152), 1.344);
}

// the skin's colour under the turbid film: the liquid at this texel, its optics from the rule packs (KKSULiquidOptics.cginc,
// the same Kubelka-Munk coefficients the clothes and hair use; semen's coagulum while the bridge hands over none), with the
// skin's and the liquid's surfaces as above
float3 KKSU_SkinFilmAlbedo(float3 under, float2 uv0, float turbidMicrometres)
{
	if (!(turbidMicrometres > 0.1))
		return under;
	KKSULiquidOptics o = KKSU_TurbidOpticsAt(uv0);
	return KKSU_SkinUnderLiquid(under, turbidMicrometres, 0.75 * o.sigmaS - 0.25 * o.sigmaA, 2.0 * o.sigmaA, o.ior);
}

// KKS RT Bridge, stage 2 (the skin line): where on the skin a pixel is, from Koikatsu's own masks (KKSUSurface.skinRegion; the
// Forward pass and the irradiance pre-pass): x nails (the body's detail mask alpha is black there, when the body has a detail
// mask: the default black texture, 4 x 4, would make all of it nails), y lips (the face's lipstick overlay, its texture's
// alpha: the lips' shape; or the face's detail mask alpha black about the mouth, the game's own lip mask), z nipples and
// areolae (the body's nipple overlay, overtex1, as GetDiffuse blends it: the texture's alpha x the colour's; not overtex3: on
// the body it is the tan lines (uv3, all over the body), however KKPDiffuse.cginc names it; and only where the vertex colour
// (r) marks the breast, as GetDiffuse confines the nipple: elsewhere the lookup falls on one corner texel of the overlay. Debug
// view 3 under a warm room looks lavender all over, face included: the camera's white balance on the grey, not an areola,
// 20261101_212600), w liquid on the skin
float4 _DetailMask_TexelSize;

// the lips meet the skin gently (2026-11-03): the vermilion's colour, gloss and fuzz change over a millimetre or two,
// not at the masks' own edges (the face mask's black is cut hard on many cards). So the two lip masks are averaged over a disc
// of this radius on the skin: the centre and two rings of six (half and the whole radius, turned 30 degrees apart), each mask
// in its own texture coordinates, so many of them a millimetre (their screen derivatives over the surface's). Only in the
// mouth's window (the lips are there; elsewhere the masks as they are)
static const float KKSU_LipBorderMm = 1.2;

float KKSU_LipsSoft(Varyings i, float2 over1UV, float window, float sharp)
{
	float mmPixel = 500.0 * (length(ddx(i.posWS.xyz)) + length(ddy(i.posWS.xyz))); // millimetres a pixel (x and y averaged)
	float2 detailUV = i.uv0 * _DetailMask_ST.xy + _DetailMask_ST.zw;
	float2 g1x = ddx(over1UV), g1y = ddy(over1UV), g2x = ddx(detailUV), g2y = ddy(detailUV);
	float reach1 = 0.5 * (length(g1x) + length(g1y)) / max(mmPixel, 1e-4) * KKSU_LipBorderMm;
	float reach2 = 0.5 * (length(g2x) + length(g2y)) / max(mmPixel, 1e-4) * KKSU_LipBorderMm;
	bool detail = _DetailMask_TexelSize.z > 4.5;
	float soft = sharp;
	[branch]
	if (window > 0.0 && mmPixel > 0.0)
	{
		soft = 0.2 * sharp;
		[unroll]
		for (int k = 0; k < 12; k++)
		{
			float angle = k < 6 ? k * (UNITY_PI / 3.0) : (k - 6 + 0.5) * (UNITY_PI / 3.0);
			float2 dir = (k < 6 ? 0.5 : 1.0) * float2(cos(angle), sin(angle));
			float o = tex2Dgrad(_overtex1, over1UV + reach1 * dir, g1x, g1y).a;
			float d = detail ? saturate(1.0 - tex2Dgrad(_DetailMask, detailUV + reach2 * dir, g2x, g2y).a) * window : 0.0;
			soft += (0.8 / 12.0) * max(o, d);
		}
	}
	return saturate(soft);
}

// 2026-11-12: the face's mouth rectangle in its texture (SkinBodyMask.cs; z 0: not found)
float4 _KKSU_MouthRect;

float4 KKSU_SkinRegions(Varyings i, float detailAlpha, float liquid)
{
	bool isFace = _KKSU_IsFace > 0.5;
	// overtex1's coordinates as GetDiffuse (KKPDiffuse.cginc) reads them: the nipple on the body, the lipstick on the face
	float2 over1UV = KKSU_NippleUV(i);
	float over1 = tex2D(_overtex1, over1UV).a;
	float4 r;
	r.x = !isFace && _DetailMask_TexelSize.z > 4.5 ? saturate(1.0 - detailAlpha) : 0.0;
	// lips: the lipstick overlay, or where the face's detail mask alpha is black - the game's own lip mask, as on the body
	// the nails (KKPLighting.cginc: (1 - alpha) x _SpecularPowerNail, which on the face is lipGlossPower). A card without
	// lipstick had no lips at all: 庄方宜's lip gloss 2 did nothing, her lips shaded as skin under a highlight painted in
	// her face texture (20261102_122655, debug view 10). Kept to the mouth in the face's texture coordinates (the mouth near
	// v 0.29, KKSU_FaceOil), lest a mask black elsewhere turn skin into lips
	float2 faceUV = frac(i.uv0);
	float mouthWindow = (1.0 - smoothstep(0.10, 0.16, abs(faceUV.x - 0.5))) * smoothstep(0.19, 0.22, faceUV.y) *
	                    (1.0 - smoothstep(0.34, 0.37, faceUV.y));
	// 2026-11-12 (generality review K1): the mouth's own rectangle where the face mesh gave one (SkinBodyMask.cs: the vertices
	// round the game's mouth anchor), not the original face's fixed window; a third of its size over as a soft edge
	if (_KKSU_MouthRect.z > 0.0 && _KKSU_MouthRect.w > 0.0)
	{
		float2 q = abs(faceUV - _KKSU_MouthRect.xy) / _KKSU_MouthRect.zw;
		mouthWindow = (1.0 - smoothstep(1.0, 1.33, q.x)) * (1.0 - smoothstep(1.0, 1.33, q.y));
	}
	float detailLips = _DetailMask_TexelSize.z > 4.5 ? saturate(1.0 - detailAlpha) * mouthWindow : 0.0;
	r.y = isFace ? KKSU_LipsSoft(i, over1UV, mouthWindow, max(over1, detailLips)) : 0.0;
	r.z = !isFace ? over1 * saturate(_overcolor1.a) * saturate(i.color.x) : 0.0; // only where the vertex colour marks the breast, as GetDiffuse places the nipple
	r.w = liquid;
	return saturate(r);
}

#endif