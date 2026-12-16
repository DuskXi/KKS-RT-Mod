// KKS Unified, 0.10.14: the glare of the eye and of a lens. The light scattered in the eye's media (and a camera's glass) round
// bright things: a lamp shade, a lit window, the sun and its glints glow, the brighter the wider. Made on the scene's light
// before the exposure and the film curve, so a lamp twenty times as bright as a white wall glows twenty times as much (the
// post-processing stack's bloom ran after the film curve, on a picture already squeezed to 0 - 1: white walls and lamps
// alike). No threshold: every pixel scatters the same small share, energy kept (the picture blended towards its glare by
// that share). A pyramid of halving pictures (Jimenez, "Next generation post processing in Call of Duty: Advanced Warfare"):
// 13-tap downsampling, tent upsampling added level by level; each wider level carrying the tail's share of the light (1:
// as much light in each doubling of the distance, the eye's veiling glare falling as about 1 / angle squared)
//   pass 0: the scene (full size) -> the first level: the air's light composited as the camera sees it, the brightest
//           pixels capped (the sun's disc would otherwise veil the whole picture), stored exposed (no overflow in half floats)
//   pass 1: a level -> the next smaller one
//   pass 2: a smaller level -> the one above it, added (Blend One One) times the tail's share
Shader "KKSUnified/CameraBloom"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    Texture2D _MainTex;
    SamplerState sampler_linear_clamp;
    float _KKSU_CameraExposure;
    float4 _KKSU_BloomShape; // x the tail's share per level, y the brightest exposed luminance kept
    Texture2D _KKSU_RTFog;
    float4 _KKSU_RTFogSize;

    float2 SourceTexel()
    {
        uint w, h;
        _MainTex.GetDimensions(w, h);
        return 1.0 / float2(max(w, 1u), max(h, 1u));
    }

    float3 Tap(float2 uv)
    {
        return _MainTex.SampleLevel(sampler_linear_clamp, uv, 0).rgb;
    }

    float Exposure()
    {
        return _KKSU_CameraExposure > 0.0 ? _KKSU_CameraExposure : 1.0;
    }

    // 2026-11-12: the camera target's marks (alpha 1 drawn by the scene, 0 the backdrop and the overlays made for the screen)
    Texture2D _KKSU_GlareMask;
    float _KKSU_GlareMaskOn;

    // the scene's light, exposed, its brightest capped
    float3 SceneTap(float2 uv)
    {
        float3 c = Tap(uv);
        c = all(isfinite(c)) ? max(c, 0.0) : float3(0.0, 0.0, 0.0);
        c *= Exposure();
        // 2026-11-12: what was made for the screen scatters at most as the display's white (its author saw it clipped there):
        // a studio sky dome on an HDR cubemap, shown as authored, was dozens of times over white and veiled the whole picture
        if (_KKSU_GlareMaskOn > 0.5)
        {
            float drawn = saturate(_KKSU_GlareMask.SampleLevel(sampler_linear_clamp, uv, 0).a);
            c = lerp(min(c, float3(1.0, 1.0, 1.0)), c, drawn);
        }
        float cap = _KKSU_BloomShape.y > 0.0 ? _KKSU_BloomShape.y : 256.0;
        float l = dot(c, float3(0.2126, 0.7152, 0.0722));
        return l > cap ? c * (cap / l) : c;
    }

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

    // 13 taps round the destination pixel (in the source's texels): four overlapping 2 x 2 boxes and the centre one
    #define KKSU_DOWN13(TAP)                                                                                             \
        float2 t = SourceTexel();                                                                                        \
        float3 A = TAP(uv + t * float2(-2.0, -2.0)), B = TAP(uv + t * float2(0.0, -2.0)), C = TAP(uv + t * float2(2.0, -2.0)); \
        float3 D = TAP(uv + t * float2(-1.0, -1.0)), E = TAP(uv + t * float2(1.0, -1.0));                                \
        float3 F = TAP(uv + t * float2(-2.0, 0.0)), G = TAP(uv), H = TAP(uv + t * float2(2.0, 0.0));                     \
        float3 I = TAP(uv + t * float2(-1.0, 1.0)), J = TAP(uv + t * float2(1.0, 1.0));                                  \
        float3 K = TAP(uv + t * float2(-2.0, 2.0)), L = TAP(uv + t * float2(0.0, 2.0)), M = TAP(uv + t * float2(2.0, 2.0)); \
        float3 sum = (D + E + I + J) * 0.125 + (A + B + F + G) * 0.03125 + (B + C + G + H) * 0.03125 +                  \
                     (F + G + K + L) * 0.03125 + (G + H + L + M) * 0.03125;

    float3 DownScene(float2 uv)
    {
        KKSU_DOWN13(SceneTap)
        // through the air as the camera sees it (the air's light is smooth: once, at the centre)
        if (_KKSU_RTFogSize.z > 0.5)
        {
            float4 air = AirLight(uv);
            if (all(isfinite(air)))
                sum = sum * saturate(air.a) + max(air.rgb, 0.0) * Exposure();
        }
        return sum;
    }

    float3 Down(float2 uv)
    {
        KKSU_DOWN13(Tap)
        return sum;
    }

    float3 Up(float2 uv)
    {
        float2 t = SourceTexel();
        float3 s = Tap(uv + t * float2(-1.0, -1.0)) + Tap(uv + t * float2(1.0, -1.0)) +
                   Tap(uv + t * float2(-1.0, 1.0)) + Tap(uv + t * float2(1.0, 1.0));
        s += 2.0 * (Tap(uv + t * float2(0.0, -1.0)) + Tap(uv + t * float2(-1.0, 0.0)) +
                    Tap(uv + t * float2(1.0, 0.0)) + Tap(uv + t * float2(0.0, 1.0)));
        s += 4.0 * Tap(uv);
        return s / 16.0;
    }

    float4 FragScene(v2f_img i) : SV_Target { return float4(DownScene(i.uv), 1.0); }
    float4 FragDown(v2f_img i) : SV_Target { return float4(Down(i.uv), 1.0); }
    float4 FragUp(v2f_img i) : SV_Target { return float4(Up(i.uv) * saturate(_KKSU_BloomShape.x), 0.0); }
    ENDCG

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment FragScene
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment FragDown
            ENDCG
        }

        Pass
        {
            Blend One One
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment FragUp
            ENDCG
        }
    }
    Fallback Off
}
