// KKS Unified, 0.9.8 / 0.9.11: the camera's exposure (auto exposure), applied to the whole HDR picture before the game's own
// image effects (bloom, colour grading), as a camera's exposure is: everything in the picture, ray-traced or not, scaled
// alike. 0.9.11: one full-screen triangle multiplied into the picture where it is (Blend DstColor Zero), the render target
// untouched; 0.9.8 copied the picture out and back through "the current target", which after the first copy was the copy
// itself, so nothing reached the picture.
Shader "KKSUnified/CameraExposure"
{
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Blend DstColor Zero

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            float _KKSU_CameraExposure;
            float4 _KKSU_CameraWhite; // 0.9.12: the white balance, rgb gains (unset: none)

            struct appdata
            {
                float4 vertex : POSITION;
            };

            // the mesh's positions are already clip space (a triangle covering the screen)
            float4 vert(appdata v) : SV_POSITION
            {
                return float4(v.vertex.xy, 0.5, 1.0);
            }

            float4 frag() : SV_Target
            {
                float e = _KKSU_CameraExposure > 0.0 ? _KKSU_CameraExposure : 1.0;
                float3 white = _KKSU_CameraWhite.a > 0.5 ? _KKSU_CameraWhite.rgb : float3(1.0, 1.0, 1.0);
                return float4(e * white, 1.0);
            }
            ENDCG
        }
    }
    Fallback Off
}
