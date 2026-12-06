// Visual Pinball Engine
// Copyright (C) 2020 freezy and VPE Team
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

// ReSharper disable UnusedType.Global
// ReSharper disable CheckNamespace

using System.Runtime.CompilerServices;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using VisualPinball.Engine.VPT.Light;
using VisualPinball.Unity;
using Light = UnityEngine.Light;

namespace VisualPinball.Engine.Unity.Hdrp
{
	public class LightConverter : ILightConverter
	{
		private sealed class LightHandle
		{
			public Light Light;
			public HDAdditionalLightData Data;
		}

		private readonly ConditionalWeakTable<Light, HDAdditionalLightData> _hdLightCache = new();

		private HDAdditionalLightData GetHdLight(Light light)
		{
			if (light == null) {
				return null;
			}
			if (_hdLightCache.TryGetValue(light, out var cached) && cached != null) {
				return cached;
			}
			var hdLight = light.GetComponent<HDAdditionalLightData>();
			if (hdLight != null) {
				_hdLightCache.AddOrUpdate(light, hdLight);
			}
			return hdLight;
		}

		private HDAdditionalLightData ResolveHdLight(Light light, ref object handle)
		{
			if (light == null) {
				handle = null;
				return null;
			}
			if (handle is LightHandle cached && ReferenceEquals(cached.Light, light)) {
				if (cached.Data != null) {
					return cached.Data;
				}
				cached.Data = GetHdLight(light);
				return cached.Data;
			}
			var hdLight = GetHdLight(light);
			handle = hdLight != null ? new LightHandle { Light = light, Data = hdLight } : null;
			return hdLight;
		}

		public void UpdateLight(Light light, LightData data, bool isInsert)
		{
			// retrieve hdrp light
			var hdLight = GetHdLight(light);
			if (hdLight == null) {
				hdLight = light.gameObject.AddComponent<HDAdditionalLightData>();
				HDAdditionalLightData.InitDefaultHDAdditionalLightData(hdLight);
				_hdLightCache.AddOrUpdate(light, hdLight);
			}

			// color and position
			hdLight.color = data.Color2.ToUnityColor();
			if (!isInsert) {
				light.intensity = data.Intensity / 4f;
				hdLight.range = data.Falloff * 0.001f;

				// TODO: vpe specific data for height
				light.transform.localPosition = new Vector3(0f, 0f, 25f);
			} else {
				light.intensity = data.Intensity * 10f;
			}


			hdLight.EnableShadows(false);
		}

		public void SetColor(Light light, Color color)
		{
			var hdLight = GetHdLight(light);
			if (hdLight != null) {
				hdLight.color = color;
			}
		}

		public void SetColor(Light light, Color color, ref object handle)
		{
			var hdLight = ResolveHdLight(light, ref handle);
			if (hdLight != null) {
				hdLight.color = color;
			}
		}

		public void CaptureShadowSettings(Light light, ref HdrpLightSourcePackable data)
		{
			var hd = GetHdLight(light);
			data.ShadowUpdateMode = (int)hd.shadowUpdateMode;
			data.ShadowResolutionLevel = hd.shadowResolution.level;
			data.ShadowResolutionOverride = hd.shadowResolution.@override;
			data.UseShadowResolutionOverride = hd.shadowResolution.useOverride;
			data.AlwaysDrawDynamicShadows = hd.alwaysDrawDynamicShadows;
			data.UpdateUponLightMovement = hd.updateUponLightMovement;
			data.ShadowTranslationThreshold = hd.cachedShadowTranslationUpdateThreshold;
			data.ShadowAngleThreshold = hd.cachedShadowAngleUpdateThreshold;
			data.RenderShadowOnPlacement = hd.onDemandShadowRenderOnPlacement;
			data.ShadowDimmer = hd.shadowDimmer;
			data.NormalBias = hd.normalBias;
			data.SlopeBias = hd.slopeBias;
		}

