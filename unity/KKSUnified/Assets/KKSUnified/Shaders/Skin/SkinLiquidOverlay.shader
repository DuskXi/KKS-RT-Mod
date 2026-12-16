// KKS RT Bridge, stage 2 (the skin line): the SkinEffects mod's liquid overlays of one body part combined into one texture for the
// skin's shader (managed/SkinEffectsLiquids.cs): each overlay's alpha into the channel _KKSU_Channel picks - r clear liquid (sweat,
// tears, saliva, drool, love juice), g milky (semen) - the most of them where they overlap (BlendOp Max). The overlays are drawn
// in the main texture's coordinates, as KoiSkinOverlayX lays them over it
Shader "KKSUnified/SkinLiquidOverlay"
{
    Properties
    {
        _MainTex ("", 2D) = "black" {}
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Blend One One
        BlendOp Max

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _KKSU_Channel;

            float4 frag(v2f_img i) : SV_Target
            {
                return tex2D(_MainTex, i.uv).a * _KKSU_Channel;
            }
            ENDCG
        }
    }
}
