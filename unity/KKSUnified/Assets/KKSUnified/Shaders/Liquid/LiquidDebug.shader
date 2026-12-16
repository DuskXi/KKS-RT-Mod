// KKS RT Bridge, the liquid line: the liquid's debug points (native/Liquid.hlsl LiquidDebugResolve: half the depth's size,
// blue free, green on a surface, red pushed out of a body this frame; alpha 0 where there is none), blended over the
// picture after the image effects (managed/Liquid/LiquidSystem.cs). _KKSU_LiquidFlip: the texture's rows follow the depth
// copy's order, 1 when they run the other way from the blit's.
Shader "KKSUnified/LiquidDebug"
{
    Properties
    {
        _MainTex ("Debug points", 2D) = "black" {}
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            #include "../KKSULiquid.cginc" // compiled here too (the wetness convention every shader includes)

            sampler2D _MainTex;
            float _KKSU_LiquidFlip;

            float4 frag(v2f_img i) : SV_Target
            {
                float2 uv = i.uv;
                if (_KKSU_LiquidFlip > 0.5)
                    uv.y = 1.0 - uv.y;
                return tex2D(_MainTex, uv);
            }
            ENDCG
        }
    }
}
