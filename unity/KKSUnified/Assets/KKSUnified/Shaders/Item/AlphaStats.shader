// KKS Unified, 0.10.59 (stage 2, clothes): how see-through a material's main texture is, for the material rules
// (UnifiedShading.SeeThrough -> the fact asset.seeThrough). Blitted into a small target, each pixel one texel of the full-size
// texture (its own mip, no averaging: a lace's cut edges must stay cut, not blur into half transparent): red where the cover
// (texture alpha x _Alpha) is partial, green where it is solid, blue where it is cut away.
Shader "KKSUnified/Hidden/AlphaStats"
{
    Properties
    {
        _MainTex ("MainTex", 2D) = "white" {}
        _Alpha ("Alpha", Float) = 1
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float _Alpha;

            float4 frag(v2f_img i) : SV_Target
            {
                float a = tex2Dlod(_MainTex, float4(i.uv, 0.0, 0.0)).a * _Alpha;
                return float4(a > 0.04 && a < 0.96 ? 1.0 : 0.0, a >= 0.96 ? 1.0 : 0.0, a <= 0.04 ? 1.0 : 0.0, 1.0);
            }
            ENDCG
        }
    }
}
