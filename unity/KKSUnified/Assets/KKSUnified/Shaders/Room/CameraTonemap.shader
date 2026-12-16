// KKS Unified, 0.9.43: the camera's exposure and film curve in one pass, on the scene's HDR picture before any post-processing
// (the bridge copies it out and draws this back). ACES (Narkowicz's fit): a soft toe that keeps the shade's detail, a
// shoulder that rolls highlights off. Replaces the game's colour grading's own "FilmicACES" (AmplifyColor), which cut
// everything below about a quarter grey to black: the shade under the pool's arcade and the eaves came out pure black
// although the rays lit it.
Shader "KKSUnified/CameraTonemap"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        [HideInInspector] _KKSU_HasHdrMap ("2026-12-12: this bundle has the HDR picture (KKSU_HDR_MAP)", Float) = 1
    }

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            // 2026-12-12: the HDR picture (managed/Hdr/HdrOutput.cs, docs/hdr) is this same pass with the keyword on, drawn by a
            // material of its own into a texture of its own. Without it (the SDR picture) not a line below differs
            #pragma multi_compile_local _ KKSU_HDR_MAP
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float _KKSU_CameraExposure;
            float4 _KKSU_CameraWhite;
            float _KKSU_NightVision;  // 0.9.44: towards the rods' blue-grey (moonlit nights)
            // 2026-12-15: x the scene's luminance in cd/m2 per unit of the picture as drawn (before the exposure); y 1: night
            // vision by each pixel's absolute luminance (mesopic vision runs from about 0.005 to 5 cd/m2, CIE 191:2010 - above
            // it the cones see alone, in full colour, however dark the pixel is shown), 0: by its brightness in the picture,
            // as before (lamp-lit skin shown dark was taken for moonlit: a neutral card in warm window light came out blue-grey)
            float4 _KKSU_SceneNits;

            float NightShare(float nits, float shown)
            {
                if (_KKSU_SceneNits.y > 0.5 && _KKSU_SceneNits.x > 0.0)
                    return 1.0 - smoothstep(log(0.005), log(5.0), log(max(nits, 1e-7)));
                return 1.0 - smoothstep(0.03, 0.3, shown);
            }
            float _KKSU_FilmColour;   // 0.9.44: the colour the curve takes from bright parts given back
            float _KKSU_FilmCurve;    // 0.10.3: 0 ACES (Narkowicz), 1 AgX (Sobotka), 2 PBR Neutral (Khronos); 3 AgX keeping colour (realistic)
                                      // 2026-11-12: 4 the photoreal style's camera (its lens below; its measured response, CameraGrey)
            float4 _KKSU_FilmLook;    // 0.10.19: before PBR Neutral (and curve 3): x exposure, y contrast about mid grey (log space); w 1 set
            float4 _KKSU_PhotoLens;   // 2026-11-12, the photoreal camera's lens: x tan(vertical fov / 2), y aspect, z natural vignetting on
            // 0.10.13: the air's light (half size: rgb in-scattered, a transmittance), z of the size 1 while running
            Texture2D _KKSU_RTFog;
            float4 _KKSU_RTFogSize;
            // 2026-11-12: the meter's marks (alpha 1 drawn by the scene, 0 the backdrop and the overlays made for the screen)
            sampler2D _KKSU_GlareMask;
            float _KKSU_GlareMaskOn;

            float4 AirLight(float2 uv)
            {
                int2 size = int2(max(_KKSU_RTFogSize.xy, float2(1.0, 1.0)));
                float2 p = uv * float2(size) - 0.5;
                int2 c = int2(floor(p));
                float2 f = p - floor(p);
                int2 last = size - 1;
                float4 a = _KKSU_RTFog.Load(int3(clamp(c, int2(0, 0), last), 0));
                float4 b = _KKSU_RTFog.Load(int3(clamp(c + int2(1, 0), int2(0, 0), last), 0));
                float4 d = _KKSU_RTFog.Load(int3(clamp(c + int2(0, 1), int2(0, 0), last), 0));
                float4 e = _KKSU_RTFog.Load(int3(clamp(c + int2(1, 1), int2(0, 0), last), 0));
                return lerp(lerp(a, b, f.x), lerp(d, e, f.x), f.y);
            }

            // 0.10.14: the glare (KKSUnified/CameraBloom's pyramid: its first level, half size, stored exposed). x the share of
            // the light scattered, y one over the levels' summed weights, z 1 while the pyramid runs
            Texture2D _KKSU_Bloom;
            SamplerState sampler_linear_clamp;
            float4 _KKSU_BloomParams;

            float3 Glare(float2 uv)
            {
                uint w, h;
                _KKSU_Bloom.GetDimensions(w, h);
                float2 t = 1.0 / float2(max(w, 1u), max(h, 1u));
                float3 s = _KKSU_Bloom.SampleLevel(sampler_linear_clamp, uv + t * float2(-1.0, -1.0), 0).rgb +
                           _KKSU_Bloom.SampleLevel(sampler_linear_clamp, uv + t * float2(1.0, -1.0), 0).rgb +
                           _KKSU_Bloom.SampleLevel(sampler_linear_clamp, uv + t * float2(-1.0, 1.0), 0).rgb +
                           _KKSU_Bloom.SampleLevel(sampler_linear_clamp, uv + t * float2(1.0, 1.0), 0).rgb;
                s += 2.0 * (_KKSU_Bloom.SampleLevel(sampler_linear_clamp, uv + t * float2(0.0, -1.0), 0).rgb +
                            _KKSU_Bloom.SampleLevel(sampler_linear_clamp, uv + t * float2(-1.0, 0.0), 0).rgb +
                            _KKSU_Bloom.SampleLevel(sampler_linear_clamp, uv + t * float2(1.0, 0.0), 0).rgb +
                            _KKSU_Bloom.SampleLevel(sampler_linear_clamp, uv + t * float2(0.0, 1.0), 0).rgb);
                s += 4.0 * _KKSU_Bloom.SampleLevel(sampler_linear_clamp, uv, 0).rgb;
                return s / 16.0;
            }

            // 0.10.2: a triangular dither of one 8-bit step (two layers of interleaved gradient noise, fixed: no shimmer)
            // before the picture is stored in 8 bits: a night sky's faint gradient (5 / 255) came out in rings
            float Dither(float2 p)
            {
                float a = frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
                float b = frac(52.9829189 * frac(dot(p + float2(17.31, 41.7), float2(0.06711056, 0.00583715))));
                return a + b - 1.0;
            }

            float3 Aces(float3 x)
            {
                return saturate((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14));
            }

            // 0.10.3: AgX (Troy Sobotka; the minimal analytic fit): the light into a log space of its own primaries (inset, so a
            // bright saturated light runs to white as film and the eye see it), a sigmoid, back out. Mid grey 0.18 -> about 0.2
            float3 AgxContrast(float3 x)
            {
                float3 x2 = x * x;
                float3 x4 = x2 * x2;
                return 15.5 * x4 * x2 - 40.14 * x4 * x + 31.96 * x4 - 6.868 * x2 * x + 0.4298 * x2 + 0.1191 * x - 0.00232;
            }

            float3 Agx(float3 v)
            {
                const float3x3 inset = float3x3(0.842479062253094, 0.0423282422610123, 0.0423756549057051,
                                                0.0784335999999992, 0.878468636469772, 0.0784336,
                                                0.0792237451477643, 0.0791661274605434, 0.879142973793104);
                const float3x3 outset = float3x3(1.19687900512017, -0.0528968517574562, -0.0529716355144438,
                                                 -0.0980208811401368, 1.15190312990417, -0.0980434501171241,
                                                 -0.0990297440797205, -0.0989611768448433, 1.15107367264116);
                const float minEv = -12.47393, maxEv = 4.026069;
                v = mul(max(v, 1e-10), inset);
                v = (clamp(log2(v), minEv, maxEv) - minEv) / (maxEv - minEv);
                v = AgxContrast(v);
                v = mul(v, outset);
                return saturate(pow(max(v, 0.0), 2.2));
            }

            // 2026-11-11, the realistic style's film curve (_KKSU_FilmCurve 3). AgX as it is (curve 1) came out grey: its slope at
            // mid grey (log against log) is 0.80, flatter than the scene, the upper mid-tones held back; and as it acts on each
            // channel apart, a contrast put before it made the shade more saturated (x 2 three stops down) and sunlit colours
            // paler (a cream floor in the sun x 0.67 of its chroma) - the eye sees less colour in the dark, not more, and a sunlit
            // floor keeps its colour. Here AgX's curve (Sobotka's sigmoid in its log space: a film's toe and shoulder) acts on
            // the brightest channel and the colour is scaled with it: hue and saturation stay as the scene has them. A
            // contrast about mid grey before it (log space, mid grey staying at 0.214): 1.5 makes the slope there 1.19, the
            // end-to-end gamma of about 1.2 a picture needs on a display in a dim room to look like the scene it shows (the
            // surround's loss of contrast, Bartleson and Breneman; the 1.2 of SDR video). Light the curve compresses runs to
            // white as bright light does on film and to the eye - a lamp, the sun on white - by how much it compresses, as
            // Khronos PBR Neutral desaturates its highlights (its 0.15): a cream floor in the sun keeps 0.96 of its chroma, a
            // light 20 x the metered grey a quarter
            float AgxGrey(float v)
            {
                const float minEv = -12.47393, maxEv = 4.026069;
                float t = (clamp(log2(max(v, 1e-10)), minEv, maxEv) - minEv) / (maxEv - minEv);
                return saturate(pow(max(AgxContrast(t.xxx).x, 0.0), 2.2)); // a grey passes AgX's inset and outset unchanged
            }

            float3 AgxKeepColour(float3 x, float contrast)
            {
                x = max(x, 0.0);
                float m = max(x.r, max(x.g, x.b));
                if (m <= 1e-10)
                    return float3(0.0, 0.0, 0.0);
                float mc = 0.18 * pow(m / 0.18, contrast);
                float f = AgxGrey(mc);
                float3 y = x * (f / m);
                float g = 1.0 - 1.0 / (0.15 * max(mc - f, 0.0) + 1.0);
                return saturate(lerp(y, f.xxx, g));
            }

            // 2026-11-12, the photoreal camera's response (curve 4, docs/release/拟真风格.md P1.4), measured: 23 cameras' JPEGs of an
            // X-Rite ColorChecker against their RAW (the Middlebury registered checker24s RAW / JPG pairs - Chakrabarti, Scharstein
            // and Zickler 2009; tools/photoreal/camera_response.py, camera_judge.py): the neutral row at four exposures, each
            // camera's curve placed as ISO 12232's standard output sensitivity places an 18 % grey (L* 50, sRGB 118), the median
            // of the 23 (the FinePix S5 Pro left out: its dual-pixel range makes no single curve) fitted in L* against the stops
            // from mid grey (-4 .. +2.5 stops, within 0.5 L*): 19 L* a stop at mid grey, L* 90 at +2.1 stops, L* 10 at -2.8.
            // Below -4 stops linear in light; above +2.5 on to white at +3.2 (where the cameras that clipped clipped). The colour
            // as curve 3 keeps it: the curve on the brightest channel, the colour scaled with it, what it compresses run to white
            float CameraLtoY(float L)
            {
                return L > 8.0 ? pow((L + 16.0) / 116.0, 3.0) : L / 903.3;
            }

            float CameraGrey(float v)
            {
                float s = log2(max(v, 1e-10) / 0.18);
                if (s < -4.0)
                {
                    float s4 = -4.0;
                    float L4 = (((-0.0568398 * s4 - 0.493951) * s4 + 0.88925) * s4 + 19.4416) * s4 + 49.9962;
                    return CameraLtoY(L4) * exp2(s + 4.0);
                }
                float L;
                if (s > 2.5)
                    L = lerp(93.8, 100.0, saturate((s - 2.5) / 0.7));
                else
                    L = (((-0.0568398 * s - 0.493951) * s + 0.88925) * s + 19.4416) * s + 49.9962;
                return saturate(CameraLtoY(L));
            }

            float3 CameraKeepColour(float3 x)
            {
                x = max(x, 0.0);
                float m = max(x.r, max(x.g, x.b));
                if (m <= 1e-10)
                    return float3(0.0, 0.0, 0.0);
                float f = CameraGrey(m);
                float3 y = x * (f / m);
                float g = 1.0 - 1.0 / (0.15 * max(m - f, 0.0) + 1.0);
                return saturate(lerp(y, f.xxx, g));
            }

            // 0.10.3: Khronos PBR Neutral: base colours kept as they are up to 0.76, highlights compressed and desaturated.
            // 2026-11-11 (the skin line's finding; as the eye sees it): the toe by the luminance, every channel scaled by
            // the same factor. Khronos takes its offset by the smallest channel off all three: in the dark the smallest channel
            // went to 0 (blue under warm light), the shadows turned olive brown and more saturated as they got darker (night,
            // shadowed grey card: red / blue 2.2 in the light, 23 in the picture) - the eye sees less colour in the dark, not
            // more. A grey comes out exactly as before.
            float3 PbrNeutral(float3 c)
            {
                const float start = 0.76, desaturation = 0.15;
                float y = dot(max(c, 0.0), float3(0.2126, 0.7152, 0.0722));
                float offset = y < 0.08 ? y - 6.25 * y * y : 0.04;
                c *= y > 1e-6 ? max(y - offset, 0.0) / y : 0.0;
                float peak = max(c.r, max(c.g, c.b));
                if (peak < start)
                    return saturate(c);
                const float d = 1.0 - start;
                float newPeak = 1.0 - d * d / (peak + d - start);
                c *= newPeak / peak;
                float g = 1.0 - 1.0 / (desaturation * (peak - newPeak) + 1.0);
                return saturate(lerp(c, newPeak.xxx, g));
            }

            // 2026-11-12 ([Look (trial)], the look line: the wallpaper videos taken as the target keep their backgrounds out of focus,
            // 0.33 - 0.88 of the picture soft, ours 0.09): a thin lens's depth of field, gathered in scene light before the
            // exposure (a lamp behind goes to a bright disc). x the circle's diameter in pixels per unit of |d - focus| / d (the
            // lens: f^2 / (N (focus - f)) over the sensor height, times the picture's), y the focus (view depth, m), z the
            // largest radius gathered (pixels), w 1 on (2: the blur shown instead: red the radius, green in focus)
            float4 _KKSU_LookDof;
            float _KKSU_StillCount; // 2026-11-12: > 0 while a converged still is shown (the air already in its sum)
            float _KKSU_LookDofFlip; // the depth read upside down (this game's rows run either way)
            // the bridge's own copy of the camera's depth (what the rays were traced from, the light mask's rows: the unified
            // shaders read it the same way). Unity's _CameraDepthTexture read here gave no depth at all (every pixel at the
            // largest blur: not bound at this camera event)
            Texture2D _KKSU_SceneDepth;
            float4 _KKSU_LightMaskSize;
            float4 _MainTex_TexelSize;

            float LookDepth(float2 uv)
            {
                float2 d = uv;
                if (_KKSU_LookDofFlip > 0.5)
                    d.y = 1.0 - d.y;
                // 2026-11-12: the depth copy's own size, not the light mask's: a supersampled screenshot or recorded picture
                // (Screencap renders 7680x4320) has its depth copy at its own size while the rays' mask is still the screen's -
                // read at the mask's size only a corner of the depth was seen and the whole picture blurred
                uint w, h;
                _KKSU_SceneDepth.GetDimensions(w, h);
                int2 size = int2(max(w, 1u), max(h, 1u));
                int2 t = clamp(int2(saturate(d) * float2(size)), int2(0, 0), size - 1);
                return LinearEyeDepth(_KKSU_SceneDepth.Load(int3(t, 0)).r);
            }

            float LookRadius(float depth)
            {
                return min(0.5 * _KKSU_LookDof.x * abs(depth - _KKSU_LookDof.y) / max(depth, 1e-3), _KKSU_LookDof.z);
            }

            // scatter as gather: each tap counts where its own circle reaches this pixel, its light spread over its circle's
            // area; a tap behind this pixel spreads no wider than this pixel's own circle (a sharp face keeps its edge against
            // the blurred wall behind it), one in front as wide as its own (a near shoulder's blur runs over the face)
            float3 LookDepthOfField(float2 uv, float3 centre)
            {
                float dc = LookDepth(uv);
                float rc = LookRadius(dc);
                float reach = max(rc, 0.25 * _KKSU_LookDof.z);
                float wc = 1.0 / max(3.14159 * rc * rc, 1.0);
                float3 sum = centre * wc;
                float total = wc;
                const int Taps = 64;
                [loop]
                for (int k = 1; k < Taps; k++)
                {
                    float r = reach * sqrt((k + 0.5) / Taps);
                    float a = k * 2.39996323; // the golden angle
                    float2 o = float2(cos(a), sin(a)) * r;
                    float2 tuv = uv + o * _MainTex_TexelSize.xy;
                    float ds = LookDepth(tuv);
                    float rs = LookRadius(ds);
                    if (ds > dc + 0.05)
                        rs = min(rs, rc);
                    float w = saturate(rs - r + 0.5) / max(3.14159 * rs * rs, 1.0);
                    if (w <= 0.0)
                        continue;
                    float3 s = tex2Dlod(_MainTex, float4(tuv, 0.0, 0.0)).rgb;
                    if (!all(isfinite(s)))
                        continue;
                    sum += s * w;
                    total += w;
                }
                return sum / max(total, 1e-6);
            }

            // 2026-11-12 ([Look (trial)]): a grade after the film curve, luminance kept. x saturation (1 as is), y warm light and
            // cool shade (0 none, 1 full: about 8 % each way), z 1 on. The videos: saturation 0.31 - 0.47 against ours 0.20 - 0.29,
            // their highlights warmer than their shade by 13 - 16 (CIE b*) at night, ours about none
            float4 _KKSU_LookGrade;

            float3 LookGrade(float3 y)
            {
                const float3 luma = float3(0.2126, 0.7152, 0.0722);
                float l = dot(y, luma);
                float3 chroma = y - l;
                float3 room = (chroma > 1e-4) ? (1.0 - l) / max(chroma, 1e-4) : ((chroma < -1e-4) ? l / max(-chroma, 1e-4) : 1e4);
                float s = min(max(_KKSU_LookGrade.x, 0.0), min(room.x, min(room.y, room.z)));
                y = l + chroma * s;
                float t = smoothstep(0.08, 0.55, l);
                float3 tint = lerp(float3(0.94, 0.99, 1.10), float3(1.07, 1.0, 0.90), t);
                tint /= dot(tint, luma);
                return saturate(lerp(y, y * tint, saturate(_KKSU_LookGrade.y)));
            }

            #ifdef KKSU_HDR_MAP
            // 2026-12-12: the scene's light to an HDR display (tools/hdr/mapping.py has the same steps and the measurements): the
            // style's own film curve up to a quarter of white, above it no shoulder but one slope (log against log); the
            // style's grade without its black lift; contrast about mid grey. Out: display linear, 1 the paper white, Rec.709's
            // primaries with what lies outside them negative. The display's peak comes last (native/HdrLayer.hlsl, BT.2390)
            float4 _KKSU_HdrMap;  // x the slope, y the contrast about mid grey, z the share of the glare, w towards Display P3
            // x the scene light (after the curve's own contrast) its film curve takes to HdrPivot, w the curve's slope at mid grey;
            // y how much of what the curve's toe takes from the shade is given back (a factor: black stays 0, nothing is lifted -
            // no lifting of the least value: the SDR picture's haze came from that); z how many stops down the
            // contrast about mid grey goes on
            float4 _KKSU_HdrMap2;

            static const float HdrPivot = 0.25, HdrGrey = 0.18;
            static const float3 HdrLuma = float3(0.2126, 0.7152, 0.0722);

            // ACES and AgX bend the colours channel by channel: their own picture (the SDR pass's, ACES with its colour given back),
            // and past HdrPivot all of it brighter by what the curve's shoulder holds back - the hues and the bleaching stay the
            // curve's. 2026-12-13: before, Neutral stood in for both, and choosing a curve changed nothing in HDR
            float3 HdrPerChannel(float3 x)
            {
                bool aces = _KKSU_FilmCurve < 0.5;
                float3 y = aces ? Aces(x) : Agx(x);
                if (aces && _KKSU_FilmColour > 0.0)
                {
                    float l0 = dot(y, HdrLuma);
                    float3 chroma = y - l0;
                    float3 room = (chroma > 1e-4) ? (1.0 - l0) / max(chroma, 1e-4) : ((chroma < -1e-4) ? l0 / max(-chroma, 1e-4) : 1e4);
                    float boost = 1.0 + _KKSU_FilmColour * smoothstep(0.3, 0.85, l0);
                    y = l0 + chroma * max(min(boost, min(room.x, min(room.y, room.z))), 1.0);
                }
                float m = max(x.r, max(x.g, x.b)), at = max(_KKSU_HdrMap2.x, 1e-4);
                if (m > at)
                    y *= HdrPivot * pow(m / at, _KKSU_HdrMap.x) / max(aces ? Aces(m.xxx).x : AgxGrey(m), HdrPivot);
                return y;
            }

            float3 HdrFilm(float3 x)
            {
                if (_KKSU_FilmCurve < 1.5)
                    return HdrPerChannel(x);
                if (_KKSU_FilmCurve > 2.5)
                {
                    float contrast = 1.0;
                    if (_KKSU_FilmCurve < 3.5)
                    {
                        x *= _KKSU_FilmLook.x;
                        contrast = _KKSU_FilmLook.y;
                    }
                    float m = max(max(x.r, max(x.g, x.b)), 1e-10);
                    float v = 0.18 * pow(m / 0.18, contrast);
                    float at = max(_KKSU_HdrMap2.x, 1e-4);
                    float y;
                    if (v < at)
                    {
                        y = max(_KKSU_FilmCurve > 3.5 ? CameraGrey(v) : AgxGrey(v), 1e-12);
                        y *= pow(max(HdrPivot * pow(v / at, _KKSU_HdrMap2.w) / y, 1.0), _KKSU_HdrMap2.y);
                    }
                    else
                        y = HdrPivot * pow(v / at, _KKSU_HdrMap.x / contrast);
                    return x * (y / m);
                }
                // PBR Neutral (its contrast already in x): the toe
                float l = dot(x, HdrLuma);
                float offset = l < 0.08 ? l - 6.25 * l * l : 0.04;
                float toe = l > 1e-6 ? max(l - offset, 0.0) / l : 0.0;
                const float meet = HdrPivot + 0.04; // the luminance the toe takes to HdrPivot: given back below it only
                if (l < meet)
                    toe = pow(max(toe, 1e-6), 1.0 - _KKSU_HdrMap2.y) * pow(HdrPivot / meet, _KKSU_HdrMap2.y);
                x *= toe;
                float m = max(max(x.r, max(x.g, x.b)), 1e-10);
                float own = _KKSU_FilmLook.w > 0.5 ? max(_KKSU_FilmLook.y, 0.1) : 1.0;
                return m < HdrPivot ? x : x * pow(m / HdrPivot, _KKSU_HdrMap.x / own - 1.0);
            }

            float3 HdrGrade(float3 y)
            {
                float l = dot(y, HdrLuma);
                float3 chroma = y - l;
                float3 room = (chroma < -1e-6) ? l / max(-chroma, 1e-6) : 1e4;
                y = l + chroma * min(max(_KKSU_LookGrade.x, 0.0), min(room.x, min(room.y, room.z)));
                float t = smoothstep(0.08, 0.55, l);
                float3 tint = lerp(float3(0.94, 0.99, 1.10), float3(1.07, 1.0, 0.90), t);
                tint /= dot(tint, HdrLuma);
                return max(lerp(y, y * tint, saturate(_KKSU_LookGrade.y)), 0.0);
            }

            // contrast times the stops from mid grey: below it on to about _KKSU_HdrMap2.z stops, then in parallel; above it up by half a
            // stop at most on the way to white and back on the old line by a stop and a half past it
            float3 HdrMidtones(float3 y)
            {
                float e = log2(max(dot(y, HdrLuma), 1e-9) / HdrGrey);
                float u = e / 1.6, depth = max(_KKSU_HdrMap2.z, 0.1);
                return y * exp2((_KKSU_HdrMap.y - 1.0) * (e < 0.0 ? depth * tanh(e / depth) : e * exp(-u * u)));
            }

            // saturated colours from Rec.709's primaries towards Display P3's (SMPTE EG 432-1), the more the more saturated
            float3 HdrWide(float3 y)
            {
                const float3x3 p3 = float3x3(1.2249, -0.2247, 0.0, -0.0420, 1.0419, 0.0, -0.0197, -0.0786, 1.0979);
                float m = max(max(y.r, max(y.g, y.b)), 1e-8);
                float s = saturate((m - min(y.r, min(y.g, y.b))) / m);
                return lerp(y, mul(p3, y), _KKSU_HdrMap.w * s * s);
            }
            #endif

            float4 frag(v2f_img i) : SV_Target
            {
                float4 c = tex2D(_MainTex, i.uv);
                if (_KKSU_LookDof.w > 1.5)
                {
                    float r = LookRadius(LookDepth(i.uv));
                    return float4(r / max(_KKSU_LookDof.z, 1.0), r < 1.0 ? 1.0 : 0.0, 0.0, c.a);
                }
                if (_KKSU_LookDof.w > 0.5)
                    c.rgb = LookDepthOfField(i.uv, c.rgb);
                // 0.10.13: through the air: what lies behind dimmed by the haze, the haze's own light added (scene units)
                // 2026-11-12: not over what was made for the screen (a studio's painted backdrop, a picture plane, an overlay):
                // the air's light is the scene's, those are shown as their authors saw them - a teal backdrop came out white
                // 2026-11-12: not while a converged still sums (pass 6 put the air into the sum)
                if (_KKSU_RTFogSize.z > 0.5 && _KKSU_StillCount < 0.5)
                {
                    float4 air = AirLight(i.uv);
                    float drawn = _KKSU_GlareMaskOn > 0.5 ? saturate(tex2D(_KKSU_GlareMask, i.uv).a) : 1.0;
                    if (all(isfinite(air)))
                        c.rgb = lerp(c.rgb, c.rgb * saturate(air.a) + max(air.rgb, 0.0), drawn);
                }
                float e = _KKSU_CameraExposure > 0.0 ? _KKSU_CameraExposure : 1.0;
                // 0.10.14: the eye's and the lens's glare: the picture towards its scattered light by the share scattered
                if (_KKSU_BloomParams.z > 0.5)
                {
                    float3 glare = Glare(i.uv) * (_KKSU_BloomParams.y / e);
                    if (all(isfinite(glare)))
                    #ifdef KKSU_HDR_MAP
                        c.rgb = lerp(max(c.rgb, 0.0), glare, saturate(_KKSU_BloomParams.x * _KKSU_HdrMap.z));
                    #else
                        c.rgb = lerp(max(c.rgb, 0.0), glare, saturate(_KKSU_BloomParams.x));
                    #endif
                }
                float3 white = _KKSU_CameraWhite.a > 0.5 ? _KKSU_CameraWhite.rgb : float3(1.0, 1.0, 1.0);
                float3 x = max(c.rgb, 0.0) * e * white;
                float sceneNits = dot(max(c.rgb, 0.0), float3(0.2126, 0.7152, 0.0722)) * _KKSU_SceneNits.x;
                // 2026-11-12, the photoreal camera's lens (curve 4): natural vignetting - the light on the sensor falls off by the
                // fourth power of the cosine of the angle off the axis (the aperture seen obliquely, the longer way to the sensor,
                // the slanted incidence). Symmetric about the centre: the picture's row order does not matter
                if (_KKSU_PhotoLens.z > 0.5) // 2026-12-13: the style's lens (set in it only), whatever film curve is chosen
                {
                    float2 p = (i.uv * 2.0 - 1.0) * float2(_KKSU_PhotoLens.y, 1.0) * _KKSU_PhotoLens.x;
                    float cos2 = 1.0 / (1.0 + dot(p, p));
                    x *= cos2 * cos2;
                }
                // 0.10.19: a look before PBR Neutral (the version before it looked best in the game, but in still
                // pictures it looked flat). The exposure was set with ACES, which lifts mid grey 1.5 times and adds an S-curve
                // (0.18 -> 0.27); Neutral passes everything below 0.76 as it is: the mid-tones and highlights came out half a
                // stop darker and flat (p95 0.84 -> 0.60, p95 / p5 187 -> 22). The exposure given back and a contrast about
                // mid grey (log space), Neutral keeping its faithful hues and its highlight roll-off
                if (_KKSU_FilmCurve > 1.5 && _KKSU_FilmCurve < 2.5 && _KKSU_FilmLook.w > 0.5)
                    x = 0.18 * pow(max(x * _KKSU_FilmLook.x, 1e-7) / 0.18, _KKSU_FilmLook.y);
                #ifdef KKSU_HDR_MAP
                float3 hdr = HdrFilm(x);
                // moonlit nights' blue-grey, as the SDR picture has it
                float hdrLight = dot(hdr, HdrLuma);
                if (_KKSU_NightVision > 0.0)
                    hdr = lerp(hdr, hdrLight * float3(0.88, 0.98, 1.18), saturate(_KKSU_NightVision) * NightShare(sceneNits, hdrLight));
                if (_KKSU_LookGrade.z > 0.5)
                    hdr = HdrGrade(hdr);
                hdr = HdrWide(HdrMidtones(hdr));
                return float4(all(isfinite(hdr)) ? min(hdr, 1e4) : float3(0.0, 0.0, 0.0), 1.0);
                #else
                // 2026-12-15 ([Debug] Film curve linear, for measuring: a grey card's reading against a surface's): curve 5, the exposed
                // light as it is - no curve, no night vision, no grade (clipped at 1 by the display)
                bool measuring = _KKSU_FilmCurve > 4.5;
                float3 y = measuring ? x : _KKSU_FilmCurve > 3.5 ? CameraKeepColour(x) :
                           _KKSU_FilmCurve > 2.5 ? AgxKeepColour(x * _KKSU_FilmLook.x, _KKSU_FilmLook.y) :
                           _KKSU_FilmCurve > 1.5 ? PbrNeutral(x) : _KKSU_FilmCurve > 0.5 ? Agx(x) : Aces(x);
                // 0.9.44: what the game grading's LUT carried (that grading is now off: under the main game's camera it cut
                // the shade to black even with its tone mapping off)
                float l0 = dot(y, float3(0.2126, 0.7152, 0.0722));
                if (_KKSU_FilmColour > 0.0 && _KKSU_FilmCurve < 0.5) // 0.10.3: ACES's lost colour only (AgX and Neutral mean theirs)
                {
                    float3 chroma = y - l0;
                    float boost = 1.0 + _KKSU_FilmColour * smoothstep(0.3, 0.85, l0);
                    float3 room = (chroma > 1e-4) ? (1.0 - l0) / max(chroma, 1e-4) : ((chroma < -1e-4) ? l0 / max(-chroma, 1e-4) : 1e4);
                    boost = max(min(boost, min(room.x, min(room.y, room.z))), 1.0);
                    y = l0 + chroma * boost;
                }
                // 0.9.46: by each pixel's own brightness (mesopic vision): what the lamps light is seen in colour (cones), only
                // the dark the moon alone lights turns to the rods' blue-grey. 0.9.44 greyed the whole night picture, the
                // lamp-lit yard too
                if (_KKSU_NightVision > 0.0 && !measuring)
                    y = lerp(y, float3(l0 * 0.88, l0 * 0.98, min(l0 * 1.18, 1.0)), saturate(_KKSU_NightVision) * NightShare(sceneNits, l0));
                // 2026-12-15, for measuring (curve 6): the scene's luminance, 0.001 - 10000 cd/m2 as 0 - 1 by its logarithm
                if (_KKSU_FilmCurve > 5.5)
                    y = saturate((log10(max(sceneNits, 1e-6)) + 3.0) / 7.0).xxx;
                if (_KKSU_LookGrade.z > 0.5 && !measuring)
                    y = LookGrade(y);
                float3 g = LinearToGammaSpace(saturate(y)) + Dither(i.pos.xy) / 255.0;
                // 2026-11-12 ([Look (trial)] Grade: black level): the darkest twentieth of the videos' frames sits at 0.01 - 0.2 of
                // the display (a lens's and a print's black is never empty), ours at 0: the black lifted to this, on the display's
                // scale (w of the grade)
                if (_KKSU_LookGrade.z > 0.5 && _KKSU_LookGrade.w > 0.0 && !measuring)
                    g = g * (1.0 - _KKSU_LookGrade.w) + _KKSU_LookGrade.w;
                return float4(GammaToLinearSpace(saturate(g)), c.a);
                #endif
            }
            ENDCG
        }

        // 2026-11-11: what the eye meters. Where the camera drew nothing (its depth buffer still at the far plane: a studio's
        // backdrop, the clear colour, a background picture another camera put behind) the pixel is left out. Passes 2 and 3
        // mark it in the camera target's alpha against the camera's own depth buffer (the depth texture's rows run either way
        // in this game: sampled, the mark came out upside down); the tonemap pass writes the target over afterwards from its
        // copy, alpha included, so the picture keeps its own alpha. Pass 1 reads the marked target: rgb times the mark, the
        // mark in alpha; shrunk with bilinear filtering, rgb / alpha is the drawn part's average and alpha its share

        // pass 1: the marked picture for the meter
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            // subject priority metering (off: count 0): capsules from each character's head (a.xy, radius a.z, in picture
            // heights) to its body's middle (b.xy); x scaled by the aspect
            float _KKSU_SubjectCount, _KKSU_SubjectWeight, _KKSU_SubjectAspect;
            float4 _KKSU_SubjectA[8], _KKSU_SubjectB[8];

            float4 frag (v2f_img i) : SV_Target
            {
                float4 c = tex2D(_MainTex, i.uv);
                float drawn = saturate(c.a);
                float w = 1.0;
                if (_KKSU_SubjectCount > 0.5)
                {
                    float2 uv = i.uv;
                    #if UNITY_UV_STARTS_AT_TOP
                    if (_MainTex_TexelSize.y < 0)
                        uv.y = 1.0 - uv.y;
                    #endif
                    float2 q = float2(uv.x * _KKSU_SubjectAspect, uv.y);
                    float inside = 0.0;
                    for (int k = 0; k < 8; k++)
                    {
                        if (k >= (int)_KKSU_SubjectCount)
                            break;
                        float2 a = _KKSU_SubjectA[k].xy, ab = _KKSU_SubjectB[k].xy - a;
                        float t = saturate(dot(q - a, ab) / max(dot(ab, ab), 1e-8));
                        inside = max(inside, step(length(q - a - t * ab), _KKSU_SubjectA[k].z));
                    }
                    w = 1.0 + _KKSU_SubjectWeight * inside;
                }
                float weight = drawn * w;
                return float4(c.rgb * weight, weight);
            }
            ENDCG
        }

        // pass 2: every pixel marked drawn (alpha 1)
        Pass
        {
            ColorMask A
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            float4 vert (float4 vertex : POSITION) : SV_POSITION { return float4(vertex.xy, 0.5, 1.0); }
            float4 frag () : SV_Target { return 1.0; }
            ENDCG
        }

        // pass 3: at the far plane, depth tested: only where the camera drew nothing; alpha 0 there (1 when the far plane is the
        // camera's own sky, _KKSU_MeterSky: part of the view)
        Pass
        {
            ColorMask A
            ZTest LEqual
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            float _KKSU_MeterSky;

            #if defined(UNITY_REVERSED_Z)
            #define KKSU_FAR_CLIP 0.0
            #else
            #define KKSU_FAR_CLIP 1.0
            #endif
            float4 vert (float4 vertex : POSITION) : SV_POSITION { return float4(vertex.xy, KKSU_FAR_CLIP, 1.0); }
            float4 frag () : SV_Target { return _KKSU_MeterSky > 0.5 ? 1.0 : 0.0; }
            ENDCG
        }

        // 2026-11-12: pass 4, drawn with each overlay's own renderer (CommandBuffer.DrawRenderer) after the marking: its pixels
        // out of the meter (alpha 0), depth tested so an overlay behind a wall leaves the wall metered. Overlays are shown as
        // their authors saw them on the screen (their tints over the exposure: Materials/Leftovers); metered, they made a loop
        // with the exposure they follow (the studio's magic circle ran away to white in one run, to black in the next). See-
        // through surfaces lit in the scene (glass, water) stay metered, as an eye sees them
        Pass
        {
            ColorMask A
            ZTest LEqual
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            float4 vert (float4 vertex : POSITION) : SV_POSITION { return UnityObjectToClipPos(vertex); }
            float4 frag () : SV_Target { return 0.0; }
            ENDCG
        }

        // 2026-11-12: pass 5, the finished picture for the highlight meter with the characters' share in alpha (1 inside a
        // character's capsule, whether or not subject metering is on): the characters' own highlights are kept off the clip in
        // any scene (a studio portrait on a black backdrop was metered on the black, the exposure five stops up, the girl burnt
        // white). Shrunk with the picture, alpha is each cell's character share - in the same rows as the picture
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            float _KKSU_SubjectCountAll, _KKSU_SubjectAspect;
            float4 _KKSU_SubjectA[8], _KKSU_SubjectB[8];
            // 2026-12-13: the camera's depth (the bridge's copy, as RoomWater reads it: rows from the picture's bottom)
            Texture2D _KKSU_SceneDepth;
            float4 _KKSU_SceneDepthSize;
            float _KKSU_SubjectByDepth; // 0: the capsule alone, as until 2026-12-13 ([Debug] Highlight protection by the capsule only)

            // 2026-12-13 (a backlit girl at a sunset beach turned to a silhouette): the characters' own pixels only -
            // inside a capsule and as far off as that character (head to body, w / z: their view depths). The sun's path on the sea
            // behind her lay in her capsule's cells, brighter than white, and was held off the clip as if it were her: the whole
            // picture 1.2 stops down. Their colour weighted by it (rgb x mask, the mask in alpha: shrunk, rgb / alpha is the
            // characters' own average and alpha their share)
            float4 frag (v2f_img i) : SV_Target
            {
                float4 c = tex2D(_MainTex, i.uv);
                float2 uv = i.uv;
                #if UNITY_UV_STARTS_AT_TOP
                if (_MainTex_TexelSize.y < 0)
                    uv.y = 1.0 - uv.y;
                #endif
                float eye = -1.0;
                if (_KKSU_SceneDepthSize.x >= 1.0)
                {
                    int2 p = clamp(int2(saturate(uv) * _KKSU_SceneDepthSize.xy), int2(0, 0), int2(_KKSU_SceneDepthSize.xy) - 1);
                    eye = LinearEyeDepth(_KKSU_SceneDepth.Load(int3(p, 0)).r);
                }
                float2 q = float2(uv.x * _KKSU_SubjectAspect, uv.y);
                float inside = 0.0;
                for (int k = 0; k < 8; k++)
                {
                    if (k >= (int)_KKSU_SubjectCountAll)
                        break;
                    float2 a = _KKSU_SubjectA[k].xy, ab = _KKSU_SubjectB[k].xy - a;
                    float t = saturate(dot(q - a, ab) / max(dot(ab, ab), 1e-8));
                    float hit = step(length(q - a - t * ab), _KKSU_SubjectA[k].z);
                    float depth = lerp(_KKSU_SubjectA[k].w, _KKSU_SubjectB[k].z, t);
                    if (_KKSU_SubjectByDepth > 0.5 && eye > 0.0 && depth > 0.0)
                        hit *= step(abs(eye - depth), 0.6 + 0.05 * depth);
                    inside = max(inside, hit);
                }
                return float4(c.rgb * inside, inside);
            }
            ENDCG
        }

        // 2026-11-12 ([Look] Converged still, docs/release/无噪点渲染模式.md): pass 6 adds this frame's scene light, through the
        // air as pass 0 would draw it, into the still's sum (Blend One One) times _KKSU_StillAdd (1 while summing, 0 once
        // converged); pass 7 draws the sum over the frame count back as the picture the rest works on (the meter, the glare,
        // the film curve). The air is in the sum (its own frame-to-frame noise averaged with the rest), pass 0 then leaves it
        Pass
        {
            Blend One One
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float _KKSU_StillAdd;
            Texture2D _KKSU_RTFog;
            float4 _KKSU_RTFogSize;
            sampler2D _KKSU_GlareMask;
            float _KKSU_GlareMaskOn;

            float4 AirLight(float2 uv)
            {
                int2 size = int2(max(_KKSU_RTFogSize.xy, float2(1.0, 1.0)));
                float2 p = uv * float2(size) - 0.5;
                int2 c = int2(floor(p));
                float2 f = p - floor(p);
                int2 last = size - 1;
                float4 a = _KKSU_RTFog.Load(int3(clamp(c, int2(0, 0), last), 0));
                float4 b = _KKSU_RTFog.Load(int3(clamp(c + int2(1, 0), int2(0, 0), last), 0));
                float4 d = _KKSU_RTFog.Load(int3(clamp(c + int2(0, 1), int2(0, 0), last), 0));
                float4 e = _KKSU_RTFog.Load(int3(clamp(c + int2(1, 1), int2(0, 0), last), 0));
                return lerp(lerp(a, b, f.x), lerp(d, e, f.x), f.y);
            }

            float4 frag (v2f_img i) : SV_Target
            {
                float4 c = tex2D(_MainTex, i.uv);
                if (_KKSU_RTFogSize.z > 0.5)
                {
                    float4 air = AirLight(i.uv);
                    float drawn = _KKSU_GlareMaskOn > 0.5 ? saturate(tex2D(_KKSU_GlareMask, i.uv).a) : 1.0;
                    if (all(isfinite(air)))
                        c.rgb = lerp(c.rgb, c.rgb * saturate(air.a) + max(air.rgb, 0.0), drawn);
                }
                if (!all(isfinite(c)))
                    c = float4(0.0, 0.0, 0.0, 0.0);
                return max(c, 0.0) * _KKSU_StillAdd;
            }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float _KKSU_StillCount;

            float4 frag (v2f_img i) : SV_Target
            {
                return tex2D(_MainTex, i.uv) / max(_KKSU_StillCount, 1.0);
            }
            ENDCG
        }

        // 2026-11-13 (studio scene cs0007330 never metered - a faint 2D lens flare, a quad before the camera,
        // took every pixel out of the meter while adding almost nothing to them): pass 8, drawn with each overlay's renderer
        // as pass 4 is (depth tested: an overlay behind a wall leaves the wall alone). Two small copies of the picture:
        // _KKSU_MeterOpaqueQ before anything see-through was drawn (BeforeForwardAlpha) and _KKSU_MeterFullQ after. Where an
        // overlay lies, the meter reads the picture as it was before it (rgb: the target is drawn over from its own copy
        // afterwards, so only the meter sees this) - the overlays are drawn at one over the exposure, so any of their light in
        // the meter makes a loop with it (a first version kept faint overlays' pixels with their light: cs0007330 settled
        // 0.9 stop apart in two runs). And a pixel an overlay changes much still leaves the meter (alpha): kept below a
        // quarter of change, gone above three quarters, share = |after - before| / max(after, before); where an overlay quad
        // also covers glass or water their light counts with it, so never more is left out than pass 4 left out
        Pass
        {
            ColorMask RGBA
            ZTest LEqual ZWrite Off Cull Off
            Blend One Zero, Zero SrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _KKSU_MeterOpaqueQ;
            sampler2D _KKSU_MeterFullQ;

            float4 vert (float4 vertex : POSITION) : SV_POSITION { return UnityObjectToClipPos(vertex); }

            float4 frag (float4 pos : SV_POSITION) : SV_Target
            {
                // the raster position in the camera's target; both copies were blitted from that target, so the same rows
                float2 uv = pos.xy / _ScreenParams.xy;
                float3 beforeRgb = max(tex2D(_KKSU_MeterOpaqueQ, uv).rgb, 0.0);
                float before = dot(beforeRgb, float3(0.2126, 0.7152, 0.0722));
                float after = dot(max(tex2D(_KKSU_MeterFullQ, uv).rgb, 0.0), float3(0.2126, 0.7152, 0.0722));
                // how much the overlay changed the pixel, either way: an additive flare brightens it, a picture drawn over a
                // brighter sky darkens it (as (after - before) / after alone, that read as nothing and the hidden sky was
                // metered: cs0003208 1.7 stops down)
                float share = abs(after - before) / max(max(after, before), 1e-6);
                float keep = isfinite(share) ? 1.0 - smoothstep(0.25, 0.75, share) : 0.0;
                return float4(all(isfinite(beforeRgb)) ? beforeRgb : float3(0.0, 0.0, 0.0), keep);
            }
            ENDCG
        }
    }
    Fallback Off
}
