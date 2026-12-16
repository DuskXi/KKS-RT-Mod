// KKS RT Bridge, the liquid line: the liquid itself on the picture (docs/liquid, the design, section 15). The native side
// splats the particles into two textures at a fraction of the screen (native/Liquid.hlsl LiquidSurface*): A the front's
// normal (octahedral), its distance from the camera (m) and the liquid's thickness along the view (mm); B whether lights
// 0 - 3 reach it (4 bits each), its liquid type and flags (1 liquid here, 2 lying on the surface behind it, 4 attached).
// This pass runs after the opaque pass (CameraEvent.BeforeForwardAlpha, HDR, before the bridge's exposure and tonemap):
// it upsamples the surface against the full-size depth, lights it with the bridge's own light (lights 0 - 3 as every
// KKSUnified shader does, their visibility from the light mask where the liquid lies on the surface behind it and from
// its own shadow rays elsewhere; the ray-traced indirect light and lights 4 - 15 by its normal), and composites a layer
// of the liquid's optics over the opaque picture: Fresnel (exact, the type's index), a GGX highlight, and the body as a
// Kubelka-Munk layer of its thickness (K = 2 sigma_a, S = sigma_s'): what it scatters back is lit like a diffuse surface
// of reflectance R. Liquid in the air shows the picture behind once through it (straight where the refracted ray leaves
// the liquid, scattered forward blurred); liquid lying on a surface (skin) is a layer over a reflecting ground: that
// surface's light crossed it twice, with the reflections between them (R + T^2 Rg / (1 - R Rg), Haase & Meyer 1992); on the
// skin with the skin's and the liquid's surfaces as the skin pass draws the films the liquid leaves (KKSU_SkinUnderLayer).
// It writes the liquid's depth, so the transparent things drawn after it (eyes, see-through parts) are hidden behind it.
// Rows: the surface's, the light mask's and the depth copy's follow the screen-space shadow mask (uv as KKSU_ScreenUVOf);
// _KKSU_LiquidFlip (C#) overrides _ProjectionParams.x if the picture comes out upside down.
Shader "KKSUnified/LiquidSurface"
{
    SubShader
    {
        Tags { "Queue" = "Transparent" }
        Pass
        {
            Cull Off ZWrite On ZTest Always
            Blend Off

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            #include "UnityCG.cginc"
            #include "../KKSUnified.cginc"

            Texture2D _KKSU_LiquidA;
            Texture2D _KKSU_LiquidB;
            float4 _KKSU_LiquidSize;         // the surface's width, height, 1 / width, 1 / height
            sampler2D _KKSU_LiquidGrab;      // the opaque picture
            float4x4 _KKSU_LiquidViewProj;   // the GPU projection * worldToCamera, as the native side has it (reversed Z)
            float4x4 _KKSU_LiquidInvViewProj;
            float4 _KKSU_LiquidCamera;       // xyz the camera, w 1: the surface's rows bottom-up (the bridge's detection)
            float4 _KKSU_LiquidForward;      // xyz the camera's forward, w the flip: 0 _ProjectionParams.x, 1 as it, -1 flipped
            // _KKSU_LiquidOptics[16] (per liquid type: absorption sigma_a rgb per mm, w index of refraction) and _KKSU_LiquidScatter[16]
            // (reduced scattering sigma_s' rgb per mm): declared by KKSULiquidOptics.cginc through KKSUnified.cginc in the skin-liquid
            // integration (the skin line, 2026-11-03); this material's own SetVectorArray still sets them by name
            float _KKSU_LiquidTerms;         // debug (LiquidSystem's LiquidSurfaceTerms): 0 all, else one term left out or alone
            float _KKSU_GlowScale;           // the room's glowing surfaces as its shader draws them (RoomStandard.shader)
            float _KKSU_LiquidShadow;        // 1: the liquid's shadow (LiquidShadowLeft; Liquid|Liquid shadow, off by default)
            float4 _KKSU_LiquidDebug[16];    // per liquid type: its debug colour (rgb, linear: the rule pack's debugColor)
            float4 _KKSU_SkinLiquid;         // the skin line's (SkinScattering.cs): z 1 the liquid layer with its surfaces

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 clip : TEXCOORD0;
            };

            // a triangle over the whole target
            v2f vert(uint id : SV_VertexID)
            {
                v2f o;
                float2 p = float2((id << 1) & 2, id & 2);
                o.pos = float4(p * 2.0 - 1.0, 0.5, 1.0);
                o.clip = o.pos.xy;
                return o;
            }

            float Flip()
            {
                return _KKSU_LiquidForward.w != 0.0 ? _KKSU_LiquidForward.w : _ProjectionParams.x;
            }

            // the native side's clip space x y for a point of the surface's uv (its rows as the depth copy's)
            float2 SurfaceNdc(float2 uv)
            {
                return float2(uv.x * 2.0 - 1.0, _KKSU_LiquidCamera.w > 0.5 ? uv.y * 2.0 - 1.0 : 1.0 - uv.y * 2.0);
            }

            float3 GpuToWorld(float2 ndc, float depth)
            {
                float4 w = mul(_KKSU_LiquidInvViewProj, float4(ndc, depth, 1.0));
                return w.xyz / w.w;
            }

            float3 OctDecode(float2 e)
            {
                float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
                if (n.z < 0.0)
                    n.xy = (1.0 - abs(n.yx)) * float2(n.x >= 0.0 ? 1.0 : -1.0, n.y >= 0.0 ? 1.0 : -1.0);
                return normalize(n);
            }

            // unpolarised Fresnel reflectance of a dielectric (eta = n2 / n1), exact
            float FresnelDielectric(float cosI, float eta)
            {
                float c = saturate(abs(cosI));
                float g2 = eta * eta - 1.0 + c * c;
                if (g2 <= 0.0)
                    return 1.0;
                float g = sqrt(g2);
                float a = (g - c) / (g + c);
                float b = (c * (g + c) - 1.0) / (c * (g - c) + 1.0);
                return saturate(0.5 * a * a * (1.0 + b * b));
            }

            float SmithG1(float x, float alpha2)
            {
                return 2.0 * x / (x + sqrt(alpha2 + (1.0 - alpha2) * x * x));
            }

            // (2026-11-18: the liquid in the air looked flat, with no sense of thickness) The liquid's shadow on
            // what lies behind it. The bridge's rays do not meet the liquid (it is no geometry of theirs), so a jet crossed the
            // lit belly and a glob stood on it with nothing under them: nothing said how far off the skin, how high. From a
            // point towards a light, 48 steps of 2.5 mm (12 cm: a jet a few centimetres over the belly under a low lamp; 4 mm
            // steps left a jet's shadow a row of separate blots), each at the liquid's surface texel there: within the liquid
            // along the view (its front, its thickness), its length counts - the liquid crossed on the way to the light, in
            // millimetres (at most the thickest met), and the liquid's type in y.
            // A light has a size: seen from the surface, liquid a distance s off that is narrower than the light looks from
            // there (spread: the light's angular width, radians) hides only its own share of it - a jet 5 cm over the skin
            // under a lamp a hand wide leaves a faint band, not a black line. Each piece counts by that share, its width taken
            // as its thickness (a jet's, a drop's: about as wide as thick).
            // airOnly: only liquid in the air (from a point of liquid lying on a surface: not that layer itself)
            float2 LiquidCrossed(float3 from, float3 toLight, float reach, float spread, float3 camera, bool airOnly)
            {
                const float stride = 0.0025;
                float crossed = 0.0, thickest = 0.0, type = 0.0;
                float before = length(from - camera);
                int2 last = int2(_KKSU_LiquidSize.xy) - 1;
                [loop]
                for (int k = 0; k < 48; k++)
                {
                    float along = (float(k) + 0.5) * stride;
                    if (along > reach)
                        break;
                    float3 q = from + toLight * along;
                    // (how far the step went along the view: the liquid's front and back are met within half of it, softly -
                    // in or out by a hard edge each step, a shadow came out in ribs across its length)
                    float dq = length(q - camera);
                    float edge = max(0.5 * abs(dq - before), 0.0003);
                    before = dq;
                    float4 c = mul(_KKSU_LiquidViewProj, float4(q, 1.0));
                    if (c.w < 0.01)
                        continue;
                    float2 ndc = c.xy / c.w;
                    float2 suv = float2(ndc.x * 0.5 + 0.5, _KKSU_LiquidCamera.w > 0.5 ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5);
                    if (suv.x < 0.0 || suv.y < 0.0 || suv.x > 1.0 || suv.y > 1.0)
                        continue;
                    int2 t = clamp(int2(suv * _KKSU_LiquidSize.xy), int2(0, 0), last);
                    float4 bk = _KKSU_LiquidB.Load(int3(t, 0));
                    uint fk = (uint)round(bk.a * 255.0);
                    if ((fk & 1u) == 0u || (airOnly && (fk & 2u) != 0u))
                        continue;
                    float4 ak = _KKSU_LiquidA.Load(int3(t, 0));
                    float inside = saturate((dq - ak.z + edge) / (2.0 * edge)) * saturate((ak.z + ak.w * 0.001 - dq + edge) / (2.0 * edge));
                    if (inside > 0.0)
                    {
                        float share = inside * ak.w / (ak.w + spread * along * 1000.0);
                        crossed += min(stride * 1000.0, ak.w) * share;
                        thickest = max(thickest, ak.w * share);
                        type = float((uint)round(bk.b * 255.0) & 15u) / 255.0;
                    }
                }
                return float2(min(crossed, thickest), type);
            }

            // the layer's diffuse transmittance (Kubelka-Munk, as frag's) for a liquid type and a thickness (mm)
            float3 LiquidThrough(uint type, float mm)
            {
                float3 sa = max(_KKSU_LiquidOptics[type].rgb, 0.0);
                float3 ss = max(0.75 * max(_KKSU_LiquidScatter[type].rgb, 0.0) - 0.25 * sa, 0.0);
                float3 aa = 1.0 + 2.0 * sa / max(ss, 1e-6);
                float3 bb = sqrt(max(aa * aa - 1.0, 0.0));
                float3 x = min(bb * ss * mm, 30.0);
                return saturate(ss > 1e-4 ? bb / (aa * sinh(x) + bb * cosh(x)) : exp(-2.0 * sa * mm));
            }

            // What the liquid's shadow leaves of the light at a point (1: all of it): each light's share of what reaches the
            // surface there (its own by the surface's normal with its visibility, beside the others' and the light around)
            // times what the liquid lets through - lights 0 - 3, and the direction most of lights 4 - 15 and the glowing
            // surfaces' light comes from (a lamp's shade: in such a room the only light that casts anything), by how much of it
            // comes from that one direction
            float3 LiquidShadowLeft(float3 at, float3 sn, float2 uv, float3 camera, bool airOnly)
            {
                float3 sv = normalize(camera - at);
                float3 sfrom = at + sn * 0.0005;
                // each light's part in what reaches the surface; only those with a tenth of it and more are followed
                float4 svis = KKSU_LightVisibility(uv);
                float3 saround;
                float3 manyDirS;
                float manyFacingS, manySingleS;
                float3 manyS = KKSU_ManyLightD(uv, manyDirS, manyFacingS, manySingleS) * saturate(manySingleS);
                if (dot(sn, manyDirS) <= 0.0)
                    manyS = float3(0.0, 0.0, 0.0);
                float3 total = max(KKSU_SampleIndirectN(uv, 1.0, sn, reflect(-sv, sn), saround), manyS);
                float3 parts[4] = { float3(0.0, 0.0, 0.0), float3(0.0, 0.0, 0.0), float3(0.0, 0.0, 0.0), float3(0.0, 0.0, 0.0) };
                float3 towards[4] = { float3(0.0, 1.0, 0.0), float3(0.0, 1.0, 0.0), float3(0.0, 1.0, 0.0), float3(0.0, 1.0, 0.0) };
                int every = (int)min(_KKSU_LightParams.x, 4.0);
                for (int tl = 0; tl < every; tl++)
                {
                    float3 toL;
                    float3 e = KKSU_LightAt(tl, sfrom, toL) * svis[tl] * saturate(dot(sn, toL));
                    total += e;
                    parts[tl] = e;
                    towards[tl] = toL;
                }
                float most = max(total.r, max(total.g, total.b));
                if (!(most > 0.0))
                    return float3(1.0, 1.0, 1.0);
                float3 kept = float3(0.0, 0.0, 0.0);
                for (int sl = 0; sl < every; sl++)
                {
                    if (max(parts[sl].r, max(parts[sl].g, parts[sl].b)) < 0.1 * most)
                        continue;
                    // (the light's width as seen from here: the sun's disc; a lamp taken as 10 cm across - the bridge knows each
                    // lamp's fixture but does not hand it to the shaders)
                    bool sun = _KKSU_LightPos[sl].w < 1.5;
                    float reachL = sun ? 1.0 : length(_KKSU_LightPos[sl].xyz - sfrom);
                    float2 crossed = LiquidCrossed(sfrom, towards[sl], reachL, sun ? 0.0093 : 0.1 / max(reachL, 0.1), camera, airOnly);
                    if (crossed.x > 0.0)
                        kept += parts[sl] * (1.0 - LiquidThrough(min((uint)round(crossed.y * 255.0), 15u), crossed.x));
                }
                if (max(manyS.r, max(manyS.g, manyS.b)) >= 0.1 * most)
                {
                    // (lights 4 - 15 and the glowing surfaces: as wide as their light is spread round its mean direction)
                    float2 crossed = LiquidCrossed(sfrom, manyDirS, 1.0, max(2.0 * sqrt(saturate(1.0 - manySingleS)), 0.1), camera, airOnly);
                    if (crossed.x > 0.0)
                        kept += manyS * (1.0 - LiquidThrough(min((uint)round(crossed.y * 255.0), 15u), crossed.x));
                }
                return saturate(1.0 - kept / max(total, 1e-6));
            }

            float4 frag(v2f i, out float depthOut : SV_Depth) : SV_Target
            {
                // this pixel's uv as the bridge's textures are read (KKSU_ScreenUVOf), and the opaque picture's
                float flip = Flip();
                float2 uv = float2(i.clip.x * 0.5 + 0.5, i.clip.y * flip * 0.5 + 0.5);
                float4 grabPos = ComputeGrabScreenPos(float4(i.clip, 0.0, 1.0));
                float2 grabUV = grabPos.xy / grabPos.w;

                // ---- the surface at full size: its four texels round this pixel, bilinear, each only where it is liquid
                // and nothing opaque stands in front of it here
                int2 last = int2(_KKSU_LiquidSize.xy) - 1;
                float2 p = uv * _KKSU_LiquidSize.xy - 0.5;
                int2 b = int2(floor(p));
                float2 f = p - float2(b);
                float3 camera = _KKSU_LiquidCamera.xyz;
                float sceneDistance = 1e9;
                float sceneEye = -1.0; // the opaque surface's view depth here (m; -1 unknown)
                float3 sceneAt = camera;
                if (_KKSU_LightMaskSize.x >= 1.0)
                {
                    int2 dlast = int2(_KKSU_LightMaskSize.xy) - 1;
                    // 2026-11-12: KKSU_SceneDepthRaw - the right place on a supersampled shot's depth too
                    float sceneDepth = KKSU_SceneDepthRaw(clamp(int2(uv * _KKSU_LightMaskSize.xy), int2(0, 0), dlast));
                    if (sceneDepth > 0.0)
                    {
                        float3 scenePos = GpuToWorld(SurfaceNdc(uv), sceneDepth);
                        sceneAt = scenePos;
                        sceneDistance = length(scenePos - camera);
                        sceneEye = dot(scenePos - camera, _KKSU_LiquidForward.xyz);
                    }
                }
                // How far behind what this pixel shows the liquid may lie and still be drawn: a centimetre where that is skin (a body
                // moves ahead of the liquid's snapshot by a frame or two, and the liquid on it must not blink out), 2 mm elsewhere.
                // A centimetre everywhere drew the liquid on her belly through the cloth band lying a few millimetres over it -
                // white speckles on the black band, coming and going as it rose with her breath (a live test, 2026-11-14).
                // Skin is what this pixel shows where the skin's pre-pass depth (it marks skin under cloth too) meets the scene's
                // within 2 mm and 0.2 % (the same mesh drawn twice): within 1 cm and 1 % a dress lying on the skin counted as
                // skin, and the drops on it took the covered skin's dim light - clear discs (2026-11-14, v60a)
                bool opaqueIsSkin = false;
                if (_KKSU_SkinSSS.x > 0.5)
                {
                    uint skinW0, skinH0;
                    _KKSU_SkinIrradiance.GetDimensions(skinW0, skinH0);
                    int2 skinPx0 = clamp(int2(grabUV * float2(skinW0, skinH0)), int2(0, 0), int2(max(skinW0, 1u), max(skinH0, 1u)) - 1);
                    float skinEye0 = _KKSU_SkinIrradiance.Load(int3(skinPx0, 0)).a;
                    opaqueIsSkin = skinEye0 > 0.0 && (sceneEye < 0.0 || abs(skinEye0 - sceneEye) < 0.002 + 0.002 * sceneEye);
                }
                float behindTolerance = opaqueIsSkin ? 0.01 : 0.002;
                float4 a = float4(0.0, 0.0, 0.0, 0.0);
                float3 normals = float3(0.0, 0.0, 0.0); // the texels' normals decoded, then averaged
                float weights = 0.0;
                float4 nearestB = float4(0.0, 0.0, 0.0, 0.0);
                float best = -1.0;
                float3 glowSeen = float3(0.0, 0.0, 0.0); // what its mirror ray met that glows (LiquidSurfaceShade), the texels' mean
                float dryWeights = 0.0;
                [unroll]
                for (int k = 0; k < 4; k++)
                {
                    int2 t = clamp(b + int2(k & 1, k >> 1), int2(0, 0), last);
                    float w = ((k & 1) != 0 ? f.x : 1.0 - f.x) * ((k >> 1) != 0 ? f.y : 1.0 - f.y);
                    float4 bk = _KKSU_LiquidB.Load(int3(t, 0));
                    uint flags = (uint)round(bk.a * 255.0);
                    if ((flags & 1u) == 0u)
                    {
                        dryWeights += w; // (no liquid there: its thickness runs out towards it, below)
                        continue;
                    }
                    float4 ak = _KKSU_LiquidA.Load(int3(t, 0));
                    if (ak.z > sceneDistance + behindTolerance)
                        continue; // behind what this pixel shows
                    a += ak * w;
                    normals += OctDecode(ak.xy) * w;
                    uint glowLevel = (uint)round(bk.g * 255.0);
                    if (glowLevel > 0u)
                    {
                        float shareR = float((uint)round(bk.r * 255.0) >> 4) / 15.0, shareG = float((uint)round(bk.b * 255.0) >> 4) / 15.0;
                        glowSeen += float3(shareR, shareG, max(1.0 - shareR - shareG, 0.0)) * exp2((float(glowLevel) - 1.0) / 254.0 * 16.0 - 8.0) * w;
                    }
                    weights += w;
                    if (w > best)
                    {
                        best = w;
                        nearestB = bk;
                    }
                }
                if (weights < 0.03)
                {
                    // no liquid here: its shadow on what this pixel shows (LiquidShadowLeft; the surface's normal the depth's)
                    if (!(sceneDistance < 1e8) || _KKSU_Unified.x < 0.5 || _KKSU_LiquidShadow < 0.5)
                        discard;
                    // (the surface's normal from the depth's texels round this one, the nearer neighbour on each axis: this pixel's
                    // own derivatives see one depth texel, a surface facing the eye wherever the depth is coarser than the picture)
                    float3 sv = normalize(camera - sceneAt);
                    int2 dsize = int2(_KKSU_LightMaskSize.xy);
                    int2 dt = clamp(int2(uv * _KKSU_LightMaskSize.xy), int2(1, 1), dsize - 2);
                    float3 sides[4];
                    [unroll]
                    for (int sk = 0; sk < 4; sk++)
                    {
                        int2 nt = dt + (sk == 0 ? int2(1, 0) : sk == 1 ? int2(-1, 0) : sk == 2 ? int2(0, 1) : int2(0, -1));
                        float nd = KKSU_SceneDepthRaw(nt);
                        float2 nuv = (float2(nt) + 0.5) / _KKSU_LightMaskSize.xy;
                        sides[sk] = nd > 0.0 ? GpuToWorld(SurfaceNdc(nuv), nd) : sceneAt;
                    }
                    float3 centre = GpuToWorld(SurfaceNdc((float2(dt) + 0.5) / _KKSU_LightMaskSize.xy), max(KKSU_SceneDepthRaw(dt), 1e-9));
                    float3 ax = dot(sides[0] - centre, sides[0] - centre) < dot(sides[1] - centre, sides[1] - centre) ? sides[0] - centre : centre - sides[1];
                    float3 ay = dot(sides[2] - centre, sides[2] - centre) < dot(sides[3] - centre, sides[3] - centre) ? sides[2] - centre : centre - sides[3];
                    float3 sn = cross(ay, ax);
                    sn = dot(sn, sn) > 1e-20 ? normalize(sn) : sv;
                    if (dot(sn, sv) < 0.0)
                        sn = -sn;
                    float3 left = LiquidShadowLeft(sceneAt, sn, uv, camera, false);
                    if (min(left.r, min(left.g, left.b)) > 0.995)
                        discard;
                    float4 sclip = mul(_KKSU_LiquidViewProj, float4(sceneAt, 1.0));
                    depthOut = saturate(sclip.z / sclip.w);
                    return float4(tex2Dlod(_KKSU_LiquidGrab, float4(grabUV, 0.0, 0.0)).rgb * left, 1.0);
                }
                // (2026-12-14: the liquid's outlines showed as squares) The surface is half
                // the picture's size; a pixel with under half its four texels' weight in liquid drew none and one with more
                // drew it at full thickness - every outline in steps of two pixels, every drop at a distance a few squares.
                // The thickness is the texels' with none where there is no liquid: it runs out between the texels, and the
                // outline (a layer's fading gloss and body, a body's end in the air) is a line of the picture's own
                float thin = weights / max(weights + dryWeights, 1e-6);
                a /= weights;
                a.w *= thin;

                // ---- where it is, and what it is
                float3 ray = normalize(GpuToWorld(SurfaceNdc(uv), 1.0) - camera);
                float3 position = camera + ray * a.z;
                // the normal: the four texels' own, averaged and normalised (their octahedral codes averaged, as before, decoded
                // to a normal of none of them where they differ - along every outline, where the rim turns: single dark pixels
                // along every glob's and film's edge, 2026-11-14); none left (opposite ones): facing the eye
                float3 v = -ray;
                float3 n = dot(normals, normals) > 1e-6 ? normalize(normals) : v;
                if (dot(n, v) < 0.0)
                    n = -n;
                float thickness = max(a.w, 0.0); // mm
                uint type = (uint)round(nearestB.b * 255.0) & 15u;
                uint flags = (uint)round(nearestB.a * 255.0);
                uint reach = (uint)round(nearestB.r * 255.0) & 15u; // lights 0 - 3, a bit each
                // (2026-12-15) the mirror's cone is eight rays a texel, turned per texel: over the four texels of a pixel its
                // grain showed (a window's picture in white specks). The mean over the texels round it instead - a tent four
                // texels wide, the liquid's alone: the same cone, 128 rays
                {
                    float3 glowWide = float3(0.0, 0.0, 0.0);
                    float wideWeights = 0.0;
                    [unroll]
                    for (int gk = 0; gk < 16; gk++)
                    {
                        int2 go = int2(gk & 3, gk >> 2) - 1;
                        float2 gd = abs(float2(go) - f);
                        float gw = max(1.0 - gd.x * 0.5, 0.0) * max(1.0 - gd.y * 0.5, 0.0);
                        float4 gb = _KKSU_LiquidB.Load(int3(clamp(b + go, int2(0, 0), last), 0));
                        if (((uint)round(gb.a * 255.0) & 1u) == 0u)
                            continue;
                        wideWeights += gw;
                        uint gLevel = (uint)round(gb.g * 255.0);
                        if (gLevel > 0u)
                        {
                            float gR = float((uint)round(gb.r * 255.0) >> 4) / 15.0, gG = float((uint)round(gb.b * 255.0) >> 4) / 15.0;
                            glowWide += float3(gR, gG, max(1.0 - gR - gG, 0.0)) * exp2((float(gLevel) - 1.0) / 254.0 * 16.0 - 8.0) * gw;
                        }
                    }
                    glowSeen = glowWide / max(wideWeights, 1e-6);
                }
                // (2026-11-18: the liquid in the air looked as if its edges were feathered) a body in the air ends where
                // its thickness (the particles' kernels: running out softly past its side) falls to the level the native side
                // names (flags bits 3 - 7, steps of 0.05 mm; LiquidSurfaceResolve), and inside is sqrt(T^2 - c^2) thick: a round
                // body's chord, steep at its side. Taken here, between the surface's texels, the end is a line of this picture
                float end = float((flags >> 3) & 31u) * 0.05;
                if (end > 0.0)
                {
                    if (thickness <= end)
                        discard;
                    thickness = sqrt(thickness * thickness - end * end);
                }
                float3 sigmaA = max(_KKSU_LiquidOptics[type].rgb, 0.0);
                float eta = max(_KKSU_LiquidOptics[type].w, 1.0);
                // the normal of the opaque surface behind it (the depth's own slope here; none: the liquid's), for the light of
                // liquid lying on skin (below: its own shape against the skin's)
                float3 sceneDx = ddx(sceneAt), sceneDy = ddy(sceneAt);
                float3 nScene = cross(sceneDy, sceneDx);
                bool sceneFlat = sceneDistance < 1e8 && dot(nScene, nScene) > 1e-20 &&
                                 max(dot(sceneDx, sceneDx), dot(sceneDy, sceneDy)) < 0.01 * 0.01;
                nScene = sceneFlat ? normalize(nScene) : n;
                if (dot(nScene, v) < 0.0)
                    nScene = -nScene;
                // (2026-12-14, the stills: no light let through, the liquid going towards pure white) The thickness
                // here is along the ray; a layer lying on a surface scatters back and lets through by its thickness ACROSS
                // itself (Kubelka-Munk's slab: diffuse light, whatever the eye's angle) - seen at a slant along her belly
                // the layer was taken two, three times as thick as it lies, and came out white and opaque. Across: the ray's
                // thickness by the cosine between the ray and the surface it lies on. Only what crosses it unscattered goes by
                // the ray's own path (`straight` below). In the air its thickness along the ray is its body's chord: as it is
                float lyingHere = sceneDistance < 1e8
                                      ? saturate(1.0 - (sceneDistance - a.z - thickness * 0.001) / max(thickness * 0.001, 0.002)) : 0.0;
                float layer = thickness * lerp(1.0, clamp(dot(nScene, v), 0.3, 1.0), lyingHere);
                // (2026-12-14: from further off it looked like dripped wax; the terms from there: highlights and
                // mirrored surroundings black all over, the normals one flat colour a drop) Liquid lying on a surface is
                // splatted at that surface's own depth (its thickness beside it), so the normals made of the depth were the
                // skin's: a drop a flat disc, a pool's rim no slope - nothing but an even diffuse white. Its own surface is
                // the ground's raised by its height across (h): n = N - grad h along the ground, the height's differences over
                // the surface's texels either side (no liquid: none), no steeper than the contact angle's side (65 degrees)
                float ownSpread = 0.0; // how far its own surface's slope turns over one of its texels, squared (below)
                if (lyingHere > 0.0 && sceneFlat)
                {
                    int2 tc = clamp(b + int2(f.x > 0.5 ? 1 : 0, f.y > 0.5 ? 1 : 0), int2(0, 0), last);
                    float hs[4];
                    [unroll]
                    for (int hk = 0; hk < 4; hk++)
                    {
                        int2 ht = clamp(tc + (hk == 0 ? int2(1, 0) : hk == 1 ? int2(-1, 0) : hk == 2 ? int2(0, 1) : int2(0, -1)), int2(0, 0), last);
                        bool wet = ((uint)round(_KKSU_LiquidB.Load(int3(ht, 0)).a * 255.0) & 1u) != 0u;
                        float4 ha = _KKSU_LiquidA.Load(int3(ht, 0));
                        hs[hk] = wet && ha.z <= sceneDistance + behindTolerance ? max(ha.w, 0.0) : 0.0;
                    }
                    float across = clamp(dot(nScene, v), 0.3, 1.0) * 0.001; // (mm along the ray -> m across the layer)
                    float2 texelPx = _ScreenParams.xy / float2(last + 1);
                    float3 px = sceneDx * texelPx.x, py = sceneDy * texelPx.y;
                    float hx = 0.5 * (hs[0] - hs[1]) * across, hy = 0.5 * (hs[2] - hs[3]) * across;
                    float det = dot(nScene, cross(px, py));
                    if (abs(det) > 1e-20)
                    {
                        float3 slope = (hx * cross(py, nScene) + hy * cross(nScene, px)) / det;
                        float steep = length(slope);
                        slope *= min(steep, 2.14) / max(steep, 1e-6);
                        // (2026-12-14, liquid filling the folds between her legs, seen from 1.2 m: facets of every colour in
                        // the normals, grey blocks in the picture) deeper than the capillary length (2.7 mm) its top is levelled
                        // by its weight and tension, and its thickness' differences are the ground's shape under it, not its
                        // own: the slope fades out from one capillary length to two
                        slope *= saturate(2.0 - max(a.w, 0.0) * across * 1000.0 / 2.7);
                        // (2026-12-15, the highlights' flicker: of the highlights' bright pixels 45 % changed from one frame
                        // of the 60 fps clips to the next) This slope is one value a surface texel, two pixels of the picture,
                        // and a drop's dome a few texels across turns by tens of degrees from one to the next: a lamp's
                        // highlight (a lobe some degrees wide) fell between two texels' normals or on one, by where the texels
                        // lay under the breathing skin. How far the slope turns over a texel - the height's second
                        // differences - is the spread of normals inside it, and widens the lobe as the pixel's own does below
                        // (Kaplanyan & Hill 2016): the highlight the dome's whole turn gathers, the same wherever the texels lie
                        {
                            float4 hcA = _KKSU_LiquidA.Load(int3(tc, 0));
                            bool hcWet = ((uint)round(_KKSU_LiquidB.Load(int3(tc, 0)).a * 255.0) & 1u) != 0u;
                            float hc = hcWet && hcA.z <= sceneDistance + behindTolerance ? max(hcA.w, 0.0) : 0.0;
                            float turnX = (hs[0] + hs[1] - 2.0 * hc) * across / max(length(px), 1e-7);
                            float turnY = (hs[2] + hs[3] - 2.0 * hc) * across / max(length(py), 1e-7);
                            ownSpread = (turnX * turnX + turnY * turnY) * saturate(2.0 - max(a.w, 0.0) * across * 1000.0 / 2.7) * lyingHere;
                        }
                        // (and there the ground under it is not its shape either: nScene is the depth's slope a pixel, one
                        // flat face a triangle and every hair over it - grey facets all over the liquid in her folds, renders
                        // 20261214_074725. A deep layer keeps the surface's own filtered normal, smooth over the ground's relief)
                        float deep = saturate(max(a.w, 0.0) * across * 1000.0 / 2.7 - 1.0);
                        float3 own = normalize(lerp(nScene, n, deep) - slope);
                        if (dot(own, v) < 0.05) // (a side turned from the eye is not seen: its outline)
                            own = normalize(own + (0.05 - dot(own, v)) * v);
                        n = normalize(lerp(n, own, lyingHere));
                    }
                }
                float3 sigmaS = max(_KKSU_LiquidScatter[type].rgb, 0.0);
                kksu_EyeDepth = max(dot(position - camera, _KKSU_LiquidForward.xyz), 0.0);

                // ---- skin debug view 15 (液体): only the liquid our engine handles, each liquid its own colour
                // (2026-11-03), whether in the air, on a body or on the floor: flat, emissive, opaque, no refraction or
                // scattering, the same on the picture whatever the exposure (the skin's half draws the films in the atlas)
                if (abs(_KKSU_SkinSSS.z - 15.0) < 0.5)
                {
                    float4 highlightClip = mul(_KKSU_LiquidViewProj, float4(position, 1.0));
                    depthOut = saturate(highlightClip.z / highlightClip.w);
                    return float4(max(_KKSU_LiquidDebug[type].rgb, 0.0) / KKSU_CameraExposure(), 1.0);
                }

                // ---- the light on it: lights 0 - 3 (their visibility: the light mask on the surface behind, its own rays
                // away from it), the ray-traced indirect light and lights 4 - 15 by its normal
                // (2026-11-18: liquid in the air came out dark grey, as particles apart in the air) Its own rays (the native
                // side's, every solid but hair cards in their way, the lamp left out by 5 cm) do not follow the bridge's rules for
                // what blocks which light (the key light passes the room or not by the map, glowing meshes block lamps only, a
                // lamp's fixture is left out by its own size): in a room they met its meshes for lights the picture round the
                // liquid shows reaching everything, and a jet crossing the lit belly had no light from lights 0 - 3 at all (debug
                // view 17: black). With a surface behind it within half a metre the liquid takes that surface's visibility, the
                // bridge's own answer a few centimetres on along the view; its own rays only against the open (the sky, a far wall)
                // (2026-12-14: in the air its own rays against the characters count too, with the surface's answer - liquid
                // hanging in the shadow between her thighs took the lit floor's light behind it)
                float4 reachOwn = float4(reach & 1u, (reach >> 1) & 1u, (reach >> 2) & 1u, (reach >> 3) & 1u);
                float4 visible = (flags & 2u) != 0u ? KKSU_LightVisibility(uv)
                                     : sceneDistance - a.z < 0.5 ? KKSU_LightVisibility(uv) * reachOwn : reachOwn;
                float nv = saturate(dot(n, v));
                float alpha = 0.03; // a liquid's surface: smooth
                float alpha2 = alpha * alpha;
                // (2026-12-13: the picture far from real; the highlights-only view next to black over a continuous surface) Its
                // normals turn within a pixel (a drop's dome 2 mm across is a few pixels): the mirror direction of one sample of
                // it meets a lamp or not, a dot here and there. The slope's spread over the pixel widens the lobe (Kaplanyan &
                // Hill 2016, "Filtering distributions of normals for shading antialiasing": alpha^2 + min(2 sigma^2, 0.18),
                // sigma^2 = 1/4 the squared change of the half-vector's slope over a pixel - here the normal's)
                float3 nDx = ddx(n), nDy = ddy(n);
                alpha2 = saturate(alpha2 + min(0.5 * (dot(nDx, nDx) + dot(nDy, nDy) + ownSpread), 0.18));
                float3 irradiance = float3(0.0, 0.0, 0.0);
                float3 highlight = float3(0.0, 0.0, 0.0);
                // and on its far side (the light that crosses a stream or a drop in the air to the eye: below)
                float3 irradianceBack = float3(0.0, 0.0, 0.0);
                // (2026-11-18: liquid in the air as particles apart, dark patches) A body in the air a few transport
                // lengths across (semen: 1 / sigma_s' under a millimetre, a jet 3 mm) is not a lit front and a dark back: the
                // light that enters it spreads inside and leaves all round. All that enters leaves (no absorption to speak of): a
                // thick body gives it back where it fell, E n.l (Lambert); a thin one all round, E / 4 at the least and more on
                // the lamp's side. Between them the cosine wrapped round the body, E (n.l + w) / (1 + w)^2 (the same light in
                // all, whatever w), by how much of the light crosses it: w = T = 1 / (1 + S d), the layer's transmittance
                // (Kubelka-Munk without absorption). The layer's R E n.l in front and T E on the far side alone left every
                // part of a jet turned from the lamp at the indirect light only: dark grey blotches along a white jet (renders
                // 20261118_*_c2)
                float3 bodyS = max(0.75 * sigmaS - 0.25 * sigmaA, 0.0);
                float bodyW = 1.0 / (1.0 + dot(bodyS, float3(1.0, 1.0, 1.0)) / 3.0 * layer);
                float3 irradianceRound = float3(0.0, 0.0, 0.0), irradianceRoundFar = float3(0.0, 0.0, 0.0);
                float3 irradianceScene = float3(0.0, 0.0, 0.0); // lights 0 - 3 on the surface behind it, by that surface's normal
                // how far its shape is resolved on the screen. The surface is splatted at half size and smoothed over two
                // particle spacings: a stream or a drop in the air only a few pixels across has every normal facing the eye, its
                // round section unknown, and a lamp at its side (n.l about 0) left it unlit - a 1.3 mm stream came out darker
                // than the wall behind it (renders 20261104_055419: its own light half the wall's). Unresolved, each light is
                // taken as a round body takes it, whatever its normals: the visible side's mean n.l, the Lambert sphere's phase
                // integral psi(a) = 2/3 (sin a + (pi - a) cos a) / pi (a the angle between the light and the eye seen from it:
                // 2/3 lit from behind the eye, 0.21 from the side, 0 from behind it), and its far side's psi(pi - a) for what
                // crosses it. Six pixels across and more: its own normals
                float pixelMetres = 2.0 * kksu_EyeDepth / max(length(_KKSU_LiquidViewProj[1].xyz) * _ScreenParams.y, 1e-6);
                float unresolved = (flags & 2u) == 0u ? saturate((6.0 - thickness * 0.001 / max(pixelMetres, 1e-9)) / 4.0) : 0.0;
                int lights = (int)min(_KKSU_LightParams.x, 4.0);
                for (int l = 0; l < lights; l++)
                {
                    float3 toLight;
                    float3 light = KKSU_LightAt(l, position, toLight) * visible[l];
                    float nl = saturate(dot(n, toLight));
                    float phase = acos(clamp(dot(toLight, v), -1.0, 1.0));
                    float psiFront = (2.0 / 3.0) * (sin(phase) + (UNITY_PI - phase) * cos(phase)) / UNITY_PI;
                    float psiBack = (2.0 / 3.0) * (sin(phase) - phase * cos(phase)) / UNITY_PI;
                    irradiance += light * lerp(nl, psiFront, unresolved);
                    irradianceScene += light * saturate(dot(nScene, toLight));
                    float roundNl = lerp(dot(n, toLight), (2.0 / 3.0) * dot(v, toLight), unresolved);
                    irradianceRound += light * max(roundNl + bodyW, 0.0) / ((1.0 + bodyW) * (1.0 + bodyW));
                    irradianceRoundFar += light * max(bodyW - roundNl, 0.0) / ((1.0 + bodyW) * (1.0 + bodyW)); // (its far side's)
                    irradianceBack += light * lerp(saturate(-dot(n, toLight)), psiBack, unresolved);
                    float3 h = normalize(toLight + v);
                    float nh = saturate(dot(n, h));
                    // (2026-12-15: the semen's look at night - no highlight at all under the room's paper lamp) The
                    // lamp's highlight was left to its shade's picture in the mirror wherever the mirror met the shade - and
                    // that picture is the colour the room draws the shade with (a display white, some tens of cd/m2), where
                    // a shade sending 3259 lm from 0.26 m2 is about 4000 cd/m2: a fortieth of that mirrored was nothing,
                    // and the bulb's own highlight was switched off beside it. The lamp's light is in the list at its
                    // measured strength: its highlight is that light's, over the shade's own size - a lamp is a shade
                    // some decimetres across, its image widens the lobe, alpha'^2 = alpha^2 + (t / 2)^2, t its angular
                    // radius, the energy kept (as the skin's highlight of it, KKSUnified.cginc; Karis 2013's widening).
                    // The drawn shade stays in the mirror beside it: next to nothing against the lamp's own light
                    float lampAlpha2 = alpha2;
                    if (_KKSU_LightSize[l] > 0.0 && _KKSU_LightPos[l].w > 1.5)
                    {
                        float3 lampAt = _KKSU_LightPos[l].xyz - position;
                        lampAlpha2 = saturate(alpha2 + 0.25 * _KKSU_LightSize[l] * _KKSU_LightSize[l] / max(dot(lampAt, lampAt), 0.01));
                    }
                    float d = lampAlpha2 / (UNITY_PI * (nh * nh * (lampAlpha2 - 1.0) + 1.0) * (nh * nh * (lampAlpha2 - 1.0) + 1.0));
                    float g = SmithG1(nl, lampAlpha2) * SmithG1(max(nv, 1e-3), lampAlpha2);
                    // the bridge's light units are pi x radiance, as diffuse = albedo x light x n.l
                    highlight += light * (UNITY_PI * d * g * FresnelDielectric(dot(v, h), eta) / (4.0 * max(nv, 1e-3)));
                }
                // lights 4 - 15 and the glowing surfaces (a lamp's shade, a sunlit shoji: the bridge traces them per half-size
                // texel, KKSU_ManyLightD): their highlight too, as the room's own shader takes it (RoomStandard.shader 0.10.53).
                // The light arriving round its mean direction as a von Mises-Fisher lobe fitted to how much of it comes from that
                // direction (kappa = r (3 - r^2) / (1 - r^2)), convolved with GGX near its peak: alpha'^2 = alpha^2 + 1 / kappa
                // (for a small disc of angular radius t, alpha' = t / 2, Karis 2013's sphere-light widening). A lamp's glowing
                // shade then shows on a smooth liquid as a bright patch of its own size; with lights 0 - 3 alone, points, a bead
                // caught the lamp as one tiny dot or not at all (renders 20261104_*_orbit1: the skin round it shone, the bead not)
                float3 manyDir;
                float manyFacing, manySingle;
                float3 many = KKSU_ManyLightD(uv, manyDir, manyFacing, manySingle);
                if (max(many.r, max(many.g, many.b)) > 0.0)
                {
                    float spreadR = saturate(manySingle);
                    float kappa = spreadR * (3.0 - spreadR * spreadR) / max(1.0 - spreadR * spreadR, 1e-4);
                    float alphaWide2 = alpha2 + 1.0 / max(kappa, 1e-4);
                    float nlMany = saturate(dot(n, manyDir));
                    float3 hMany = normalize(manyDir + v);
                    float nhMany = saturate(dot(n, hMany));
                    float dMany = alphaWide2 / (UNITY_PI * (nhMany * nhMany * (alphaWide2 - 1.0) + 1.0) * (nhMany * nhMany * (alphaWide2 - 1.0) + 1.0));
                    float gMany = SmithG1(nlMany, alphaWide2) * SmithG1(max(nv, 1e-3), alphaWide2);
                    highlight += many / max(manyFacing, 0.33) *
                                 (UNITY_PI * dMany * gMany * FresnelDielectric(dot(v, hMany), eta) / (4.0 * max(nv, 1e-3)));
                }
                float3 aroundR;
                float3 r = reflect(ray, n);
                float3 irradianceLights = irradiance; // skin debug view 17 (below)
                irradiance += KKSU_SampleIndirectN(uv, 1.0, n, r, aroundR);
                float scale = _KKSU_Unified.y > 0.0 ? _KKSU_Unified.y : 1.0;

                // ---- the body: a Kubelka-Munk layer of its thickness over what is behind it. Its coefficients for diffuse
                // light from the transport ones (van Gemert & Star 1987, matching diffusion theory's attenuation
                // sqrt(3 sigma_a (sigma_a + sigma_s')) = sqrt(K (K + 2 S))): K = 2 sigma_a, S = 3/4 sigma_s' - 1/4 sigma_a
                // (S = sigma_s' made it scatter a third too much)
                float3 kk = 2.0 * sigmaA, ss = max(0.75 * sigmaS - 0.25 * sigmaA, 0.0);
                float3 aa = 1.0 + kk / max(ss, 1e-6);
                float3 bb = sqrt(max(aa * aa - 1.0, 0.0));
                float3 x = bb * ss * layer;
                float3 sh = sinh(min(x, 30.0)), ch = cosh(min(x, 30.0));
                float3 den = aa * sh + bb * ch;
                float3 reflectance = ss > 1e-4 ? sh / den : 0.0;
                float3 transmittance = ss > 1e-4 ? bb / den : exp(-kk * layer);
                // what crosses it unscattered falls with the whole extinction, sigma_a + sigma_s with sigma_s = sigma_s' / (1 - g)
                // (sigma_s' is the diffuse light's; with it the 1 minute gel, g 0.84, let 55 % of the picture behind through a
                // 2 mm layer sharp where 2 % crosses it unscattered)
                float anisotropy = clamp(_KKSU_LiquidScatter[type].w, 0.0, 0.99);
                float3 straight = exp(-(sigmaA + sigmaS / (1.0 - anisotropy)) * thickness);
                // the picture behind: where the refracted ray leaves the liquid (only its first surface: a screen-space
                // approximation; a thin layer on skin hardly moves it, a stream bends what is behind it)
                float3 refracted = refract(ray, n, 1.0 / eta);
                float3 exitPoint = position + (dot(refracted, refracted) > 0.0 ? refracted : ray) * (thickness * 0.001);
                float4 c0 = mul(_KKSU_LiquidViewProj, float4(position, 1.0));
                float4 c1 = mul(_KKSU_LiquidViewProj, float4(exitPoint, 1.0));
                uint terms = (uint)round(_KKSU_LiquidTerms);
                float2 shift = terms == 1u ? float2(0.0, 0.0) : c1.xy / max(c1.w, 1e-6) - c0.xy / max(c0.w, 1e-6);
                shift.y *= flip; // the native projection does not flip; the target's may
                // (2026-12-13: a glass lens's edge round a raised heap) Only what crosses it unscattered shows a
                // refracted picture; a millimetre of semen lets 7 % through so, and the rest of `behind` below is the ground's
                // colour under it. Bent by a steep normal over a ray-long thickness the sample left the skin for the dark
                // sofa beside her, and that was taken as the skin's colour under the liquid: dark slivers along the heap
                shift *= max(straight.r, max(straight.g, straight.b));
                float4 behindPos = ComputeGrabScreenPos(float4(i.clip + shift, 0.0, 1.0));
                float3 behind = tex2D(_KKSU_LiquidGrab, behindPos.xy / behindPos.w).rgb;
                // what the layer scatters forward: the picture behind, blurred over about the layer's thickness
                float2 blur = float2(0.002, 0.002) * saturate(thickness);
                float3 diffuse = 0.25 * (tex2D(_KKSU_LiquidGrab, grabUV + float2(blur.x, blur.y)).rgb + tex2D(_KKSU_LiquidGrab, grabUV + float2(-blur.x, blur.y)).rgb +
                                         tex2D(_KKSU_LiquidGrab, grabUV + float2(blur.x, -blur.y)).rgb + tex2D(_KKSU_LiquidGrab, grabUV - blur).rgb);
                // whether the surface behind is skin: the skin's pre-pass marks its pixels with their view depth (a of
                // _KKSU_SkinIrradiance, 0 elsewhere; drawn upright like the opaque picture, so read at the picture's uv), and it
                // has to be the opaque surface here (not skin hidden behind it)
                bool onSkin = false, skinMarked = false;
                float3 skinLight = float3(0.0, 0.0, 0.0); // the light the skin there gets, as its own pass shades it (exposed)
                float3 skinGround = float3(-1.0, -1.0, -1.0); // skin debug view 16: the skin's colour as read off the picture under it
                // read wherever the opaque surface here is skin, the liquid lying on it or not (below: the light of liquid near it)
                if (_KKSU_SkinSSS.x > 0.5)
                {
                    uint skinW, skinH;
                    _KKSU_SkinIrradiance.GetDimensions(skinW, skinH);
                    int2 skinPx = clamp(int2(grabUV * float2(skinW, skinH)), int2(0, 0), int2(max(skinW, 1u), max(skinH, 1u)) - 1);
                    float4 skinHere = _KKSU_SkinIrradiance.Load(int3(skinPx, 0));
                    float skinEye = skinHere.a;
                    skinMarked = skinEye > 0.0 && (sceneEye < 0.0 || abs(skinEye - sceneEye) < 0.002 + 0.002 * sceneEye);
                    onSkin = skinMarked && (flags & 2u) != 0u;
                    skinLight = all(isfinite(skinHere.rgb)) ? max(skinHere.rgb, 0.0) : float3(0.0, 0.0, 0.0);
                    // and the light around it gets (the traced indirect light, the emitters, lights 4 - 15; scattered): the skin pass
                    // adds both (KKSUnified.cginc: skinLight and aroundScattered). With the lights' part alone, beads where the
                    // skin is lit mostly by the light around (a thigh at night) came out black (renders 20261104_045835)
                    bool aroundSpread = false;
                    uint aroundW, aroundH;
                    _KKSU_SkinAround.GetDimensions(aroundW, aroundH);
                    if (_KKSU_SkinLook.y > 0.5 && aroundW > 0u)
                    {
                        int2 aroundPx = clamp(int2(grabUV * float2(aroundW, aroundH)), int2(0, 0), int2(aroundW, aroundH) - 1);
                        float4 aroundHere = _KKSU_SkinAround.Load(int3(aroundPx, 0));
                        if (aroundHere.a > 0.0 && all(isfinite(aroundHere.rgb)))
                        {
                            skinLight += max(aroundHere.rgb, 0.0);
                            aroundSpread = true;
                        }
                    }
                    // not spread: the skin pass takes the traced light around per pixel (KKSU_SkinAroundAt), here by the liquid's normal
                    if (!aroundSpread)
                    {
                        float3 aroundMirror;
                        skinLight += max(KKSU_SampleIndirectN(uv, 1.0, n, n, aroundMirror) * _KKSU_GI.x, 0.0) * KKSU_UnifiedExposure();
                    }
                }
                // The light of liquid near the skin, not lying on it by the native side's test (a centimetre past its own thickness
                // from the opaque surface along the ray): never darker than the skin's own light there, near it, fading to the
                // liquid's own estimate over 3 cm more. A hard switch between the two left a glob over moving skin - the skin a
                // frame ahead of the snapshot - dark grey for a frame: its own estimate by its normal falls short of the skin's
                // light (no light scattered under the skin, no spread light around), as on 11-04 ("like dripped wax") and the
                // grey caps (2026-11-14, render16's thrusting burst)
                float gap = sceneDistance < 1e8 ? sceneDistance - a.z : 1e9;
                float nearSurface = saturate(1.0 - (gap - (0.01 + thickness * 0.001)) / 0.03);
                float nearSkin = skinMarked ? nearSurface : 0.0;
                // and near any surface no darker than that surface shows itself: an albedo is at most 1, so the light reaching
                // it is at least what it sends back (the picture behind, blurred). On hair a thick glob's own estimate went to
                // next to nothing - its shadow rays met the strands round it - and drew a black smudge over her head (a
                // live test, 2026-11-14, after the facial)
                float3 litOwn = max(irradiance * scale, max(skinLight * nearSkin, diffuse * nearSurface));
                // liquid lying on a surface in the shadow of liquid in the air (a jet over the pool it lands in)
                if ((flags & 2u) != 0u && _KKSU_Unified.x > 0.5 && _KKSU_LiquidShadow > 0.5)
                {
                    float3 shade = LiquidShadowLeft(position, n, uv, camera, true);
                    skinLight *= shade;
                    litOwn *= shade;
                }
                // ---- (2026-12-13: whether the liquid is in the air decides its shape and how it joins, not its optics:
                // those depend on the liquid's state and its geometry alone) ONE body for all of it. Three formulas stood here -
                // lying on skin, lying on another surface, in the air - chosen by the native side's flag: the same liquid changed
                // its look as the flag flipped (a haze / a white thing, switching as she breathed). Now:
                //   body = Rtop E_own                          what the layer scatters back, lit on its own surface by its normal
                //        + (1 - c) [straight behind + (T - straight) (diffuse + E_far)]     what is behind, seen through it once
                //        + c E_ground G                         the ground it lies on, lit through it, with the reflections between
                // c: the geometry - how much of the ground's light has to cross the liquid (1 touching it, 0 from a thickness away)
                // E_own: where skin is behind, the skin pass's light there times how the liquid's normal takes the lights against
                // the skin's (shapeLight); elsewhere its own estimate round the body, never under what the surface near it shows
                float3 aroundOwn = max(irradiance - irradianceLights, 0.0);
                float shapeLight = dot(irradianceLights + aroundOwn, float3(0.2126, 0.7152, 0.0722)) /
                                   max(dot(irradianceScene + aroundOwn, float3(0.2126, 0.7152, 0.0722)), 1e-5);
                shapeLight = clamp(shapeLight, 0.5, 2.0);
                // (2026-12-14: her flank seen edge-on - grey blotches all over the liquid there) seen at a slant the layer's
                // normals are the depth's differences across a few texels of a surface running away from the eye: noise, and
                // the light by them with it. Its own shape counts where the eye sees it (as `unresolved` for a thin stream)
                shapeLight = lerp(1.0, shapeLight, saturate(3.0 * dot(nScene, v) - 0.5));
                float3 unusedR;
                float3 across = float3(0.0, 1.0, 0.0) - n * n.y;
                across = dot(across, across) > 1e-4 ? normalize(across) : float3(1.0, 0.0, 0.0);
                float3 aroundMean = 0.25 * (aroundOwn + KKSU_SampleIndirectN(uv, 1.0, -n, r, unusedR)) +
                                    0.5 * KKSU_SampleIndirectN(uv, 1.0, across, r, unusedR);
                float3 aroundRound = lerp(aroundOwn, aroundMean, 2.0 * bodyW / (1.0 + bodyW));
                float3 litAir = max((aroundRound + irradianceRound) * scale, max(skinLight * nearSkin, diffuse * nearSurface));
                bool skinLit = skinMarked && dot(skinLight, float3(1.0, 1.0, 1.0)) > 0.0;
                float3 litGround = skinLit ? skinLight : litOwn;
                float3 litTop = lerp(litAir, skinLit ? skinLight * shapeLight : litAir, nearSurface);
                float clearance = gap - thickness * 0.001;
                float contact = sceneDistance < 1e8 ? saturate(1.0 - clearance / max(thickness * 0.001, 0.002)) : 0.0;
                float3 sharp = saturate(straight * straight / max(transmittance * transmittance, 1e-12));
                float3 backOnly, through;
                if (skinMarked && _KKSU_SkinLiquid.z > 0.5)
                {
                    // skin under it: the skin's own interface inside the liquid (KKSU_SkinUnderLayer; Skin/KKPNormals.cginc
                    // draws the films with the same)
                    skinGround = saturate(behind / max(litGround, 1e-4));
                    backOnly = KKSU_SkinUnderLayer(float3(0.0, 0.0, 0.0), reflectance, transmittance, eta);
                    float3 seenSharp = KKSU_SkinUnderLayer(saturate(behind / max(litGround, 1e-4)), reflectance, transmittance, eta);
                    float3 seenBlur = KKSU_SkinUnderLayer(saturate(diffuse / max(litGround, 1e-4)), reflectance, transmittance, eta);
                    through = litGround * max(lerp(seenBlur, seenSharp, sharp) - backOnly, 0.0);
                }
                else
                {
                    // another surface: Kubelka-Munk over a reflecting ground, T^2 Rg / (1 - R Rg) (Haase & Meyer 1992)
                    backOnly = reflectance;
                    float3 ground = saturate(behind / max(litGround, 1e-4));
                    through = (behind * sharp + diffuse * (1.0 - sharp)) * transmittance * transmittance / max(1.0 - reflectance * ground, 1e-3);
                }
                float3 once = straight * behind + max(transmittance - straight, 0.0) * (diffuse + irradianceRoundFar * scale);
                float3 body = backOnly * litTop + lerp(once, through, contact);
                // a layer thinner than the ground's relief lies in its furrows: the ground's own look
                if ((flags & 2u) != 0u)
                    body = lerp(behind, body, saturate(thickness * 1000.0 / KKSU_SKIN_RELIEF_UM));
                // Fresnel at its normal; unresolved (a stream two or three surface texels wide: nearly every texel an edge, its
                // depth-made normal grazing, Fresnel near 1, and only the dim light around to mirror) the mean over its section
                // instead, the diffuse Fresnel of light meeting it from all round (1 - (1 - ri) n^2: 0.07 for semen). Per texel the
                // stream came out 0.8 of the wall behind it where its own light was 0.85 of the wall's (renders
                // 20261104_*_glow1); a real thin stream mirrors the room at its edges, which the liquid cannot trace yet
                float fresnel = lerp(FresnelDielectric(nv, eta), saturate(1.0 - (1.0 - KKSU_DiffuseInternalReflectance(eta)) * eta * eta),
                                     unresolved);
                // (2026-11-18) a layer on a surface thinner than that surface's relief lies in its furrows: no surface of its own
                // to mirror or to catch a highlight (as the body below it: the skin's own surface still shows). The layer runs
                // out to nothing at the liquid's end (the native side: no outline cut any more), and its gloss with it
                // (a body in the air: its thickness runs out over a kernel past its side, where the liquid has no surface - its
                // gloss with it, over the first 0.1 mm)
                float film = (flags & 2u) != 0u ? saturate(thickness * 1000.0 / KKSU_SKIN_RELIEF_UM) : saturate(thickness / 0.1);
                fresnel *= film;
                highlight *= film;
                // what it mirrors: the light around in the mirrored direction (the bridge's, by direction alone) - and towards
                // its outline, where the mirrored ray goes on nearly along the view (their cosine 1 - 2 (n.v)^2), what lies
                // beyond it there: the picture behind (blurred). A side seen edge-on mirrored the dim room in place of the lit
                // skin a centimetre behind it: dark lines along every outline and fold (renders 20261118_221410)
                float3 mirrored = lerp(aroundR * scale, diffuse, saturate(1.0 - 2.0 * nv * nv));
                // a glowing surface in its mirror (LiquidSurfaceShade's ray): as the room's shader draws it
                // (RoomStandard: emission x the glow's scale), in place of the light around from there
                // (2026-12-15: the native side's mirror is a cone of eight rays now, glowSeen the part of it that met a glowing
                // surface - beside the light around, not in its place: a texel half in a window's mirror is half as bright,
                // where one ray met it whole or not at all, ragged white patches stepping along the texels)
                if (dot(glowSeen, float3(1.0, 1.0, 1.0)) > 0.0)
                    mirrored += glowSeen * (_KKSU_GlowScale > 0.0 ? _KKSU_GlowScale : 1.0);
                float3 colour = fresnel * mirrored + highlight * scale + (1.0 - fresnel) * body;
                if (terms == 2u)
                    colour = highlight * scale + (1.0 - fresnel) * body;
                else if (terms == 3u)
                    colour = fresnel * mirrored + (1.0 - fresnel) * body;
                else if (terms == 4u)
                    colour = (1.0 - fresnel) * body;
                else if (terms == 5u)
                    colour = fresnel * mirrored;
                else if (terms == 6u)
                    colour = highlight * scale;
                else if (terms == 7u)
                    colour = behind;
                else if (terms == 8u)
                    colour = fresnel;
                else if (terms == 13u)
                    colour = lerp(litGround, litTop, 0.5);
                else if (terms == 14u)
                    colour = float3(skinMarked ? 1.0 : 0.0, contact, nearSurface) / KKSU_CameraExposure();
                else if (terms == 9u) // the debug greys at face value whatever the exposure, as LiesOn and the skin's views
                    colour = saturate(thickness / 5.0) / KKSU_CameraExposure();
                else if (terms == 10u)
                    colour = (n * 0.5 + 0.5) / KKSU_CameraExposure();
                else if (terms == 12u) // the glowing surface in its mirror, as the room draws it
                    colour = glowSeen * (_KKSU_GlowScale > 0.0 ? _KKSU_GlowScale : 1.0);
                else if (terms == 11u) // where it lies: green on the skin, blue on another surface (cloth), red in the air
                    colour = ((flags & 2u) == 0u ? float3(1.0, 0.0, 0.0) : onSkin ? float3(0.0, 1.0, 0.0) : float3(0.0, 0.2, 1.0)) * 0.5 / KKSU_CameraExposure();
                // skin debug view 16: the ground the layer on the skin takes, unlit (beside it the skin as drawn; view 13 the skin's
                // own colour at the same view)
                if (abs(_KKSU_SkinSSS.z - 16.0) < 0.5 && skinGround.x >= 0.0)
                    colour = skinGround / KKSU_CameraExposure();
                // skin debug views 17 - 19: the light the liquid takes for itself, as a white diffuse surface there would show it
                // (to set against the picture round it: a wall of reflectance 0.6 shows 0.6 of its light): 17 lights 0 - 3 on
                // the side facing the eye (with their visibility), 18 the light around (the traced indirect light and lights
                // 4 - 15, by its normal), 19 lights 0 - 3 on its far side
                else if (abs(_KKSU_SkinSSS.z - 17.0) < 0.5)
                    colour = irradianceLights * scale;
                else if (abs(_KKSU_SkinSSS.z - 18.0) < 0.5)
                    colour = (irradiance - irradianceLights) * scale;
                else if (abs(_KKSU_SkinSSS.z - 19.0) < 0.5)
                    colour = irradianceBack * scale;

                // its depth, as the depth buffer holds it (reversed Z)
                float4 clip = mul(_KKSU_LiquidViewProj, float4(position, 1.0));
                depthOut = saturate(clip.z / clip.w);
                return float4(max(colour, 0.0), 1.0);
            }
            ENDCG
        }
    }
}
