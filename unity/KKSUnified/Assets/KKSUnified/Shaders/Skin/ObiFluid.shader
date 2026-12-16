// KKS RT Bridge, stage 2 (the skin line): the H scene's semen as a physical layer of milky liquid. KKS simulates it with Obi Fluid
// (Obi.dll: particles) and draws it in screen space: Obi.ObiFluidRenderer renders the particles' thickness (_Thickness, a; their
// colour in rgb), their depth (_FluidDepth, smoothed; 0 where there is none) and a copy of the picture behind (_Refraction), then
// blits its fluidMaterial over the camera's target. Its own shader ('Obi/Fluid/DielectricFluid') lights the fluid with Unity's
// reflection cubemap - under the bridge the sky, read at smoothness 0.7: the whole blob one flat sky-grey (2026-11-02: a
// separate blue-grey thing, not a layer on the skin). This shader takes its place (managed/ObiFluidShading.cs swaps the material's
// shader; [Skin] Obi fluid with bridge lighting off: Obi's own again).
//   - The liquid lies on the skin: the light it gets is the skin's under it, as the skin's pre-pass left it per pixel - the lights'
//     with their ray-traced visibility (_KKSU_SkinIrradiance) and the light around (_KKSU_SkinAround), exposed. Off the skin (a
//     stream in the air, over the sheets): the picture behind as if a surface of albedo 0.6 sent it.
//   - Its colour: a scattering slab over what is behind (Kubelka-Munk, as KKPNormals.cginc KKSU_LiquidLayerAlbedo: semen's
//     coagulum, sigma_s' 1.10 / 1.20 / 1.32 /mm (2026-11-04: the top of the estimate's range; S = 3/4 sigma_s' -
//     1/4 sigma_a; 0.51 / 0.60 / 0.73 before, 0.25 / 0.30 / 0.37 before the source's typo was found),
//     K = 2 sigma_a 0.0007 / 0.0001 / 0.0015 /mm; 2026-11-03, before
//     that 2 /mm and 0.03 - 0.08 /mm chosen by look), Obi's thickness taken to millimetres saturating (6 mm
//     in a blob's middle, a film at its rim): the light it scatters back, R x that light, and what it lets through, T^2 x the
//     picture behind. Obi's rgb is not read (its clear colour is white, alpha 0: Obi.FluidRenderingUtils): semen is white.
//   - Its surface: Obi's own normals (_Normals, rebuilt by Obi from its smoothed depth: the blob's curvature, where the highlights
//     are), signed or 0.5 n + 0.5 told apart by length, in view space turned to face the camera. Water-smooth (0.9), F0 0.02; the
//     lights' highlights as dark as the skin under it is shadowed; what it mirrors of the room: the light around, by its Fresnel; the
//     light into the layer what that leaves. The camera's axes come from the C# side (a blit has only its orthographic quad's).
//   - The skin's pre-pass is read at the scene's pixel for Obi's coordinates (row = uv.y x the height: Obi's blit runs its own pixel
//     rows the other way up), and the skin's facing there rebuilt from its depth one pixel across and up: the lights reach the blob
//     by its own facing (its lit and its shaded side), as shadowed as the skin under it is.
// Versions (2026-11-02, each checked in the game): 1 read Obi's rgb as the colour (it is not: the blob black in debug view 13) and
// took the normal from the thickness's slope (flat inside, a bright rim, like a debug view); 2 read the skin's light from the wrong
// rows (a dark blue-green blob, no highlights); 3 took the thickness as the gap between Obi's smoothed depth and the skin's (a film,
// no body); 4 chose the rows by a depth test that failed in the blit (every pixel off the skin, lit by the picture behind:
// cream-green, little body). Debug views (skin): 10 thickness, 11 Obi's normals, 12 the skin's facing under it, 13 colour, 14
// highlights and reflection.
Shader "KKSUnified/ObiFluid"
{
    Properties
    {
        _MainTex ("", 2D) = "black" {}
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            #include "UnityCG.cginc"
            #include "Lighting.cginc"
            #include "../KKSUnified.cginc"

            sampler2D _Thickness;
            sampler2D _Refraction;
            sampler2D _FluidDepth;
            sampler2D _Normals;
            // the camera's axes (a blit's own view is an orthographic quad): xyz right, up, forward; w of right and up the tangents of
            // half the field of view across and up
            float4 _KKSU_FluidRight, _KKSU_FluidUp, _KKSU_FluidForward, _KKSU_FluidScale;

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            v2f vert(appdata_img v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.texcoord;
                return o;
            }

            float3 LayerR(float mm, out float3 T)
            {
                // per mm, semen's coagulum (estimates): K = 2 sigma_a, S = 3/4 sigma_s' - 1/4 sigma_a (KKPNormals.cginc KKSU_LiquidLayerAlbedo)
                const float3 S = float3(0.8249, 0.9000, 0.9898), K = float3(0.00068, 0.00012, 0.00152); // sigma_s' 1.10 / 1.20 / 1.32 (2026-11-04)
                float3 a = 1.0 + K / S;
                float3 b = sqrt(a * a - 1.0);
                float3 x = b * S * max(mm, 0.0);
                float3 denom = a * sinh(x) + b * cosh(x);
                T = b / denom;
                return sinh(x) / denom;
            }

            float4 frag(v2f i) : SV_Target
            {
                float4 thick = tex2D(_Thickness, i.uv);
                float fluidRaw = tex2D(_FluidDepth, i.uv).r;
                if (thick.a <= 1e-4 || fluidRaw == 0.0 || !all(isfinite(thick)))
                    discard;
                float3 behind = tex2D(_Refraction, i.uv).rgb;
                float exposure = KKSU_UnifiedExposure();
                float3 right = _KKSU_FluidRight.xyz, up = _KKSU_FluidUp.xyz, forward = _KKSU_FluidForward.xyz;
                float tanX = max(_KKSU_FluidRight.w, 1e-3), tanY = max(_KKSU_FluidUp.w, 1e-3);
                float3 ray = forward + (i.uv.x * 2.0 - 1.0) * tanX * right + (i.uv.y * 2.0 - 1.0) * tanY * up; // eye depth 1 along it
                float3 v = -normalize(ray);

                // the skin under it, as its pre-pass drew it: the scene's pixel at Obi's own coordinates, row = uv.y x the height (the
                // scene draws into the camera's texture bottom row first). Obi's blit runs its pixel rows the other way: read at its own
                // SV_Position (version 2) the light of the wall above came back, a dark blue-green blob; a depth test to choose (versions
                // 3 and 4) failed in the blit and left every pixel off the skin, the blob lit by the picture behind
                uint sw, sh;
                _KKSU_SkinIrradiance.GetDimensions(sw, sh);
                int2 last = int2(max(sw, 1u), max(sh, 1u)) - 1;
                int2 px = clamp(int2(i.uv * float2(sw, sh)), int2(0, 0), last);
                float4 lit = _KKSU_SkinIrradiance.Load(int3(px, 0));
                bool onSkin = _KKSU_SkinSSS.x > 0.5 && lit.a > 0.0 && all(isfinite(lit));
                float skinEye = onSkin ? lit.a : 1.0;
                float3 position = _WorldSpaceCameraPos.xyz + ray * skinEye; // close enough for the lights: it lies on what is behind
                // the skin's own facing there, from its depth one pixel across and one up: what share of the lights reaches it unshadowed
                float3 nSkin = v;
                if (onSkin)
                {
                    float2 du = float2(1.0 / max(sw, 1u), 1.0 / max(sh, 1u));
                    float4 litX = _KKSU_SkinIrradiance.Load(int3(clamp(px + int2(1, 0), int2(0, 0), last), 0));
                    float4 litY = _KKSU_SkinIrradiance.Load(int3(clamp(px + int2(0, 1), int2(0, 0), last), 0));
                    float tolerance = 0.01 + 0.02 * skinEye;
                    if (litX.a > 0.0 && litY.a > 0.0 && abs(litX.a - skinEye) < tolerance && abs(litY.a - skinEye) < tolerance)
                    {
                        float3 rayX = ray + 2.0 * du.x * tanX * right, rayY = ray + 2.0 * du.y * tanY * up;
                        float3 c = cross(rayX * litX.a - ray * skinEye, rayY * litY.a - ray * skinEye);
                        if (dot(c, c) > 1e-20)
                            nSkin = normalize(dot(c, v) < 0.0 ? -c : c);
                    }
                }

                // its surface: Obi's own normals, rebuilt from its smoothed depth - the blob's curvature. Stored signed or as 0.5 n + 0.5
                // (told apart by length), in view space; its depth axis turned to face the camera
                float3 s = tex2D(_Normals, i.uv).xyz;
                if (abs(length(s) - 1.0) > 0.15)
                    s = s * 2.0 - 1.0;
                float3 n = s.x * right + s.y * up - s.z * forward;
                if (dot(n, v) < 0.0)
                    n = s.x * right + s.y * up + s.z * forward;
                n = dot(n, n) > 0.01 && all(isfinite(n)) ? normalize(n) : v;

                // the light it gets: the skin's under it (the lights with their ray-traced visibility, the light around); off the skin
                // the picture behind as if a surface of albedo 0.6 sent it
                float3 around = float3(0.0, 0.0, 0.0);
                if (onSkin && _KKSU_SkinLook.y > 0.5)
                {
                    uint w, h;
                    _KKSU_SkinAround.GetDimensions(w, h);
                    int2 q = clamp(int2((float2(px) + 0.5) * (float2(w, h) / float2(max(sw, 1u), max(sh, 1u)))), int2(0, 0), int2(w, h) - 1);
                    float4 a = _KKSU_SkinAround.Load(int3(q, 0));
                    around = a.a > 0.0 && all(isfinite(a.rgb)) ? max(a.rgb, 0.0) : float3(0.0, 0.0, 0.0);
                }
                float3 lights = onSkin ? max(lit.rgb, 0.0) : float3(0.0, 0.0, 0.0);
                float3 light = onSkin ? lights + around : behind / 0.6; // exposed

                // how thick it is: Obi's thickness to millimetres, saturating - 6 mm in a blob's middle, a film at its rim (Obi's unit is
                // not documented; the third version's gap between its depth and the skin's came out a film everywhere: no body)
                float mm = 6.0 * (1.0 - exp(-thick.a / 0.01));
                float3 T;
                float3 R = LayerR(mm, T); // white: Obi's rgb is not read (cleared white, the particles' blend not documented)
                const float f0 = 0.02;
                float nv = saturate(dot(n, v));
                float fresnel = f0 + (1.0 - f0) * pow(1.0 - max(nv, 0.25), 5.0);

                // the lights on its surface: its own facing for each (a blob's lit side and its shaded side) and its highlights, as
                // shadowed as the skin under it is - the skin's light against what it would get unshadowed with its own facing
                const float roughness = 0.01; // alpha: smoothness 0.9
                float3 highlight = float3(0.0, 0.0, 0.0), unshadowed = float3(0.0, 0.0, 0.0), onFluid = float3(0.0, 0.0, 0.0);
                int count = (int)_KKSU_LightParams.x;
                [loop]
                for (int j = 0; j < 4; j++)
                {
                    if (j >= count)
                        break;
                    float3 toJ;
                    float3 lj = KKSU_LightAt(j, position, toJ);
                    if (max(lj.r, max(lj.g, lj.b)) <= 0.0)
                        continue;
                    highlight += lj * KKSU_SpecularGGX(n, v, toJ, roughness, f0.xxx);
                    unshadowed += lj * saturate(dot(nSkin, toJ));
                    onFluid += lj * saturate(dot(n, toJ));
                }
                const float3 lumW = float3(0.2126, 0.7152, 0.0722);
                float shadowed = onSkin ? saturate(dot(lights / exposure, lumW) / max(dot(unshadowed, lumW), 1e-4)) : 1.0;
                // what it mirrors of the room: the light around (as radiance from all round), by its Fresnel
                float3 mirrored = fresnel * (onSkin ? around : light * 0.5) / UNITY_PI;

                // the milky layer scatters back R x the light on its surface (the lights by its own facing, shadowed as the skin under
                // it; the light around), lets T^2 of what is behind through
                float3 onSurface = onSkin ? onFluid * shadowed * exposure + around : light;
                float3 scattered = (1.0 - fresnel) * R * onSurface;
                float3 color = KKSU_Highlights(scattered + highlight * shadowed * exposure + mirrored);
                color += (1.0 - fresnel) * T * T * behind;
                // skin debug views: 10 its thickness (black 0 - white 6 mm; red off the skin), 11 Obi's normals as read (0.5 n + 0.5,
                // a third as bright: the views run bright), 12 the skin under it (its facing as 0.5 n + 0.5, a third as bright; dark grey
                // off the skin), 13 its colour unlit (R over a grey behind), 14 its highlights and what it mirrors
                float view = _KKSU_SkinSSS.z;
                // 15 (液体): only the liquid simulation's liquids are drawn; the game's Obi fluid as if it were not there
                if (view > 14.5 && view < 15.5)
                    color = behind;
                else if (view > 13.5 && view < 14.5)
                    color = KKSU_Highlights(highlight * shadowed * exposure + mirrored);
                else if (view > 12.5 && view < 13.5)
                    color = (R + T * T * 0.5) / KKSU_CameraExposure();
                else if (view > 11.5 && view < 12.5)
                    color = (onSkin ? (float3(dot(nSkin, right), dot(nSkin, up), dot(nSkin, -forward)) * 0.5 + 0.5) * 0.33 : float3(0.03, 0.03, 0.03)) /
                            KKSU_CameraExposure();
                else if (view > 10.5 && view < 11.5)
                    color = (float3(dot(n, right), dot(n, up), dot(n, -forward)) * 0.5 + 0.5) * 0.33 / KKSU_CameraExposure();
                else if (view > 9.5 && view < 10.5)
                    color = (onSkin ? saturate(mm / 6.0).xxx : float3(saturate(mm / 6.0), 0.0, 0.0)) / KKSU_CameraExposure();
                return float4(all(isfinite(color)) ? color : behind, 1.0);
            }
            ENDCG
        }
    }
}
