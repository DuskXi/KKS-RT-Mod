// KKS Unified, 0.9.4: water under unified ray-traced lighting, by the physics of a water surface. What the eye gets is the
// light the surface mirrors (Fresnel, F0 = 0.02 for water) plus, through the rest, the light from below: the bottom seen
// through the water (refracted a little by the ripples) losing red first as the path through the water grows (absorption),
// and the water's own scattered light. The mirrored light is the bridge's ray-traced reflection (the reflection rays meet
// the water surface in front of the depth and trace what it mirrors: sky, buildings, people); the sun's glint (the sun is
// a light, not geometry the rays could meet) is its GGX highlight. The bridge switches the map's water materials to this
// one and back.
//
// 2026-12-12 (the studio's water not recognised - a pond drawn as scattered bits of the leaves above it): every
// property is named _KKSU_Water*: a water shader's own property of the same name kept its value over the switch with another
// meaning (Lux Water's _Refraction, 797 of its units, read here as a screen offset of 0.02: the bottom was sampled anywhere on
// the screen). And a water has the look its author gave it: what it takes out of the light per metre (Sigma), what a deep body
// of it sends back (Body), and what lies on the surface itself whatever the depth (Film: a painted or foamy surface), measured
// by the bridge from the material's own shader (managed/Materials/WaterLook.cs). The defaults are clear water.
Shader "KKSUnified/RoomWater"
{
    Properties
    {
        _KKSU_WaterNormal("Ripple normal map", 2D) = "bump" {}
        _KKSU_WaterNormalScale("Ripple strength", Float) = 0.35
        _KKSU_WaterTiling("Ripple size (m)", Float) = 3.0
        _KKSU_WaterSpeed("Ripple drift (two layers, m/s)", Vector) = (0.035, 0.02, -0.025, 0.03)
        _KKSU_WaterSigma("Light taken out per metre (rgb)", Vector) = (0.45, 0.065, 0.035, 0)
        _KKSU_WaterLeast("What still comes through at any depth (rgb)", Vector) = (0, 0, 0, 0)
        // linear (until 2026-12-12 a colour (0.010, 0.050, 0.065), which Unity converts to these)
        _KKSU_WaterBody("What deep water itself sends back (rgb, linear albedo)", Vector) = (0.000774, 0.003936, 0.005423, 0)
        // the surface itself, whatever the depth under it: what of the light from below it lets through, and what it sends back
        // (its albedo x how much it covers); with the author's texture (kind 1 by its alpha, 2 the texture is the filter)
        // w 1: a tinted sheet that knows no depth: over nothing but the sky (a scene set on a water mirror) it has no water under it
        _KKSU_WaterFilter("The surface lets through (rgb), w a sheet", Vector) = (1, 1, 1, 0)
        _KKSU_WaterFilm("The surface sends back (rgb, linear), a its texture: 0 none 1 alpha 2 filter", Vector) = (0, 0, 0, 0)
        _KKSU_WaterFilmMap("The layer's texture", 2D) = "white" {}
        _KKSU_WaterFilmST("The layer's texture tiling", Vector) = (1, 1, 0, 0)
        _KKSU_WaterRefract("Refraction (screen offset per ripple slope)", Float) = 0.02
        _KKSU_WaterDistort("Reflection offset per ripple slope", Float) = 0.025
        _KKSU_WaterSunRough("Roughness for the sun's glint", Float) = 0.06
        // 2026-12-13: the water's short side (m): no wave longer than a tenth of it grows (a pool, a brook)
        _KKSU_WaterFetch("Short side (m)", Float) = 1000
        _KKSU_WaterWaves("1: the spectrum's waves (a map's own water); 0: its author's ripples (a placed water item)", Float) = 1
        _KKSU_HasRipples("Ripples: 0 none of its own, 1 a normal map, 2 a noise texture", Float) = 0
        _KKSU_WaterNoiseMean("The noise texture's mean", Float) = 0.5
        // 0: the reflection rays do not know this surface (more than four waters): what they traced at its pixels is another's
        _KKSU_WaterTraced("Met by the reflection rays", Float) = 1
    }

    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "IgnoreProjector" = "True" }

        // what lies behind the water, once a frame for all water using this name
        GrabPass { "_KKSU_WaterGrab" }

        Pass
        {
            Name "FORWARD"
            Tags { "LightMode" = "ForwardBase" }
            ZWrite Off
            Cull Off

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"
            #include "../KKSUMipBias.cginc" // 2026-11-13: tex2D with the super resolution mip bias
            #include "../KKSULights.cginc"

            sampler2D _KKSU_WaterNormal, _KKSU_WaterFilmMap;
            sampler2D _KKSU_WaterGrab;
            float _KKSU_WaterNormalScale, _KKSU_WaterTiling, _KKSU_WaterRefract, _KKSU_WaterDistort, _KKSU_WaterSunRough, _KKSU_HasRipples, _KKSU_WaterTraced, _KKSU_WaterNoiseMean;
            float _KKSU_WaterAlpha; // 2026-11-14: > 0 the water rough by the wind (0 a flat mirror), RtBridgePlugin.SendWaterRoughness
            float _KKSU_WaterWind, _KKSU_WaterFetch; // 2026-12-13: m/s; the short side (m)
            float _KKSU_WaterWaves; // 2026-12-13: 1 the spectrum's waves (a map's own water), 0 its author's ripples (a placed item keeps its look)

            // 2026-12-13 (the look line: the sea, the pool, the brook frosted glass - Cox and Munk's whole-sea slope variance given to
            // every pixel at any distance): only the waves shorter than this pixel's footprint are roughness, as the rays take it
            // (RtShaders.hlsl WaterAlphaAt): an even slope spectrum per octave from the wind's peak (limited by the fetch) to 1500 rad/m
            float4 _KKSU_WaterWindDir; // 2026-12-13: xy the wind's direction over the water (world xz), z 1: the reference (no waves, Fresnel by all the slopes; [Debug] Water reference by total slope)

            // the whole water's slope variance (the waves the fetch lets grow)
            float WaterSigma2(out float k0)
            {
                float wind = max(_KKSU_WaterWind, 0.25);
                const float k1 = 1500.0;
                float kOpen = 9.81 / (wind * wind);
                k0 = min(max(kOpen, 6.2831853 / (0.1 * max(_KKSU_WaterFetch, 0.5))), k1 * 0.5);
                return (0.003 + 0.00512 * wind) * saturate(log(k1 / k0) / log(k1 / kOpen));
            }

            float WaterAlphaAt(float footprint)
            {
                const float k1 = 1500.0;
                float k0;
                float sigma2 = WaterSigma2(k0);
                float kw = 3.14159265 / max(footprint, 1e-5);
                float unresolved = saturate(log(k1 / kw) / log(k1 / k0));
                return max(sqrt(unresolved * sigma2), 0.015);
            }

            // 2026-12-13: the waves one sees, the same twelve as the rays' (RtShaders.hlsl WaterWaveSlope): log-spaced from the peak to
            // 1500 rad/m, an even share of the slope variance each, about the wind within 70 degrees, at their gravity-capillary speed;
            // those finer than the pixel fade out (their share is its roughness, WaterAlphaAt). dh/dx, dh/dz
            float2 WaterWaveSlope(float2 xz, float k0, float sigma2, float kw, out float2 coarse)
            {
                const float k1 = 1500.0;
                float span = log(k1 / k0);
                float stepK = span / 12.0;
                float share = sqrt(2.0 * sigma2 * stepK / max(span, 1e-4));
                float2 wind = _KKSU_WaterWindDir.xy;
                float2 slope = float2(0.0, 0.0);
                coarse = float2(0.0, 0.0);
                [loop]
                for (int i = 0; i < 12; i++)
                {
                    float lk = log(k0) + (i + 0.5) * stepK;
                    float keep = saturate((log(kw) - lk) / stepK + 0.5);
                    float keepCoarse = saturate((log(kw * 0.125) - lk) / stepK + 0.5);
                    if (keep <= 0.0)
                        break;
                    float k = exp(lk);
                    float turn = (frac(i * 0.6180340) - 0.5) * 2.443461;
                    float s, c;
                    sincos(turn, s, c);
                    float2 d = float2(wind.x * c - wind.y * s, wind.x * s + wind.y * c);
                    float omega = sqrt(9.81 * k + 7.28e-5 * k * k * k);
                    float phase = k * dot(d, xz) - omega * _Time.y + i * 2.3999632;
                    slope += d * (share * keep * cos(phase));
                    coarse += d * (share * keepCoarse * cos(phase));
                }
                return slope;
            }

            // the ripples moving under the upscaler: no sharper mip than the frame's own size (the look line's 3368def)
            #define WATER_TEX(s, t) tex2Dbias(s, float4((t).xy, 0.0, 0.0))
            float4 _KKSU_WaterSpeed, _KKSU_WaterSigma, _KKSU_WaterLeast, _KKSU_WaterBody, _KKSU_WaterFilm, _KKSU_WaterFilter, _KKSU_WaterFilmST;

            float4 _KKSU_RTReflectionSize;
            Texture2D _KKSU_RTReflection;
            float4 _KKSU_RTIndirectSize;
            Texture2D _KKSU_RTIndirect;
            float4 _KKSU_RoomGI;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 worldPos : TEXCOORD0;
                float4 screenPos : TEXCOORD1;
                float4 grabPos : TEXCOORD2;
                float2 uv : TEXCOORD3;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.screenPos = ComputeScreenPos(o.pos);
                o.grabPos = ComputeGrabScreenPos(o.pos);
                o.uv = v.uv * _KKSU_WaterFilmST.xy + _KKSU_WaterFilmST.zw;
                return o;
            }

            float4 Reflection(float2 uv)
            {
                if (_KKSU_RTReflectionSize.z < 0.5 || _KKSU_RTReflectionSize.x < 1.0)
                    return float4(0.0, 0.0, 0.0, 0.0);
                int2 last = int2(_KKSU_RTReflectionSize.xy) - 1;
                float2 p = saturate(uv) * _KKSU_RTReflectionSize.xy - 0.5;
                int2 b = int2(floor(p));
                float2 f = p - float2(b);
                float4 a00 = _KKSU_RTReflection.Load(int3(clamp(b, int2(0, 0), last), 0));
                float4 a10 = _KKSU_RTReflection.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0));
                float4 a01 = _KKSU_RTReflection.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0));
                float4 a11 = _KKSU_RTReflection.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0));
                float w00 = (1.0 - f.x) * (1.0 - f.y) * a00.a, w10 = f.x * (1.0 - f.y) * a10.a;
                float w01 = (1.0 - f.x) * f.y * a01.a, w11 = f.x * f.y * a11.a;
                float total = w00 + w10 + w01 + w11;
                if (total < 1e-3)
                    return float4(0.0, 0.0, 0.0, 0.0);
                return float4(max((a00.rgb * w00 + a10.rgb * w10 + a01.rgb * w01 + a11.rgb * w11) / total, 0.0), saturate(total * 1.5));
            }

            // the light reaching the bottom from around (the ray-traced indirect light there)
            float3 IndirectAt(float2 uv)
            {
                if (_KKSU_RoomGI.x < 0.5 || _KKSU_RTIndirectSize.x < 1.0)
                    return float3(0.0, 0.0, 0.0);
                int2 texel = clamp(int2(saturate(uv) * _KKSU_RTIndirectSize.xy), int2(0, 0), int2(_KKSU_RTIndirectSize.xy) - 1);
                return max(_KKSU_RTIndirect.Load(int3(texel, 0)).rgb, 0.0);
            }

            float4 frag(v2f i) : SV_Target
            {
                float2 suv = i.screenPos.xy / i.screenPos.w;
                // the pixel's footprint on the water (its derivatives: stretched along the view at a grazing angle)
                float3 dwx = ddx(i.worldPos), dwy = ddy(i.worldPos);
                float footprint = sqrt(max(length(dwx) * length(dwy), 1e-10));
                float waterAlpha = _KKSU_WaterAlpha > 0.0 ? WaterAlphaAt(footprint) : 0.0;
                // the spectrum's waves on a map's own water; a water placed in the scene keeps its author's ripples (as its colour)
                bool wavy = _KKSU_WaterAlpha > 0.0 && _KKSU_WaterWaves > 0.5;
                // 2026-12-13: the waves one sees, as the rays have them (WaterWaveSlope): the surface's normal here, the roughness
                // the rest. Their tilt is what spreads the mirror over the sky (the evening sea no longer only the bright horizon)
                float2 waveSlope = float2(0.0, 0.0);
                if (wavy && _KKSU_WaterWindDir.z > 0.5)
                {
                    float k0;
                    waterAlpha = sqrt(WaterSigma2(k0));
                }
                else if (wavy)
                {
                    float k0;
                    float sigma2 = WaterSigma2(k0);
                    float2 coarse;
                    waveSlope = WaterWaveSlope(i.worldPos.xz, k0, sigma2, 3.14159265 / max(footprint, 1e-5), coarse);
                    // a face turned away so far that it mirrors into the water is hidden behind the wave before it: one sees a face
                    // turned toward one there, the slope along the view turned round - told by the waves 16 pixels long and longer,
                    // so the turn follows the crests (as the rays have it, RtShaders.hlsl)
                    float3 toEye = normalize(_WorldSpaceCameraPos - i.worldPos);
                    if (toEye.y > 0.0 && reflect(-toEye, normalize(float3(-coarse.x, 1.0, -coarse.y))).y < 0.02)
                    {
                        float2 along = normalize(-toEye.xz + float2(1e-6, 0.0));
                        waveSlope += -2.0 * dot(coarse, along) * along;
                    }
                }
                // ripples: two layers of the map's normal texture drifting across each other (else a few sine swells)
                float2 w = i.worldPos.xz / max(_KKSU_WaterTiling, 0.1);
                float2 slope;
                if (_KKSU_HasRipples > 1.5)
                {
                    // a grey noise drifting against itself, as a heat haze bends the picture by it (the game's own sea and river)
                    float2 drift = _Time.y * _KKSU_WaterSpeed.xy;
                    float2 at = w.yx * 0.83 + float2(0.37, 0.61);
                    slope = float2(WATER_TEX(_KKSU_WaterNormal, w + drift).r + WATER_TEX(_KKSU_WaterNormal, w - drift.yx).r,
                                   WATER_TEX(_KKSU_WaterNormal, at + drift).r + WATER_TEX(_KKSU_WaterNormal, at - drift.yx).r) - 2.0 * _KKSU_WaterNoiseMean;
                    slope *= _KKSU_WaterNormalScale;
                }
                else if (_KKSU_HasRipples > 0.5)
                {
                    float3 n1 = UnpackNormal(WATER_TEX(_KKSU_WaterNormal, w + _Time.y * _KKSU_WaterSpeed.xy));
                    float3 n2 = UnpackNormal(WATER_TEX(_KKSU_WaterNormal, w * 1.73 + _Time.y * _KKSU_WaterSpeed.zw));
                    slope = (n1.xy + n2.xy) * 0.5 * _KKSU_WaterNormalScale;
                }
                else
                    slope = float2(sin(w.x * 6.28 + _Time.y * 1.3) + sin(w.y * 4.1 - _Time.y), cos(w.y * 5.3 + _Time.y * 1.1)) * 0.04 * _KKSU_WaterNormalScale;
                // 2026-12-13: how much the ripples' slope changes within this pixel (specular anti-aliasing, Kaplanyan et al. 2016):
                // the sun's glint spread by it. A heat-haze noise of slopes a few pixels wide glinted pixel by pixel once the water
                // was no longer rough everywhere - a sea of white specks
                float2 shown = wavy ? waveSlope : slope;
                float2 sdx = ddx(shown), sdy = ddy(shown);
                float slopeSpread = min(0.5 * (dot(sdx, sdx) + dot(sdy, sdy)), 0.18);
                float3 n = wavy ? normalize(float3(-waveSlope.x, 1.0, -waveSlope.y)) : normalize(float3(slope.x, 1.0, slope.y));
                float3 v = normalize(_WorldSpaceCameraPos - i.worldPos);
                // the finer waves still turning its mirror into the water: the mirror lifted to just over the horizon (as the rays)
                if (wavy && v.y > 0.0)
                {
                    float3 lifted = reflect(-v, n);
                    if (lifted.y < 0.02)
                    {
                        lifted = normalize(float3(lifted.x, 0.0, lifted.z)) * 0.9998 + float3(0.0, 0.02, 0.0);
                        n = normalize(normalize(lifted) + v);
                    }
                }
                // seen from below (under water) the surface turns round
                if (v.y < 0.0)
                    n = -n;
                float cosV = saturate(dot(n, v));
                float fresnel = 0.02 + 0.98 * pow(1.0 - cosV, 5.0);
                // 2026-11-14: a sea rough by the wind (Cox-Munk slopes, _KKSU_WaterAlpha from the bridge; 0: a flat mirror as
                // before): what it mirrors is a rough surface's directional albedo against the mean surface - Karis' fit of
                // the GGX split-sum term (F0 0.02 for water) - not the flat Fresnel of a ripple a far pixel averages away
                // (the far sea at a grazing angle mirrored nearly all of the horizon's sky: as white as it)
                // (2026-12-13: about the wave's normal, by the roughness of the waves the pixel cannot show)
                if (waterAlpha > 0.0)
                {
                    float cosM = saturate(abs(dot(n, v)));
                    float rough = sqrt(waterAlpha);
                    float4 rr = rough * float4(-1.0, -0.0275, -0.572, 0.022) + float4(1.0, 0.0425, 1.04, -0.04);
                    float a004 = min(rr.x * rr.x, exp2(-9.28 * cosM)) * rr.x + rr.y;
                    float2 ab = float2(-1.04, 1.04) * a004 + rr.zw;
                    fresnel = saturate(0.02 * ab.x + ab.y);
                }

                // what the surface mirrors: the ray-traced reflection, else the light around (2026-12-12: not the reflection probe,
                // which holds Unity's light and not the scene's: a night pond the rays did not know came out white)
                // (the rays' reflection has the waves in it already: no offset by them here)
                float4 traced = Reflection(suv + (wavy ? float2(0.0, 0.0) : slope * _KKSU_WaterDistort));
                traced.a *= _KKSU_WaterTraced;
                float3 mirrored = lerp(IndirectAt(suv), traced.rgb, traced.a) * KKSU_UnifiedExposure();

                // the lights' glints (GGX, the ripples' roughness) where they reach the water, and the light they send into it.
                // 2026-12-12: each of the four lights, as every surface takes them; light 0 alone was taken for the sun until now,
                // and in the studio light 0 is the character light, level with the ground: the sun neither lit a pond nor glinted
                float3 glint = float3(0.0, 0.0, 0.0);
                float3 direct = float3(0.0, 0.0, 0.0);
                float4 visibility = KKSU_LightVisibility(suv);
                int count = (int)_KKSU_LightParams.x;
                [loop]
                for (int k = 0; k < 4; k++)
                {
                    if (k >= count)
                        break;
                    float3 toLight;
                    float3 light = KKSU_LightAt(k, i.worldPos, toLight) * visibility[k];
                    if (k == 0 && _KKSU_LightParams.y > 0.5)
                        light *= _KKSU_LightParams.z;
                    if (max(light.r, max(light.g, light.b)) <= 0.0 || toLight.y <= 0.0)
                        continue;
                    direct += light * saturate(toLight.y);
                    float3 hv = normalize(toLight + v);
                    float a = max(max(_KKSU_WaterSunRough, waterAlpha), 0.01); // the glitter spreads with the wind's slopes
                    a = sqrt(a * a + slopeSpread);
                    float a2 = a * a;
                    float nh = saturate(dot(n, hv));
                    float d = a2 / (3.14159265 * pow(nh * nh * (a2 - 1.0) + 1.0, 2.0));
                    float fs = 0.02 + 0.98 * pow(1.0 - saturate(dot(hv, v)), 5.0);
                    glint += light * d * fs * saturate(dot(n, toLight)) / max(4.0 * cosV, 0.05) * KKSU_UnifiedExposure();
                }

                // through the water: the bottom (refracted) losing red first along the path, and the water's own light
                int2 last = int2(max(_KKSU_LightMaskSize.xy, 1.0)) - 1;
                int2 texel = clamp(int2(saturate(suv) * _KKSU_LightMaskSize.xy), int2(0, 0), last);
                float surfaceEye = -mul(UNITY_MATRIX_V, float4(i.worldPos, 1.0)).z;
                float bottomEye = _KKSU_LightMaskSize.x >= 1.0 ? LinearEyeDepth(KKSU_SceneDepthRaw(texel)) : surfaceEye + 2.0;
                float path = clamp(bottomEye - surfaceEye, 0.0, 200.0);
                // the ripples bend the view of the bottom: not where that would show something standing in front of the water (its
                // depth nearer than the surface), and the water's path is that of the point seen
                float2 bend = slope * _KKSU_WaterRefract * saturate(path);
                float2 seen = saturate(suv + float2(bend.x, _ProjectionParams.x < 0.0 ? bend.y : -bend.y)); // the mask's rows, the grab's bend
                float seenEye = _KKSU_LightMaskSize.x >= 1.0 ? LinearEyeDepth(KKSU_SceneDepthRaw(clamp(int2(seen * _KKSU_LightMaskSize.xy), int2(0, 0), last))) : bottomEye;
                if (seenEye < surfaceEye)
                    bend = float2(0.0, 0.0);
                else
                    path = clamp(seenEye - surfaceEye, 0.0, 200.0);
                if (_KKSU_WaterFilter.w > 0.5 && path > 60.0)
                    path = 0.0;
                float3 transmit = lerp(_KKSU_WaterLeast.rgb, float3(1.0, 1.0, 1.0), exp(-_KKSU_WaterSigma.rgb * path));
                float3 bottom = tex2D(_KKSU_WaterGrab, i.grabPos.xy / i.grabPos.w + bend).rgb;
                // the light in the water: the lights' and what comes from around. The latter is known at the bottom only, where the
                // bottom's own colour has bounced into it (a pond over grass turned green): half its colour, all its brightness
                float3 around = IndirectAt(suv);
                around = lerp(dot(around, float3(0.2126, 0.7152, 0.0722)).xxx, around, 0.5);
                float3 lightIn = (around + direct) * KKSU_UnifiedExposure();
                float3 below = bottom * transmit + _KKSU_WaterBody.rgb * lightIn * (1.0 - transmit);
                // what lies on the surface itself, whatever the depth under it (a painted water, a film)
                float3 filter = _KKSU_WaterFilter.rgb, film = _KKSU_WaterFilm.rgb;
                if (_KKSU_WaterFilm.a > 0.5)
                {
                    float4 drawn = tex2D(_KKSU_WaterFilmMap, i.uv);
                    filter = _KKSU_WaterFilm.a > 1.5 ? drawn.rgb : lerp(float3(1.0, 1.0, 1.0), filter, drawn.a);
                    film = _KKSU_WaterFilm.a > 1.5 ? film : film * drawn.rgb * drawn.a;
                }
                below = below * filter + film * lightIn;

                // ([Debug] Water reference by total slope: the rays carry each facet's own Fresnel already)
                float mirrorShare = wavy && _KKSU_WaterWindDir.z > 0.5 ? 1.0 : fresnel;
                return float4(mirrorShare * mirrored + glint + (1.0 - fresnel) * below, 1.0);
            }
            ENDCG
        }
    }
    Fallback Off
}
