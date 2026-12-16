// KKS RT Bridge, stage 2 (the skin line, 2026-11-04: pubic hair painted on the skin looks out of place at this
// quality, so it is hair with volume). The strands PubicHair.cs grows from the type's overlay over the body mesh's pubic area,
// skinned with the body (its bones, its bind pose). Each strand is a line of points; each point is two vertices at the same
// place (so the ray tracer, if it ever takes this mesh, sees triangles of no area), pulled apart here across the strand,
// facing the camera: as wide as the fibre is, or a pixel where it is thinner, its coverage then the fibre's share of that pixel
// (alpha): a fibre of 0.1 mm a few metres off fades instead of flickering in and out between pixels.
// Lit as hair fibres are (KKSUnified.cginc KKSU_HairSpecular: Marschner's R, TT and TRT), by lights 0 - 3 with their ray-traced
// visibility where the strand is on the screen (the light mask of the skin under it: a strand lies within a centimetre or so of
// it) and the ray-traced light around, exposed as the skin is.
// Mesh: vertex the point (bind pose), normal the root's skin normal, tangent the strand's direction there, uv0 (side -1 / +1,
// position along the strand 0 root .. 1 tip), uv1 (a random number per strand, the fibre's diameter in metres), colour the
// fibre's colour (linear).
// 2026-11-11 (docs/skin/阴毛.md 3), the fibre itself (StrandFibre, as PubicHair.cs FibreRatio / FibreTurn):
//   - an elliptical cross-section: the strand as wide as the ellipse is across the view, so its width changes as it curls. Its
//     effect on the lobes' directions is not modelled: Marschner et al. 2003's eccentricity holds only near round (axis ratio
//     to about 1.18), the measured ratios need Khungurn and Marschner 2017's tables
//   - the medulla (Yan, Tseng, Jensen, Ramamoorthi 2015's double cylinder): the light refracted into the fibre at offset h runs
//     at h / eta' from the axis; where that is within the medulla the medulla scatters it instead of letting it through. So the
//     forward lobe TT (near h 0) is taken away, TRT (h about 0.87) passes; what the medulla scatters leaves all round
Shader "KKSUnified/PubicStrands"
{
    Properties
    {
        _KKSU_StrandBeta ("R lobe width (rad)", Float) = 0.12
        _AlphaMask ("Alpha Mask", 2D) = "white" {}
        _alpha_a ("alpha_a", Float) = 0
        _alpha_b ("alpha_b", Float) = 0
        _KKSU_StrandLoft ("Loft (1 free)", Float) = 1
    }
    SubShader
    {
        Tags { "Queue" = "Transparent-50" "RenderType" = "Transparent" "IgnoreProjector" = "True" }
        Pass
        {
            Tags { "LightMode" = "ForwardBase" }
            Cull Off
            ZWrite Off
            ZTest LEqual
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            #include "UnityCG.cginc"
            #include "../KKSUnified.cginc"

            float _KKSU_StrandBeta;
            float _KKSU_StrandLoft; // 1 free; less: pressed towards the skin
            // the body's clothing mask, copied from the body's material every frame (PubicHair.CopyMask): a strand is hidden where
            // the game hides the skin at its root (KKPDiffuse.cginc AlphaClip)
            sampler2D _AlphaMask;
            float4 _AlphaMask_ST;
            float _alpha_a;
            float _alpha_b;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float4 tangent : TANGENT;
                float2 uv0 : TEXCOORD0;
                float2 uv1 : TEXCOORD1;
                float2 rootUV : TEXCOORD2;
                float2 height : TEXCOORD3; // x: the point's height over its root's plane (object units)
                float4 color : COLOR;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 posWS : TEXCOORD0;
                float3 tangentWS : TEXCOORD1;
                float3 rootNormalWS : TEXCOORD2;
                float3 albedo : TEXCOORD3;
                float coverage : TEXCOORD4;
                float along : TEXCOORD5;
                nointerpolation float random : TEXCOORD6; // the strand's own (uv1 x)
            };

            // the strand's fibre from its random number (PubicHair.cs FibreRatio / FibreTurn):
            // x the ratio of the ellipse's axes, log-uniform 1.3 - 1.8 (估计); y the long axis's turn from the root normal (rad)
            float2 StrandFibre(float random)
            {
                return float2(exp(lerp(log(1.3), log(1.8), frac(random * 7.31 + 0.137))), 6.2831853 * frac(random * 13.73 + 0.71));
            }

            // the medulla where the strand is now: 1 continuous (22 of 30, 实测), broken (4 of 30) in about half of 16 stretches
            // along it (估计), 0 none (4 of 30)
            float StrandMedulla(float random, float along)
            {
                float kind = frac(random * 3.17 + 0.29);
                if (kind < 22.0 / 30.0)
                    return 1.0;
                if (kind < 26.0 / 30.0)
                    return frac(sin(dot(float2(random * 91.7, floor(along * 16.0)), float2(12.9898, 78.233))) * 43758.5453) < 0.5 ? 1.0 : 0.0;
                return 0.0;
            }

            v2f vert(appdata v)
            {
                v2f o;
                // pressed towards the skin by the share of its height it keeps (PubicHair: beside half-on clothes; later the volume
                // collision's own pressing)
                float3 objectPos = v.vertex.xyz - v.normal * (v.height.x * (1.0 - saturate(_KKSU_StrandLoft)));
                float3 p = mul(unity_ObjectToWorld, float4(objectPos, 1.0)).xyz;
                float3 t = mul((float3x3)unity_ObjectToWorld, v.tangent.xyz);
                t = dot(t, t) > 1e-12 ? normalize(t) : float3(0.0, 1.0, 0.0);
                float3 n = UnityObjectToWorldNormal(v.normal);
                float3 toCamera = _WorldSpaceCameraPos.xyz - p;
                float distance = max(length(toCamera), 1e-4);
                float3 view = toCamera / distance;
                float3 across = cross(t, view);
                float acrossLength = length(across);
                across = acrossLength > 1e-4 ? across / acrossLength : normalize(cross(t, n) + float3(1e-5, 0.0, 0.0));
                // metres a pixel covers at this distance (the projection's vertical scale over the screen's height)
                float pixel = distance * 2.0 / max(abs(UNITY_MATRIX_P._m11) * _ScreenParams.y, 1e-4);
                // the fibre thins only over its last tenth (a hair's tip is cut or tapered over a few millimetres)
                float diameter = max(v.uv1.y, 0.0) * lerp(1.0, 0.35, saturate((v.uv0.y - 0.9) / 0.1));
                // its elliptical section seen across the view: semi-axes sqrt(ratio) and 1 / sqrt(ratio) of the round fibre's (its area
                // kept), the long one turned from the root normal about the strand (as PubicHair.cs Tubes)
                float2 fibre = StrandFibre(v.uv1.x);
                float3 a0 = n - t * dot(n, t);
                a0 = dot(a0, a0) > 1e-8 ? normalize(a0) : across;
                float3 major = a0 * cos(fibre.y) + cross(t, a0) * sin(fibre.y), minor = cross(t, major);
                float stretch = sqrt(fibre.x);
                diameter *= sqrt(stretch * stretch * dot(major, across) * dot(major, across) + dot(minor, across) * dot(minor, across) / (stretch * stretch));
                float width = max(diameter, pixel);
                o.coverage = diameter / max(width, 1e-9);
                p += across * (v.uv0.x * 0.5 * width);
                o.pos = mul(UNITY_MATRIX_VP, float4(p, 1.0));
                // under clothes as the game has them: the root's skin hidden, the whole strand with it (outside the clip volume)
                float4 mask = tex2Dlod(_AlphaMask, float4(v.rootUV * _AlphaMask_ST.xy + _AlphaMask_ST.zw, 0.0, 0.0));
                float2 shown = max(1.0 - float2(_alpha_a, _alpha_b), mask.xy);
                if (min(shown.x, shown.y) < 0.5)
                    o.pos = float4(0.0, 0.0, -2.0, 1.0);
                o.posWS = p;
                o.tangentWS = t;
                o.rootNormalWS = n;
                o.albedo = max(v.color.rgb, 0.0);
                o.along = v.uv0.y;
                o.random = v.uv1.x;
                return o;
            }

            // the medulla's share of a light (KKSU_HairSpecular's TT lobe written out here as it is there, Karis 2016's form):
            // removed, the TT lobe the medulla takes away; scattered, what the medulla sends out all round; both per unit of the
            // light's colour in the lights' convention (x pi). kappa: the medulla's share of the fibre's diameter
            void MedullaTerms(float3 T, float3 v, float3 l, float3 albedo, float beta, out float3 removed, out float3 scattered)
            {
                const float kappa = 0.24; // 实测, women's pubic hair
                const float eta = 1.55;
                float sinI = clamp(dot(l, T), -1.0, 1.0), sinV = clamp(dot(v, T), -1.0, 1.0);
                float thetaH = 0.5 * (asin(sinI) + asin(sinV));
                float cosD = cos(0.5 * (asin(sinV) - asin(sinI)));
                float cosI = sqrt(saturate(1.0 - sinI * sinI));
                float3 lp = l - T * sinI, vp = v - T * sinV;
                float cosPhi = dot(lp, vp) * rsqrt(max(dot(lp, lp) * dot(vp, vp), 1e-8));
                float cosHalfPhi = sqrt(saturate(0.5 + 0.5 * cosPhi));
                float etaP = sqrt(max(eta * eta - 1.0 + cosD * cosD, 1e-4)) / max(cosD, 1e-3);
                float a = 1.0 / etaP;
                float h = cosHalfPhi * (1.0 + a * (0.6 - 0.8 * cosPhi));
                float fTT = KKSU_HairFresnel(cosD * sqrt(saturate(1.0 - h * h)));
                float3 tTT = pow(max(albedo, 1e-3), 0.5 * sqrt(saturate(1.0 - h * h * a * a)) / max(cosD, 1e-3));
                float3 tt = KKSU_HairGauss(0.5 * beta, thetaH - 0.05) * exp(-3.65 * cosPhi - 3.98) * (1.0 - fTT) * (1.0 - fTT) * tTT;
                // the TT path at offset h runs at h a from the axis: through the medulla below kappa (its edge softened over 0.04)
                float through = saturate((kappa - abs(h) * a) / 0.04 + 0.5);
                // what enters the fibre and meets the medulla (offsets below kappa eta'), crosses the cortex in and out (about
                // 2 (1 - kappa) radii, coloured as TT colours its chord) and leaves all round: a fibre scattering evenly sends
                // 1 / (4 pi) of it a steradian, x pi in the lights' convention, x the light's share across the fibre
                float fIn = KKSU_HairFresnel(cosD);
                float3 cortex = pow(max(albedo, 1e-3), 0.5 * (1.0 - kappa) / max(cosD, 1e-3));
                scattered = min(kappa * etaP, 1.0) * (1.0 - fIn) * (1.0 - fIn) * cortex * 0.25 * cosI;
                removed = through * tt * UNITY_PI * cosI;
            }

            float4 frag(v2f i) : SV_Target
            {
                float3 t = normalize(i.tangentWS);
                float3 v = normalize(_WorldSpaceCameraPos.xyz - i.posWS);
                // the fibre's own normal towards the view (KKSU_HairSpecular keeps T in the plane of the normal it is given)
                float3 n = v - t * dot(v, t);
                n = dot(n, n) > 1e-8 ? normalize(n) : normalize(i.rootNormalWS);
                float2 screen = KKSU_ScreenUVOf(i.posWS);
                float4 visible = KKSU_LightVisibility(screen);
                float3 albedo = i.albedo;
                float3 colour = float3(0.0, 0.0, 0.0);
                float medulla = StrandMedulla(i.random, i.along);
                int lights = (int)min(_KKSU_LightParams.x, 4.0);
                for (int l = 0; l < lights; l++)
                {
                    float3 toLight;
                    float3 light = KKSU_LightAt(l, i.posWS, toLight) * visible[l];
                    colour += light * KKSU_HairSpecular(t, n, v, toLight, albedo, _KKSU_StrandBeta, 1.0);
                    // the medulla: the TT it blocks taken off, what it scatters added
                    if (medulla > 0.0)
                    {
                        float3 removed, scattered;
                        MedullaTerms(t, v, toLight, albedo, _KKSU_StrandBeta, removed, scattered);
                        colour += light * medulla * (scattered - removed);
                    }
                    // the light scattered many times among the tuft's fibres (what makes fair hair look fair: Zinke et al. 2008's
                    // dual scattering; Karis 2016 gives real-time hair a diffuse term for it), taken as a Lambertian cylinder of the
                    // hair's colour: lit by the light's share across the fibre (sin T.L) and seen over its round section, its mean
                    // over the visible width (sin phi + (pi - phi) cos phi) / 4 of a flat surface's, phi the angle between light and
                    // view across the fibre (pi / 4 with the light behind the eye, 0 with it straight behind the fibre)
                    float tl = dot(t, toLight);
                    float sinTL = sqrt(saturate(1.0 - tl * tl));
                    float3 lAcross = toLight - t * tl, vAcross = v - t * dot(v, t);
                    float cosPhi = dot(lAcross, vAcross) * rsqrt(max(dot(lAcross, lAcross) * dot(vAcross, vAcross), 1e-8));
                    float phi = acos(clamp(cosPhi, -1.0, 1.0));
                    colour += light * albedo * sinTL * max(sin(phi) + (UNITY_PI - phi) * cos(phi), 0.0) * 0.25;
                }
                // the light around: a fibre under even light looks as a matte surface of its colour would (its lobes spread round
                // it), plus the cuticle's mirror of what lies along its reflection
                float3 aroundR;
                float3 around = KKSU_SampleIndirectN(screen, 1.0, normalize(i.rootNormalWS), reflect(-v, n), aroundR);
                colour += albedo * around + KKSU_HairFresnel(dot(n, v)) * aroundR;
                colour *= KKSU_UnifiedExposure();
                return float4(max(colour, 0.0), saturate(i.coverage));
            }
            ENDCG
        }
    }
}
