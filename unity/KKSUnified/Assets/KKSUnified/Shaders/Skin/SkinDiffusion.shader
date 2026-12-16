// KKS RT Bridge, stage 2 (the skin line): the skin's subsurface scattering in screen space (docs/skin/设计提案.md, milestone 1).
// The pre-pass (the SkinPlus shaders' KKSUSKINIRRADIANCE) left the skin's diffuse irradiance (rgb, exposed) and its view
// depth (a, metres; 0 where there is no skin) in a buffer. Pass 0 spreads it along x, pass 1 along y, with the
// Christensen-Burley normalized diffusion profile (2015): the energy within distance r of where the light entered is
// 1 - e^(-r/d) / 4 - 3 e^(-r/3d) / 4, each channel with its own shape distance d (_KKSU_SkinProfile, millimetres on the skin;
// red furthest), turned into pixels by the view depth. Fixed taps, denser near the centre, each weighing the profile's energy
// over its own stretch of distance: no noise, no history. A tap off the skin, or on skin at another depth (an arm in front of
// the body), gives the centre's light instead (Jimenez's "follow the surface"): nothing leaks across, the energy stays.
Shader "KKSUnified/SkinDiffusion"
{
    Properties
    {
        _MainTex ("", 2D) = "black" {}
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        CGINCLUDE
        #include "UnityCG.cginc"

        Texture2D _MainTex;
        float4 _MainTex_TexelSize;
        float4 _KKSU_SkinProfile; // xyz the shape distance d per channel (mm), w how far the kernel reaches (mm)
        float4 _KKSU_SkinProj;    // x tan(half the vertical field of view), y the target's height (px)

        static const int Taps = 12; // per side, beyond the centre's

        // the tissue at each pixel (the pre-pass's third target, KKPSkinIrradiance.cginc): r the lips' vermilion, g mucosa, 0..1;
        // the rest skin. Each its own profile (docs/skin/黏膜.md): the centre pixel's mixed by those shares, its shape distances
        // and reach (one profile a pixel, as Unreal's subsurface profiles; mixed, not picked, so the lips' soft border with the
        // skin stays soft)
        Texture2D _KKSU_SkinTissue;
        float4 _KKSU_SkinTissueOn;      // x 1: the tissue target is there this frame
        float4 _KKSU_SkinProfileLips;   // xyz the lips' shape distance d per channel (mm, scaled), w its reach (mm)
        float4 _KKSU_SkinProfileMucosa; // the same for mucosa

        // 2026-11-11 (the body looked like a hollow shell, not solid flesh): the deep tissue's component - the light that
        // goes through the dermis into the tissue beneath (subcutaneous fat: little absorption, strong scattering), spreads there
        // centimetres wide and comes back out reddened by the blood it passed twice. The profile is (1 - weight) x the skin's own
        // + weight x a wide Burley profile, per channel (a near and a far component, as Jimenez et al.'s separable subsurface
        // scattering; the layers as Donner and Jensen 2005's). Skin only, not the lips or mucosa (SkinScattering.cs, rule packs
        // skin.default deep)
        float4 _KKSU_SkinDeep;       // xyz its Burley shape distance d per channel (mm, scaled), w 1 on
        float4 _KKSU_SkinDeepWeight; // xyz its share of the remitted light per channel

        float3 BurleyEnergy(float r, float3 d)
        {
            return 1.0 - 0.25 * exp(-r / d) - 0.75 * exp(-r / (3.0 * d));
        }

        // the skin's share at a texel (1 - the lips' and mucosa's)
        float SkinShareAt(int2 p, int2 size)
        {
            if (_KKSU_SkinTissueOn.x < 0.5)
                return 1.0;
            uint w, h;
            _KKSU_SkinTissue.GetDimensions(w, h);
            int2 last = int2(max(w, 1u), max(h, 1u)) - 1;
            int2 t = clamp(int2((float2(p) + 0.5) * float2(w, h) / max(float2(size), float2(1.0, 1.0))), int2(0, 0), last);
            float2 m = saturate(_KKSU_SkinTissue.Load(int3(t, 0)).rg);
            return saturate(1.0 - m.x - m.y);
        }

        // the profile at a texel of a source of this size (the light around's is a quarter of the pre-pass's)
        float4 ProfileAt(int2 p, int2 size)
        {
            if (_KKSU_SkinTissueOn.x < 0.5)
                return _KKSU_SkinProfile;
            uint w, h;
            _KKSU_SkinTissue.GetDimensions(w, h);
            int2 last = int2(max(w, 1u), max(h, 1u)) - 1;
            int2 t = clamp(int2((float2(p) + 0.5) * float2(w, h) / max(float2(size), float2(1.0, 1.0))), int2(0, 0), last);
            float2 m = saturate(_KKSU_SkinTissue.Load(int3(t, 0)).rg);
            m /= max(m.x + m.y, 1.0);
            float skin = 1.0 - m.x - m.y;
            return _KKSU_SkinProfile * skin + _KKSU_SkinProfileLips * m.x + _KKSU_SkinProfileMucosa * m.y;
        }

        // grey: one kernel for all three channels, the red's (the widest). No pass uses it now: the light around (passes 3, 4) is
        // spread per channel as the lights' light is (2026-11-17, checked: the comment here had said otherwise)
        float4 Spread(float2 uv, int2 axis, bool grey)
        {
            int2 size = int2(_MainTex_TexelSize.zw);
            int2 p = clamp(int2(uv * _MainTex_TexelSize.zw), int2(0, 0), size - 1);
            float4 c = _MainTex.Load(int3(p, 0));
            if (c.a <= 0.0)
                return c;
            float z = c.a;
            // this buffer's own height (the light around is spread at a quarter of the size)
            float mmPerPixel = 2.0 * z * _KKSU_SkinProj.x / max(_MainTex_TexelSize.w, 1.0) * 1000.0;
            float4 profile = ProfileAt(p, size);
            float3 d = max(grey ? profile.xxx : profile.xyz, 1e-3);
            float reach = profile.w;
            // the deep component (skin only): its weights and distances; the kernel reaches as far as it does
            float3 wd = _KKSU_SkinDeep.w > 0.5 ? saturate(_KKSU_SkinDeepWeight.xyz) * SkinShareAt(p, size) : float3(0.0, 0.0, 0.0);
            float3 dd = max(grey ? _KKSU_SkinDeep.xxx : _KKSU_SkinDeep.xyz, 1e-3);
            if (dot(wd, float3(1.0, 1.0, 1.0)) > 1e-4)
                reach = max(reach, 12.0 * max(dd.x, max(dd.y, dd.z)));
            if (reach < 0.5 * mmPerPixel)
                return c; // all of the scattering under this one pixel
            const float stretches = Taps * Taps;
            // the centre keeps the energy of [0, reach / Taps^2]; tap k (both sides) that of [reach k^2, reach (k + 1)^2] / Taps^2
            float3 sum = c.rgb * ((1.0 - wd) * BurleyEnergy(reach / stretches, d) + wd * BurleyEnergy(reach / stretches, dd));
            [loop]
            for (int k = 1; k < Taps; k++)
            {
                float a = reach * (k * k) / stretches;
                float b = reach * ((k + 1) * (k + 1)) / stretches;
                float3 w = 0.5 * (1.0 - wd) * (BurleyEnergy(b, d) - BurleyEnergy(a, d));
                float3 wDeep = 0.5 * wd * (BurleyEnergy(b, dd) - BurleyEnergy(a, dd));
                // four samples across each stretch (its integral), not one at its middle: both lights carry the ray tracer's
                // grain (the soft shadows' visibility, the light around), and one sample a stretch on grain made streaks once
                // the second pass ran along the other axis (20261102_022655, the chin in 20261102_032110)
                const int samples = 4;
                [unroll]
                for (int m = 0; m < samples; m++)
                {
                    float rm = lerp(a, b, (m + 0.5) / samples);
                    int2 o = int2(round(axis * (rm / mmPerPixel)));
                    [unroll]
                    for (int side = -1; side <= 1; side += 2)
                    {
                        int2 q = clamp(p + o * side, int2(0, 0), size - 1);
                        float4 t = _MainTex.Load(int3(q, 0));
                        // the same skin: on it, and its depth no further off than the surface could bend over that distance
                        // the light comes under the skin the true distance, not the screen's: across a depth step (a crease,
                        // the collarbone, the neck over the chest) it travels sqrt(r^2 + dz^2), and the profile has fallen by
                        // e^(-(that - r) / d) more, per channel (blue least far). It was a linear tolerance of 2 r + 2 mm, the
                        // same for all three: light smeared across folds and close views lost their shape (20261102)
                        // the buffer holds depth in half floats, steps of z / 1024 (0.4 mm at 0.4 m, more than blue's 0.36 mm):
                        // two of them are no step in the skin (taken as one, they made streaks, 20261102_031324)
                        float dz = max(abs(t.a - z) * 1000.0 - z * 1000.0 / 512.0, 0.0);
                        float extra = sqrt(rm * rm + dz * dz) - rm;
                        float3 keep = t.a > 0.0 ? exp(-extra / d) : float3(0.0, 0.0, 0.0);
                        float3 keepDeep = t.a > 0.0 ? exp(-extra / dd) : float3(0.0, 0.0, 0.0);
                        sum += (w / samples) * lerp(c.rgb, t.rgb, keep) + (wDeep / samples) * lerp(c.rgb, t.rgb, keepDeep);
                    }
                }
            }
            return float4(sum / max((1.0 - wd) * BurleyEnergy(reach, d) + wd * BurleyEnergy(reach, dd), 1e-4), z);
        }
        ENDCG

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            float4 frag(v2f_img i) : SV_Target { return Spread(i.uv, int2(1, 0), false); }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            float4 frag(v2f_img i) : SV_Target { return Spread(i.uv, int2(0, 1), false); }
            ENDCG
        }

        // 2: the light around to a quarter of the size, each texel the mean of its 4 x 4 (the skin of the block's nearest
        // texel's depth only): its grain goes before the spread, whose sparse taps on grain made streaks (20261102_023830)
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            float4 frag(v2f_img i) : SV_Target
            {
                int2 size = int2(_MainTex_TexelSize.zw);
                int2 corner = int2(floor(i.uv * float2(size / 4))) * 4;
                float reference = 0.0;
                [unroll]
                for (int k = 0; k < 4; k++)
                {
                    float4 t = _MainTex.Load(int3(clamp(corner + int2(1 + (k & 1), 1 + (k >> 1)), int2(0, 0), size - 1), 0));
                    if (reference <= 0.0)
                        reference = t.a;
                }
                if (reference <= 0.0)
                    return float4(0.0, 0.0, 0.0, 0.0);
                float tolerance = 0.01 + 0.01 * reference;
                float3 sum = float3(0.0, 0.0, 0.0);
                float depth = 0.0, n = 0.0;
                [unroll]
                for (int y = 0; y < 4; y++)
                {
                    [unroll]
                    for (int x = 0; x < 4; x++)
                    {
                        float4 t = _MainTex.Load(int3(clamp(corner + int2(x, y), int2(0, 0), size - 1), 0));
                        if (t.a > 0.0 && abs(t.a - reference) < tolerance)
                        {
                            sum += t.rgb;
                            depth += t.a;
                            n += 1.0;
                        }
                    }
                }
                return float4(sum / n, depth / n);
            }
            ENDCG
        }

        // 3, 4: the light around at a quarter of the size, each channel its own distance as the lights' light (its grain
        // averaged away first: spread per channel at full size it turned into colour, the red's for all washed out the
        // shade beside the nose, 20261102_032110)
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            float4 frag(v2f_img i) : SV_Target { return Spread(i.uv, int2(1, 0), false); }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            float4 frag(v2f_img i) : SV_Target { return Spread(i.uv, int2(0, 1), false); }
            ENDCG
        }
    }
}
