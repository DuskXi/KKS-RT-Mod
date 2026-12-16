// KKS Unified, 0.10.9: a map's painted sky dome (an unlit textured mesh round the scene: the mod maps' starry skies) at the
// brightness of the sky the scene is lit by. The bridge switches a dome's unlit material to this at night and sets the scale
// (the night sky's radiance as drawn over the dome texture's mean): its pattern kept, its level the moonlit sky's
// (without light pollution the sky is no brighter than the ground; a painted star dome was a hundred times brighter
// than the moonlit ground and the characters stood black against it)
Shader "KKSUnified/SkyDome"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _Color ("Tint", Color) = (1, 1, 1, 1)
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "Queue" = "Geometry" }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;
            float _KKSU_DomeScale;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                float3 c = tex2D(_MainTex, i.uv).rgb * _Color.rgb;
                return float4(c * (_KKSU_DomeScale > 0.0 ? _KKSU_DomeScale : 1.0), 1.0);
            }
            ENDCG
        }
    }
    Fallback Off
}
