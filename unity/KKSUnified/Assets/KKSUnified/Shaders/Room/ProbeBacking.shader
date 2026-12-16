// KKS Unified, 2026-12-12: the backing of the bridge's water probe (managed/Materials/WaterLook.cs): a plane of one unlit
// colour that is in the camera's depth texture, under a water material drawn over it at a known depth.
Shader "KKSUnified/ProbeBacking"
{
    Properties
    {
        _KKSU_Backing("Colour (linear)", Vector) = (0, 0, 0, 1)
    }
    SubShader
    {
        Tags { "Queue" = "Geometry" "RenderType" = "Opaque" }
        Cull Off
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            float4 _KKSU_Backing;
            float4 vert(float4 vertex : POSITION) : SV_POSITION { return UnityObjectToClipPos(vertex); }
            float4 frag() : SV_Target { return float4(_KKSU_Backing.rgb, 1.0); }
            ENDCG
        }
        Pass
        {
            Tags { "LightMode" = "ShadowCaster" }
            ZWrite On
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            float4 vert(float4 vertex : POSITION) : SV_POSITION { return UnityObjectToClipPos(vertex); }
            float4 frag() : SV_Target { return 0.0; }
            ENDCG
        }
    }
    Fallback Off
}
