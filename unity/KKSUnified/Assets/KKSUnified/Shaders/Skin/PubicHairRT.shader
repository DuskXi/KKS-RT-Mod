// KKS RT Bridge, stage 2 (the skin line, 2026-11-04: the pubic hair needs a ray-traced body of its own - shadows,
// scattering, reflections). The strands' tubes for the ray tracer: PubicHair.cs builds each strand again as a thin three-sided tube
// of the fibre's own width, skinned with the body like the drawn strands (PubicStrands.shader), so the bridge puts it in its
// acceleration structure as any character part (RtBridgePlugin.SendRenderer: casting, on the character layer). Its material says
// what the rays need: the hair's colour (_MainTex, flat), hair class 3 (_KKSU_Class: the class's smoothness and the share of light
// a fibre lets through, HairTransmission), and "Hair" in this shader's name puts it on the any-hit path that passes that share.
// It draws nothing on the picture itself (the drawn strands are PubicStrands.shader's): its only pass never passes the depth test.
Shader "KKSUnified/PubicHairRT"
{
    Properties
    {
        _MainTex ("Colour", 2D) = "white" {}
        _Color ("Colour", Color) = (1, 1, 1, 1)
        _Cutoff ("Cutoff", Float) = 0.5
        _KKSU_Class ("Class", Float) = 3
    }
    SubShader
    {
        Tags { "Queue" = "Geometry" "RenderType" = "Opaque" "IgnoreProjector" = "True" }
        Pass
        {
            ZTest Never
            ZWrite Off
            ColorMask 0
            Cull Off

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            float4 vert(float4 vertex : POSITION) : SV_POSITION
            {
                return float4(0.0, 0.0, -2.0, 1.0); // outside the clip volume: nothing is drawn
            }

            fixed4 frag() : SV_Target
            {
                return fixed4(0, 0, 0, 0);
            }
            ENDCG
        }
    }
}
