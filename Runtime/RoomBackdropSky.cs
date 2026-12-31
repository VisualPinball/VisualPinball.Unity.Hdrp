// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program. If not, see <https://www.gnu.org/licenses/>.

using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace VisualPinball.Engine.Unity.Hdrp
{
	/// <summary>
	/// The sky of a room that shows something else outside its windows than what lights it: HDRP derives the ambient
	/// light and the default reflections from <see cref="lighting"/>, the cameras see <see cref="backdrop"/>.
	/// </summary>
	[SupportedOnRenderPipeline(typeof(HDRenderPipelineAsset))]
	[SkyUniqueID(UniqueId)]
	public sealed class RoomBackdropSky : SkySettings
	{
		public const int UniqueId = 7301;

		[Tooltip("What lights the room's objects. Its brightness and rotation are the sky's.")]
		public CubemapParameter lighting = new(null);

		[Tooltip("What the cameras see.")]
		public CubemapParameter backdrop = new(null);

		[Tooltip("The backdrop's brightness, in stops above the sky's.")]
		public FloatParameter backdropExposure = new(0f);

		[Tooltip("How far the backdrop is turned from the sky, in degrees, clockwise seen from above.")]
		public FloatParameter backdropRotation = new(0f);

		public override Type GetSkyRendererType() => typeof(RoomBackdropSkyRenderer);

		// what the light depends on: a change of the backdrop alone needs no new ambient light
		public override int GetHashCode()
		{
			unchecked {
				return base.GetHashCode() * 23 + lighting.GetHashCode();
			}
		}
	}

	internal sealed class RoomBackdropSkyRenderer : SkyRenderer
	{
		private const string ShaderName = "VpeRoomBackdropSky";
		private const int LightingPass = 0;
		private const int BackdropPass = 1;

		private static readonly int CubemapId = Shader.PropertyToID("_Cubemap");
		private static readonly int SkyParamId = Shader.PropertyToID("_SkyParam");
		private static readonly int PixelCoordToViewDirId = Shader.PropertyToID("_PixelCoordToViewDirWS");

		private readonly MaterialPropertyBlock _properties = new();
		private Material _material;

		public RoomBackdropSkyRenderer()
		{
			SupportDynamicSunLight = false;
		}

		public override void Build()
		{
			_material = CoreUtils.CreateEngineMaterial(UnityEngine.Resources.Load<Shader>(ShaderName));
		}

		public override void Cleanup()
		{
			CoreUtils.Destroy(_material);
		}

		public override void RenderSky(BuiltinSkyParameters builtinParams, bool renderForCubemap, bool renderSunDisk)
		{
			var sky = (RoomBackdropSky)builtinParams.skySettings;
			var intensity = GetSkyIntensity(sky, builtinParams.debugSettings);
			// the angle HDRP's HDRI sky takes for the same rotation
			var phi = -sky.rotation.value;
			if (!renderForCubemap) {
				intensity *= Mathf.Pow(2f, sky.backdropExposure.value);
				phi += sky.backdropRotation.value;
			}
			phi *= Mathf.Deg2Rad;
			var cubemap = renderForCubemap ? sky.lighting.value : sky.backdrop.value;
			_properties.SetTexture(CubemapId, cubemap ? cubemap : CoreUtils.blackCubeTexture);
			_properties.SetVector(SkyParamId, new Vector4(intensity, 0f, Mathf.Cos(phi), Mathf.Sin(phi)));
			_properties.SetMatrix(PixelCoordToViewDirId, builtinParams.pixelCoordToViewDirMatrix);
			CoreUtils.DrawFullScreen(builtinParams.commandBuffer, _material, _properties, renderForCubemap ? LightingPass : BackdropPass);
		}
	}
}
