Shader "Hidden/VPE/RoomBackdropSky"
{
	HLSLINCLUDE

	#pragma vertex Vert

	#pragma editor_sync_compilation
	#pragma target 4.5
	#pragma only_renderers d3d11 playstation xboxone xboxseries vulkan metal switch switch2

	#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"
	#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
	#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonLighting.hlsl"
	#include "Packages/com.unity.render-pipelines.high-definition/Runtime/ShaderLibrary/ShaderVariables.hlsl"
	#include "Packages/com.unity.render-pipelines.high-definition/Runtime/Sky/SkyUtils.hlsl"

	TEXTURECUBE(_Cubemap);
	SAMPLER(sampler_Cubemap);

	float4 _SkyParam; // x intensity, zw rotation (cos and sin)

	struct Attributes
	{
		uint vertexID : SV_VertexID;
		UNITY_VERTEX_INPUT_INSTANCE_ID
	};

	struct Varyings
	{
		float4 positionCS : SV_POSITION;
		UNITY_VERTEX_OUTPUT_STEREO
	};

	Varyings Vert(Attributes input)
	{
		Varyings output;
		UNITY_SETUP_INSTANCE_ID(input);
		UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
		output.positionCS = GetFullScreenTriangleVertexPosition(input.vertexID, UNITY_RAW_FAR_CLIP_VALUE);
		return output;
	}

	float3 SkyDirection(Varyings input)
	{
		return RotationUp(-GetSkyViewDirWS(input.positionCS.xy), _SkyParam.zw);
	}

	// into the cubemap the ambient light and the default reflections are made from
	float4 FragLighting(Varyings input) : SV_Target
	{
		float3 color = SAMPLE_TEXTURECUBE_LOD(_Cubemap, sampler_Cubemap, SkyDirection(input), 0).rgb;
		return float4(ClampToFloat16Max(color * _SkyParam.x), 1.0);
	}

	// behind the room; from its mips, as a window shows a large picture small
	float4 FragBackdrop(Varyings input) : SV_Target
	{
		UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
		float3 color = SAMPLE_TEXTURECUBE(_Cubemap, sampler_Cubemap, SkyDirection(input)).rgb;
		return float4(ClampToFloat16Max(color * _SkyParam.x * GetCurrentExposureMultiplier()), 1.0);
	}

	ENDHLSL

	SubShader
	{
		Tags { "RenderPipeline" = "HDRenderPipeline" }

		Pass
		{
			Name "Lighting"
			ZWrite Off
			ZTest Always
			Blend Off
			Cull Off

			HLSLPROGRAM
				#pragma fragment FragLighting
			ENDHLSL
		}

		Pass
		{
			Name "Backdrop"
			ZWrite Off
			ZTest LEqual
			Blend Off
			Cull Off

			HLSLPROGRAM
				#pragma fragment FragBackdrop
			ENDHLSL
		}
	}
	Fallback Off
}