		public void RestoreShadowSettings(Light light, HdrpLightSourcePackable data)
		{
			var hd = GetHdLight(light);
			var updateMode = (ShadowUpdateMode)data.ShadowUpdateMode;
			HdrpShadowCache.SetAuthoredSettings(hd, updateMode != ShadowUpdateMode.EveryFrame
				|| data.AlwaysDrawDynamicShadows || data.UpdateUponLightMovement || !data.RenderShadowOnPlacement);
			hd.SetShadowResolutionLevel(data.ShadowResolutionLevel);
			hd.SetShadowResolution(data.ShadowResolutionOverride);
			hd.SetShadowResolutionOverride(data.UseShadowResolutionOverride);
			hd.alwaysDrawDynamicShadows = data.AlwaysDrawDynamicShadows;
			hd.cachedShadowTranslationUpdateThreshold = data.ShadowTranslationThreshold;
			hd.cachedShadowAngleUpdateThreshold = data.ShadowAngleThreshold;
			hd.updateUponLightMovement = data.UpdateUponLightMovement;
			hd.onDemandShadowRenderOnPlacement = data.RenderShadowOnPlacement;
			hd.shadowDimmer = data.ShadowDimmer;
			hd.normalBias = data.NormalBias;
			hd.slopeBias = data.SlopeBias;
			hd.SetShadowUpdateMode(updateMode);
		}

		public void SetShadow(Light light, bool enabled, bool isDynamic, float nearPlane = 0.01f)
		{
			var hdLight = GetHdLight(light);
			if (hdLight != null) {
				hdLight.EnableShadows(enabled);
				hdLight.SetShadowNearPlane(nearPlane);
				hdLight.SetShadowUpdateMode(isDynamic ? ShadowUpdateMode.EveryFrame : ShadowUpdateMode.OnEnable);
			}
		}

		public void InsertSpill(Light light)
		{
			var hdLight = GetHdLight(light);
			if (hdLight == null) {
				hdLight = light.gameObject.AddComponent<HDAdditionalLightData>();
				HDAdditionalLightData.InitDefaultHDAdditionalLightData(hdLight);
				_hdLightCache.AddOrUpdate(light, hdLight);
			}
			light.type = LightType.Spot;
			light.bounceIntensity = 0f;
			// A cone wide enough to reach the whole insert from just below it,
			// its inner cone most of that so the edge is soft; a small source, no
			// volumetrics and no shadows: the cheapest light that does the job.
			light.spotAngle = 147f;
			light.innerSpotAngle = 62f * 147f / 100f;
			light.shapeRadius = 0.002f;
			hdLight.affectsVolumetric = false;
			hdLight.volumetricDimmer = 0f;
			hdLight.EnableShadows(false);
		}

		public Light AddLight(GameObject go)
		{
			// HDRP's light data requires a light and adds it; the type and the rest come from the caller.
			go.AddHDLight(LightType.Point);
			return go.GetComponent<Light>();
		}

		public void RemoveLight(Light light)
		{
			// The additional data requires the light: it goes first.
			if (light.TryGetComponent<HDAdditionalLightData>(out var hdLight)) {
				CoreUtils.Destroy(hdLight);
			}
			CoreUtils.Destroy(light);
		}

		public void SetRange(Light light, float range)
		{
			var hdLight = GetHdLight(light);
			if (hdLight != null) {
				hdLight.range = range;
			}
		}

		public void SetRange(Light light, float range, ref object handle)
		{
			var hdLight = ResolveHdLight(light, ref handle);
			if (hdLight != null) {
				hdLight.range = range;
			}
		}

		public void SetIntensity(Light light, float intensityLumen)
		{
			light.intensity = intensityLumen;
			if (light.lightUnit != UnityEngine.Rendering.LightUnit.Lumen) {
				light.lightUnit = UnityEngine.Rendering.LightUnit.Lumen;
			}
		}

		public void SetIntensity(Light light, float intensityLumen, ref object handle)
		{
			SetIntensity(light, intensityLumen);
		}

		public void SetTemperature(Light light, float temperature)
		{
			var hdLight = GetHdLight(light);
			if (hdLight != null) {
				hdLight.SetColor(light.color, temperature);
			}
		}

		public void SpotLight(Light light, float outer, float innerPercent)
		{
			light.type = LightType.Spot;
			light.spotAngle = outer;
			light.innerSpotAngle = innerPercent;
		}

		public void PyramidAngle(Light light, float angle, float aspectRatio)
		{
			var hdLight = GetHdLight(light);
			if (hdLight != null) {
//				hdLight.spotLightShape = SpotLightShape.Pyramid;
				light.spotAngle = angle;
				light.innerSpotAngle = 360f / math.PI * math.atan(aspectRatio * math.tan(angle * math.PI / 360f));
				hdLight.UpdateAllLightValues();
			}
		}
	}
}
