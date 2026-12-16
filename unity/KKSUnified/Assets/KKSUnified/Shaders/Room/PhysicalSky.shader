// KKS Unified, 0.9.29: the sky as the rays see it. Under the physical sky (outdoors under the sun) the bridge puts this in
// place of the map's skybox: the same CIE clear sky (ISO 15469 type 12) brightness by direction and the same hues as the
// sky light the rays bring into the shade (RtShaders.hlsl SkyRadiance), in the same units, so the visible sky and the light
// it gives agree; the sun a disc 0.53 degrees across. The camera's exposure and film curve follow as for everything else.
// Before: the map's painted sky, a deep saturated blue of its own brightness, unrelated to the light in the picture.
Shader "KKSUnified/PhysicalSky"
{
    Properties
    {
    }

    SubShader
    {
        Tags { "Queue" = "Background" "RenderType" = "Background" "PreviewType" = "Skybox" }
        Cull Off
        ZWrite Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"
            #include "../KKSUClouds.cginc"

            float4 _KKSU_SkyUp;      // rgb the map's zenith colour (linear, as sent to the rays)
            float4 _KKSU_SkyHorizon; // rgb the horizon's
            float4 _KKSU_SkyGround;  // rgb below the horizon
            float4 _KKSU_SkySun;     // xyz towards the sun, w the CIE scale times the sky light setting
            float4 _KKSU_SkySunColor; // rgb the sun's light (Unity light colour x intensity), w 1 while set
            // 0.9.97: a night: x 1, y the stars' scale (drawn radiance per cd/m2: pi x the night's range / lux per unit), z the
            // moon's light (as a Unity light colour: its illuminance over pi, drawn), w 1 when the moon is up
            float4 _KKSU_SkyNight;
            // 0.10.16: the cloud layer (KKSUClouds.cginc): x coverage, y height, zw the wind's drift; the shape: x size, y the clouds'
            // depth over their base (m), z shadows, w 1 on
            float4 _KKSU_Clouds;
            float4 _KKSU_CloudShape;

            struct appdata
            {
                float4 vertex : POSITION;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 dir : TEXCOORD0;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.dir = mul((float3x3)unity_ObjectToWorld, v.vertex.xyz);
                return o;
            }

            float CieClearSky(float cosTheta, float gamma, float cosGamma)
            {
                float gradation = 1.0 - exp(-0.32 / max(cosTheta, 0.02));
                float indicatrix = 1.0 + 10.0 * (exp(-3.0 * gamma) - exp(-3.0 * 1.5707963)) + 0.45 * cosGamma * cosGamma;
                return gradation * indicatrix;
            }

            float Luma(float3 c)
            {
                return dot(c, float3(0.2126, 0.7152, 0.0722));
            }

            uint Hash(uint3 v)
            {
                uint h = v.x * 0x8DA6B343u ^ v.y * 0xD8163841u ^ v.z * 0xCB1AB31Fu;
                h ^= h >> 16;
                h *= 0x7FEB352Du;
                h ^= h >> 15;
                h *= 0x846CA68Bu;
                h ^= h >> 16;
                return h;
            }

            // 0.9.97: the stars, as they are: points of light. About 5000 down to magnitude 6 over the whole sphere (a cell of
            // a 256 x 256 grid on each cube face holds one with a chance of 1.3 %), their magnitudes as the sky's counts go
            // (three times as many for each magnitude fainter), their illuminance 2.54 microlux at magnitude 0, each spread over
            // about a pixel (a Gaussian as wide as the direction changes across a pixel: the same light at any resolution),
            // dimmed towards the horizon by the longer path through the air
            float3 Stars(float3 d, float scale, float pixel)
            {
                float3 a = abs(d);
                uint face;
                float2 uv;
                if (a.x >= a.y && a.x >= a.z) { uv = d.yz / a.x; face = d.x > 0.0 ? 0u : 1u; }
                else if (a.y >= a.z) { uv = d.xz / a.y; face = d.y > 0.0 ? 2u : 3u; }
                else { uv = d.xy / a.z; face = d.z > 0.0 ? 4u : 5u; }
                const float cells = 256.0;
                float2 g = (uv * 0.5 + 0.5) * cells;
                float2 cell = floor(g);
                // the pixel's angular size from the caller (derivatives taken in uniform flow: inside the branches below the
                // horizon test they came out 0 and every star shrank to a tenth of a pixel, missed by the pixels' centres)
                float sigma = max(pixel * 0.6, 2e-5);
                float3 sum = float3(0.0, 0.0, 0.0);
                for (int y = -1; y <= 1; y++)
                    for (int x = -1; x <= 1; x++)
                    {
                        float2 c = cell + float2(x, y);
                        uint h = Hash(uint3(uint2(c + 4096.0), face));
                        if (float(h & 0xFFFFu) / 65536.0 > 0.0127)
                            continue;
                        uint h2 = Hash(uint3(h, 17u, face));
                        uint h3 = Hash(uint3(h2, 29u, face));
                        float2 at = (c + float2(float(h2 & 0xFFFFu), float(h2 >> 16)) / 65536.0) / cells * 2.0 - 1.0;
                        float3 s;
                        if (face < 2u) s = float3(face == 0u ? 1.0 : -1.0, at.x, at.y);
                        else if (face < 4u) s = float3(at.x, face == 2u ? 1.0 : -1.0, at.y);
                        else s = float3(at.x, at.y, face == 4u ? 1.0 : -1.0);
                        s = normalize(s);
                        float u = max(float(h3 & 0xFFFFu) / 65536.0, 1e-4);
                        float magnitude = max(6.0 + 2.0 * log10(u), -1.5);
                        float lux = 2.54e-6 * pow(10.0, -0.4 * magnitude);
                        float3 offAxis = cross(d, s);
                        float theta2 = dot(offAxis, offAxis);
                        if (dot(d, s) <= 0.0 || theta2 > 25.0 * sigma * sigma)
                            continue;
                        float spread = exp(-0.5 * theta2 / (sigma * sigma)) / (6.2831853 * sigma * sigma);
                        float t = float(h3 >> 16) / 65536.0;
                        float3 tint = lerp(float3(0.82, 0.92, 1.12), float3(1.12, 0.95, 0.78), t);
                        sum += tint * lux * spread;
                    }
                float airmass = 1.0 / max(d.y, 0.05);
                return sum * scale * exp(-0.25 * (airmass - 1.0));
            }

            float4 frag(v2f i) : SV_Target
            {
                float3 d = normalize(i.dir);
                float pixel = length(fwidth(d));
                float3 sun = normalize(_KKSU_SkySun.xyz);
                // 0.9.97: a night: the sky the moon lights (the same colours the rays get, as faint as the ground it lights:
                // no sky is brighter than the ground without light pollution), the stars, the moon's disc
                if (_KKSU_SkyNight.x > 0.5)
                {
                    float towardHorizonN = 1.0 - exp(-0.2 * (1.0 / max(abs(d.y), 0.01) - 1.0));
                    float3 night = d.y <= 0.0 ? lerp(_KKSU_SkyHorizon.rgb, _KKSU_SkyGround.rgb, saturate(-d.y * 4.0))
                                              : lerp(_KKSU_SkyUp.rgb, _KKSU_SkyHorizon.rgb, towardHorizonN);
                    if (d.y > 0.0)
                    {
                        night += Stars(d, _KKSU_SkyNight.y, pixel);
                        // the moon: its light spread over its disc (0.52 degrees), slightly warm
                        if (_KKSU_SkyNight.w > 0.5 && dot(d, sun) > 0.9999897)
                            night += min(_KKSU_SkyNight.z * (3.14159265 / 6.5e-5), 200.0) * float3(1.0, 0.96, 0.88);
                    }
                    return float4(night, 1.0);
                }
                if (d.y <= 0.0)
                {
                    // below the horizon: the horizon's haze fading into the ground's colour
                    float3 horizonAt = lerp(_KKSU_SkyHorizon.rgb, _KKSU_SkyUp.rgb, 0.0);
                    float3 ground = _KKSU_SkyGround.rgb;
                    return float4(lerp(horizonAt, ground, saturate(-d.y * 4.0)), 1.0);
                }
                // 0.9.73: the hue from the zenith to the horizon as a clear sky's (Perez's chromaticity gradation, as the rays'
                // SkyRadiance): most of the change below 20 degrees. The straight blend by the sine left the sky at 20 - 30
                // degrees half way to the horizon's pale hue (the beach's grey-white sky)
                float towardHorizon = 1.0 - exp(-0.2 * (1.0 / max(d.y, 0.01) - 1.0));
                float3 base = lerp(_KKSU_SkyUp.rgb, _KKSU_SkyHorizon.rgb, towardHorizon);
                float cosGamma = clamp(dot(d, sun), -1.0, 1.0);
                float gamma = acos(cosGamma);
                float3 hue = base / max(Luma(base), 1e-5);
                // 0.9.74: round the sun, and along the horizon on its side when it is low, the sun's own hue (as the rays'
                // SkySunTint in RtShaders.hlsl); was white round the sun
                float halo = 0.6 * exp(-2.5 * gamma);
                float low = saturate(1.0 - sun.y / 0.35);
                float across = length(d.xz) * length(sun.xz);
                float side = across > 1e-4 ? saturate(0.5 + 0.5 * dot(d.xz, sun.xz) / across) : 0.5;
                float band = 0.7 * towardHorizon * low * side * side;
                float3 sunHue = _KKSU_SkySunColor.w > 0.5 && Luma(_KKSU_SkySunColor.rgb) > 1e-4 ?
                    min(_KKSU_SkySunColor.rgb / Luma(_KKSU_SkySunColor.rgb), 4.0) : float3(1.0, 1.0, 1.0);
                hue = lerp(hue, sunHue, max(halo, band));
                hue /= max(Luma(hue), 1e-5);
                float3 sky = hue * CieClearSky(d.y, gamma, cosGamma) * _KKSU_SkySun.w;
                // the sun's disc: its light spread over its 6.8e-5 sr (Unity's light colour is irradiance over pi), capped:
                // far past white either way, the bloom spreads it
                if (_KKSU_SkySunColor.w > 0.5 && cosGamma > 0.9999892)
                    sky += min(_KKSU_SkySunColor.rgb * (3.14159265 / 6.8e-5), 200.0);
                // 0.10.16: the clouds in front (the same field the rays' sky and the sun's shadows come from); their shaded
                // bases lit by the clear sky straight up
                if (_KKSU_CloudShape.w > 0.5 && _KKSU_SkySunColor.w > 0.5)
                {
                    float cosZ = clamp(sun.y, -1.0, 1.0);
                    float3 zenith = _KKSU_SkyUp.rgb / max(Luma(_KKSU_SkyUp.rgb), 1e-5) * CieClearSky(1.0, acos(cosZ), cosZ) * _KKSU_SkySun.w;
                    float jitter = frac(52.9829189 * frac(dot(i.pos.xy, float2(0.06711056, 0.00583715))));
                    sky = KKSU_CloudySky(sky, d, _WorldSpaceCameraPos, sun, _KKSU_SkySunColor.rgb, zenith, _KKSU_Clouds, _KKSU_CloudShape, jitter, 24);
                }
                return float4(sky, 1.0);
            }
            ENDCG
        }
    }
    Fallback Off
}
