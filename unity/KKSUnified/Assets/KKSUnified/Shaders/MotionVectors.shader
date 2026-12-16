// KKS RT Bridge, release prep: super resolution (docs/release/超分接入设计.md). Unity's built-in pipeline draws an object's own
// motion only with its shader's MotionVectors pass; without one the motion vectors hold the camera's motion alone (measured
// 2026-11-11 in Free H with the camera still: every pixel 0 while the bodies moved), and the upscaler blends a moving body
// with its history in the wrong place. The character shaders take these passes by UsePass:
//   MOTIONVECTORS     opaque surfaces;
//   MOTIONVECTORSCUT  cut-out ones (hair, lace): the alpha the shadow casters cut at (_AlphaMask's red x _MainTex's alpha, 0.5).
// As Unity 2019's Internal-MotionVectors (its names: _NonJitteredVP, _PreviousVP, _PreviousM, _HasLastPositionData,
// _ForceNoMotion, _MotionVectorDepthBias - unity_MotionVectorsParams is a later Unity's): the position now (non-jittered) and
// last frame's (a skinned mesh's last positions in TEXCOORD4 when it has them), their difference in screen UV.

Shader "Hidden/KKSUnified/MotionVectors"
{
	Properties
	{
		_MainTex ("Main", 2D) = "white" {}
		_AlphaMask ("Alpha Mask", 2D) = "white" {}
	}
	CGINCLUDE
	#include "UnityCG.cginc"

	float4x4 _NonJitteredVP;
	float4x4 _PreviousVP;
	float4x4 _PreviousM;
	bool _HasLastPositionData;
	bool _ForceNoMotion;
	float _MotionVectorDepthBias;

	struct MotionInput
	{
		float4 vertex : POSITION;
		float2 uv0 : TEXCOORD0;
		float3 oldPos : TEXCOORD4;
	};

	struct MotionData
	{
		float4 pos : SV_POSITION;
		float4 now : TEXCOORD0;
		float4 then : TEXCOORD1;
		float2 uv0 : TEXCOORD2;
	};

	MotionData MotionVert(MotionInput v)
	{
		MotionData o;
		o.pos = UnityObjectToClipPos(v.vertex);
		#if defined(UNITY_REVERSED_Z)
			o.pos.z -= _MotionVectorDepthBias * o.pos.w;
		#else
			o.pos.z += _MotionVectorDepthBias * o.pos.w;
		#endif
		o.now = mul(_NonJitteredVP, mul(unity_ObjectToWorld, v.vertex));
		float4 last = _HasLastPositionData ? float4(v.oldPos, 1.0) : v.vertex;
		o.then = mul(_PreviousVP, mul(_PreviousM, last));
		o.uv0 = v.uv0;
		return o;
	}

	half4 MotionFrag(MotionData i)
	{
		float2 now = (i.now.xy / i.now.w + 1.0) * 0.5;
		float2 then = (i.then.xy / i.then.w + 1.0) * 0.5;
		#if UNITY_UV_STARTS_AT_TOP
			now.y = 1.0 - now.y;
			then.y = 1.0 - then.y;
		#endif
		return lerp(half4(now - then, 0, 1), 0, (half)_ForceNoMotion);
	}

	sampler2D _MainTex;
	float4 _MainTex_ST;
	sampler2D _AlphaMask;
	float4 _AlphaMask_ST;

	half4 MotionFragOpaque(MotionData i) : SV_Target
	{
		return MotionFrag(i);
	}

	half4 MotionFragCut(MotionData i) : SV_Target
	{
		float alpha = tex2D(_AlphaMask, i.uv0 * _AlphaMask_ST.xy + _AlphaMask_ST.zw).r * tex2D(_MainTex, i.uv0 * _MainTex_ST.xy + _MainTex_ST.zw).a;
		clip(alpha - 0.5);
		return MotionFrag(i);
	}
	ENDCG

	SubShader
	{
		Pass
		{
			Name "MotionVectors"
			Tags { "LightMode" = "MotionVectors" }
			ZTest LEqual
			ZWrite Off
			Cull Off
			CGPROGRAM
			#pragma vertex MotionVert
			#pragma fragment MotionFragOpaque
			#pragma target 3.0
			ENDCG
		}
		Pass
		{
			Name "MotionVectorsCut"
			Tags { "LightMode" = "MotionVectors" }
			ZTest LEqual
			ZWrite Off
			Cull Off
			CGPROGRAM
			#pragma vertex MotionVert
			#pragma fragment MotionFragCut
			#pragma target 3.0
			ENDCG
		}
	}
}
