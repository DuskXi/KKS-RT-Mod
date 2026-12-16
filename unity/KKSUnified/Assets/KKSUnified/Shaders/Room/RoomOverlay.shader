// KKS Unified, 2026-12-12 (every shader not yet taken over is taken over): what is drawn over the picture and is
// not a lit surface - glows, light shafts, smoke and spray particles, painted shadows, unlit picture panes. One texture times one
// colour (times the particles' own), laid over, added to or multiplied with what is behind it, as its author saw it: such a thing
// is made for the screen, so it is divided by the camera's exposure (until now a particle went out at Unity's values and the
// exposure came on top: 3.6 times too bright by day, more than ten times at night). A soft edge where it cuts into a surface.
Shader "KKSUnified/RoomOverlay"
{
    Properties
    {
        _KKSU_LayerMap("Texture", 2D) = "white" {}
        _KKSU_LayerST("Its tiling", Vector) = (1, 1, 0, 0)
        _KKSU_LayerColour("Colour (linear), alpha", Vector) = (1, 1, 1, 1)
        // 2026-12-12: what each channel of the texture shows as, measured on the author's shader (w of the first: 1, in use): the
        // studio's magic circles and lens flares paint three colours by the texture's red, green and blue
        _KKSU_LayerBase("Black shows as (linear); 1: one colour laid over the other, 0: added up", Vector) = (0, 0, 0, 0)
        _KKSU_LayerRed("The texture's red shows as (linear), in use", Vector) = (1, 0, 0, 0)
        _KKSU_LayerGreen("Its green", Vector) = (0, 1, 0, 0)
        _KKSU_LayerBlue("Its blue", Vector) = (0, 0, 1, 0)
        _KKSU_LayerAlpha("Alpha: of the texture's (0 all solid), cut below", Vector) = (1, 0, 0, 0)
        // 2026-12-13: the studio's picture placement (a BG board's _Patternuv1: offset xy, scale zw; 0 scale: none), its turn and clamp
        _KKSU_LayerPlace("Picture placement", Vector) = (0, 0, 0, 0)
        _KKSU_LayerTurn("Its turn (half turns), clamped", Vector) = (0, 0, 0, 0)
        // the author's own names: not read here, kept so that the studio's colour sliders still reach the material (the bridge follows)
        _Color("Author's colour", Color) = (1, 1, 1, 1)
        _Color2("Author's colour 2", Color) = (1, 1, 1, 1)
        _Color3("Author's colour 3", Color) = (1, 1, 1, 1)
        _TintColor("Author's tint", Color) = (0.5, 0.5, 0.5, 0.5)
        _alpha("Author's opacity", Float) = 1
        _KKSU_LayerVertex("Times the vertex colour", Float) = 0
        _KKSU_LayerKind("0 laid over, 1 added, 2 multiplied", Float) = 0
        _KKSU_LayerSoft("Fades into a surface (per metre, 0 not)", Float) = 0
        _KKSU_SrcBlend("Source", Float) = 1
        _KKSU_DstBlend("Destination", Float) = 10
        _KKSU_Cull("Cull", Float) = 0
    }

    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "IgnoreProjector" = "True" "PreviewType" = "Plane" }

        Pass
        {
            Blend [_KKSU_SrcBlend] [_KKSU_DstBlend]
            ZWrite Off
            Cull [_KKSU_Cull]

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"
            #include "../KKSUMipBias.cginc"
            #include "../KKSULights.cginc"

            sampler2D _KKSU_LayerMap;
            float4 _KKSU_LayerST, _KKSU_LayerColour, _KKSU_LayerBase, _KKSU_LayerRed, _KKSU_LayerGreen, _KKSU_LayerBlue, _KKSU_LayerAlpha, _KKSU_LayerPlace, _KKSU_LayerTurn;
            float _KKSU_LayerVertex, _KKSU_LayerKind, _KKSU_LayerSoft;

            struct appdata
            {
                float4 vertex : POSITION;
                float4 colour : COLOR;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float4 colour : COLOR;
                float2 uv : TEXCOORD0;
                float4 screenPos : TEXCOORD1;
                float eye : TEXCOORD2;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.colour = _KKSU_LayerVertex > 0.5 ? v.colour : float4(1.0, 1.0, 1.0, 1.0);
                o.uv = v.uv * _KKSU_LayerST.xy + _KKSU_LayerST.zw;
                o.screenPos = ComputeScreenPos(o.pos);
                o.eye = -UnityObjectToViewPos(v.vertex.xyz).z;
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                float2 uv = i.uv;
                if (abs(_KKSU_LayerPlace.z) > 1e-5)
                {
                    // as Koikatsu places a pattern: about the middle, turned, scaled
                    float2 p = i.uv - 0.5 + _KKSU_LayerPlace.xy;
                    float s, cs;
                    sincos(_KKSU_LayerTurn.x * 3.14159265, s, cs);
                    uv = float2(p.x * cs + p.y * s, p.y * cs - p.x * s) * _KKSU_LayerPlace.zw + 0.5;
                    if (_KKSU_LayerTurn.y > 0.5)
                        uv = saturate(uv);
                }
                float4 c = tex2D(_KKSU_LayerMap, uv);
                if (_KKSU_LayerRed.w > 0.5)
                {
                    clip(c.a - _KKSU_LayerAlpha.y);
                    float3 ink = _KKSU_LayerBase.rgb;
                    if (_KKSU_LayerBase.w > 0.5)
                        ink = lerp(lerp(lerp(ink, _KKSU_LayerRed.rgb, c.r), _KKSU_LayerGreen.rgb, c.g), _KKSU_LayerBlue.rgb, c.b);
                    else
                        ink += c.r * (_KKSU_LayerRed.rgb - ink) + c.g * (_KKSU_LayerGreen.rgb - ink) + c.b * (_KKSU_LayerBlue.rgb - ink);
                    c.rgb = ink;
                    c.a = lerp(1.0, c.a, _KKSU_LayerAlpha.x);
                }
                c *= _KKSU_LayerColour * i.colour;
                c.a = saturate(c.a);
                if (_KKSU_LayerSoft > 0.0 && _KKSU_LightMaskSize.x >= 1.0)
                {
                    int2 texel = clamp(int2(saturate(i.screenPos.xy / i.screenPos.w) * _KKSU_LightMaskSize.xy), int2(0, 0), int2(_KKSU_LightMaskSize.xy) - 1);
                    c.a *= saturate((LinearEyeDepth(KKSU_SceneDepthRaw(texel)) - i.eye) * _KKSU_LayerSoft);
                }
                if (_KKSU_LayerKind > 1.5)
                    return float4(lerp(float3(1.0, 1.0, 1.0), c.rgb, c.a), 1.0); // x what is behind it: no scale
                float3 shown = max(c.rgb, 0.0) * c.a / max(KKSU_CameraExposure(), 1e-4);
                return float4(shown, _KKSU_LayerKind > 0.5 ? 0.0 : c.a);
            }
            ENDCG
        }
    }
    Fallback Off
}
