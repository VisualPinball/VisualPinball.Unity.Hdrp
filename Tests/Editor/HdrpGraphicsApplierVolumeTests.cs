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

using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using VisualPinball.Unity;

namespace VisualPinball.Engine.Unity.Hdrp.Tests
{
	public sealed class HdrpPackageVolumeAssetTests
	{
		private const string PackagePostProcessPath = "Packages/org.visualpinball.engine.unity.hdrp/Assets/Settings/Volumes/VPEPostProcess.asset";

		[Test]
		public void PackageVpePostProcessAsset_HasSafeSsrSmoothnessCutoff()
		{
			var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(PackagePostProcessPath);
			if (profile == null) {
				Assert.Ignore($"Package VPEPostProcess.asset not found at {PackagePostProcessPath}.");
			}

			Assert.That(profile.TryGet<ScreenSpaceReflection>(out var ssr), Is.True);
			Assert.That(ssr.minSmoothness, Is.GreaterThanOrEqualTo(0.35f));
			Assert.That(ssr.smoothnessFadeStart, Is.GreaterThanOrEqualTo(0.55f));
			Assert.That(ssr.smoothnessFadeStart, Is.GreaterThan(ssr.minSmoothness));
		}
	}

	public sealed class HdrpHeadsetVolumeTests
	{
		[Test]
		public void ItGoesWithThePlaySession()
		{
			const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
			var type = typeof(HdrpGraphicsApplier);
			var vr = type.GetField("_vr", flags);
			var before = vr.GetValue(null);
			var left = new HashSet<Volume>(Resources.FindObjectsOfTypeAll<Volume>());
			var camera = new GameObject("Camera").AddComponent<Camera>();
			try {
				vr.SetValue(null, true);
				type.GetMethod("ApplyVrVolume", flags).Invoke(null, new object[] { camera, false });
				var volume = (Volume)type.GetField("_vrVolume", flags).GetValue(null);
				Assert.That(volume != null && !left.Contains(volume), Is.True);
				var profile = volume.sharedProfile;
				var components = profile.components.ToArray();
				type.GetMethod("OnBeforeAssemblyReload", flags).Invoke(null, null);
				Assert.That(volume == null && profile == null && components.Length > 0, Is.True);
				Assert.That(System.Array.TrueForAll(components, c => c == null), Is.True);
			} finally {
				vr.SetValue(null, before);
				type.GetMethod("DestroyVrVolume", flags).Invoke(null, new object[] { true });
				Object.DestroyImmediate(camera.gameObject);
			}
		}
	}

	public sealed class HdrpLampShadowTests
	{
		[Test]
		public void ANewRoomsLightsGetTheSettingsShadows()
		{
			const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
			var room = new GameObject("Room");
			var lamp = new GameObject("Lamp").AddComponent<Light>();
			lamp.transform.SetParent(room.transform, false);
			lamp.type = LightType.Spot;
			lamp.shadows = LightShadows.Soft;
			var hd = lamp.gameObject.AddComponent<HDAdditionalLightData>();
			hd.SetShadowResolutionOverride(true);
			hd.SetShadowResolution(1024);
			var setting = typeof(HdrpGraphicsApplier).GetField("_shadows", flags);
			var kept = (System.Collections.IDictionary)typeof(HdrpGraphicsApplier).GetField("ShadowLights", flags).GetValue(null);
			var before = setting.GetValue(null);
			try {
				setting.SetValue(null, VpeShadows.Low);
				HdrpShadowCache.RoomPlaced(room.transform);
				Assert.That(hd.shadowResolution.@override, Is.EqualTo(256));
				Assert.That(lamp.shadows, Is.EqualTo(LightShadows.Soft));

				setting.SetValue(null, VpeShadows.High);
				HdrpGraphicsApplier.ApplyLightShadows(hd);
				Assert.That(hd.shadowResolution.@override, Is.EqualTo(1024), "as the room has it");
			} finally {
				setting.SetValue(null, before);
				kept.Remove(lamp);
				Object.DestroyImmediate(room);
			}
		}

		[Test]
		public void TheShadowDistanceReachesALampBehindTheTable()
		{
			var lamp = new GameObject("Lamp").AddComponent<Light>();
			// what the last session in the editor chose may leave out shadows
			var setting = typeof(HdrpGraphicsApplier).GetField("_shadows", BindingFlags.Static | BindingFlags.NonPublic);
			var before = setting.GetValue(null);
			try {
				setting.SetValue(null, VpeShadows.High);
				lamp.transform.position = new Vector3(0f, 0f, 3.6f);
				var spec = new VpeEnvironmentLight { Intensity = 1000f, Color = Color.white, SpotAngle = 60f, InnerSpotPercent = 50f, Range = 6f, Shadows = true, ShadowNearPlane = 1.2f };
				var applier = new HdrpEnvironmentApplier();
				applier.ConfigureLight(lamp, spec);
				Assert.That(lamp.GetComponent<HDAdditionalLightData>().shadowNearPlane, Is.EqualTo(1.2f).Within(1e-4f));
				Assert.That(lamp.shadows, Is.Not.EqualTo(LightShadows.None));
				// HDRP fades them over the last tenth
				Assert.That(HdrpGraphicsApplier.LampShadowDistance(Vector3.zero) * 0.9f, Is.GreaterThanOrEqualTo(3.599f));

				lamp.enabled = false;
				Assert.That(HdrpGraphicsApplier.LampShadowDistance(Vector3.zero), Is.Zero, "one that's off needs none");
				lamp.enabled = true;

				spec.Shadows = false;
				applier.ConfigureLight(lamp, spec);
				Assert.That(HdrpGraphicsApplier.LampShadowDistance(Vector3.zero), Is.Zero, "nor one without shadows");
			} finally {
				setting.SetValue(null, before);
				Object.DestroyImmediate(lamp.gameObject);
			}
			Assert.That(HdrpGraphicsApplier.LampShadowDistance(Vector3.zero), Is.Zero);
		}
	}

	public sealed class HdrpGraphicsApplierVolumeTests
	{
		private const int TestVolumeLayer = 31;

		private readonly List<Object> _created = new();
		private readonly List<Camera> _disabledCameras = new();
		private Camera _camera;
		private HDAdditionalCameraData _hdCamera;
		private int _originalQualityLevel;
		private bool _initializedVolumeManager;

		[SetUp]
		public void SetUp()
		{
			_originalQualityLevel = QualitySettings.GetQualityLevel();

			foreach (var existing in Object.FindObjectsByType<Camera>(FindObjectsInactive.Exclude)) {
				if (existing != null && existing.CompareTag("MainCamera") && existing.enabled) {
					existing.enabled = false;
					_disabledCameras.Add(existing);
				}
			}

			var camGo = new GameObject("HdrpGraphicsApplierTestCamera") { tag = "MainCamera" };
			_created.Add(camGo);
			_camera = camGo.AddComponent<Camera>();
			_hdCamera = camGo.AddComponent<HDAdditionalCameraData>();
			_hdCamera.volumeLayerMask = 1 << TestVolumeLayer;

			if (!VolumeManager.instance.isInitialized) {
				var defaults = GraphicsSettings.GetRenderPipelineSettings<HDRPDefaultVolumeProfileSettings>();
				var pipelineProfile = (GraphicsSettings.currentRenderPipeline as HDRenderPipelineAsset)?.volumeProfile;
				VolumeManager.instance.Initialize(defaults != null ? defaults.volumeProfile : null, pipelineProfile);
				_initializedVolumeManager = true;
			}
		}

		[TearDown]
		public void TearDown()
		{
			for (var i = _created.Count - 1; i >= 0; i--) {
				var obj = _created[i];
				if (obj == null) {
					continue;
				}
				if (obj is VolumeProfile profile) {
					foreach (var component in profile.components) {
						if (component != null) {
							Object.DestroyImmediate(component);
						}
					}
				}
				Object.DestroyImmediate(obj);
			}
			_created.Clear();

			// Clean up only orphaned fixture profiles/state without scanning unrelated scene volumes or lights
			HdrpGraphicsApplier.CleanupOrphanedState();

			foreach (var cam in _disabledCameras) {
				if (cam != null) {
					cam.enabled = true;
				}
			}
			_disabledCameras.Clear();

			if (QualitySettings.GetQualityLevel() != _originalQualityLevel && _originalQualityLevel >= 0 && _originalQualityLevel < QualitySettings.names.Length) {
				QualitySettings.SetQualityLevel(_originalQualityLevel, true);
			}

			if (_initializedVolumeManager && VolumeManager.instance.isInitialized) {
				VolumeManager.instance.Deinitialize();
				_initializedVolumeManager = false;
			}
		}

		[Test]
		public void FindGlobalVolume_SkipsTheHeadsetsOwn()
		{
			var (scene, _) = CreateGlobalVolume();
			var (headset, _) = CreateGlobalVolume();
			headset.priority = float.MaxValue;
			var field = typeof(HdrpGraphicsApplier).GetField("_vrVolume", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
			var previous = field.GetValue(null);
			try {
				Assert.That(HdrpGraphicsApplier.FindGlobalVolume(1 << TestVolumeLayer), Is.SameAs(headset), "any other volume of that priority");
				field.SetValue(null, headset);
				Assert.That(HdrpGraphicsApplier.FindGlobalVolume(1 << TestVolumeLayer), Is.SameAs(scene));
			} finally {
				field.SetValue(null, previous);
			}
		}

		[Test]
		public void SsrReflectionQualityTiers_ControlTransparentSsrAndRayMaxIterations()
		{
			const int authoredCustomSteps = 48;
			var (_, profile) = CreateGlobalVolume();
			var authoredSsr = profile.Add<ScreenSpaceReflection>(true);
			authoredSsr.enabled.Override(true);
			authoredSsr.enabledTransparent.Override(true);
			authoredSsr.quality.Override(ScalableSettingLevelParameter.LevelCount); // Custom
			authoredSsr.rayMaxIterations = authoredCustomSteps;
			authoredSsr.minSmoothness = 0.35f;
			authoredSsr.smoothnessFadeStart = 0.55f;

			// Low: opaque-only, 16 steps via scalable preset (overrides authored Custom m_RayMaxIterations)
			var settings = BaseSettings();
			settings.ScreenSpaceReflections = true;
			settings.ReflectionQuality = (int)VpeReflectionQuality.Low;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);
			AssertResolved(stack => {
				var ssr = stack.GetComponent<ScreenSpaceReflection>();
				Assert.That(ssr.enabled.value, Is.True);
				Assert.That(ssr.enabledTransparent.value, Is.False);
				Assert.That(ssr.quality.value, Is.EqualTo((int)ScalableSettingLevelParameter.Level.Low));
				Assert.That(ssr.quality.levelAndOverride.useOverride, Is.False);
				Assert.That(ssr.minSmoothness, Is.EqualTo(0.35f).Within(0.001f));
				Assert.That(ssr.smoothnessFadeStart, Is.EqualTo(0.55f).Within(0.001f));
				AssertExpectedRaySteps(ssr, 16);
			});

			// Low -> Off directly exercises quality release without passing through High first
			settings.ScreenSpaceReflections = false;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);
			AssertResolved(stack => {
				var ssr = stack.GetComponent<ScreenSpaceReflection>();
				Assert.That(ssr.enabled.value, Is.False);
				Assert.That(ssr.enabledTransparent.value, Is.False);
				Assert.That(ssr.quality.value, Is.EqualTo(ScalableSettingLevelParameter.LevelCount));
				Assert.That(ssr.quality.levelAndOverride.useOverride, Is.True);
				Assert.That(ssr.rayMaxIterations, Is.EqualTo(authoredCustomSteps));
			});

			// Medium: opaque-only, 32 steps via scalable preset
			settings.ScreenSpaceReflections = true;
			settings.ReflectionQuality = (int)VpeReflectionQuality.Medium;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);
			AssertResolved(stack => {
				var ssr = stack.GetComponent<ScreenSpaceReflection>();
				Assert.That(ssr.enabled.value, Is.True);
				Assert.That(ssr.enabledTransparent.value, Is.False);
				Assert.That(ssr.quality.value, Is.EqualTo((int)ScalableSettingLevelParameter.Level.Medium));
				Assert.That(ssr.quality.levelAndOverride.useOverride, Is.False);
				Assert.That(ssr.minSmoothness, Is.EqualTo(0.35f).Within(0.001f));
				Assert.That(ssr.smoothnessFadeStart, Is.EqualTo(0.55f).Within(0.001f));
				AssertExpectedRaySteps(ssr, 32);
			});

			// Medium -> High: restores authored transparent SSR and Custom step count
			settings.ReflectionQuality = (int)VpeReflectionQuality.High;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);
			AssertResolved(stack => {
				var ssr = stack.GetComponent<ScreenSpaceReflection>();
				Assert.That(ssr.enabled.value, Is.True);
				Assert.That(ssr.enabledTransparent.value, Is.True);
				Assert.That(ssr.quality.value, Is.EqualTo(ScalableSettingLevelParameter.LevelCount));
				Assert.That(ssr.quality.levelAndOverride.useOverride, Is.True);
				Assert.That(ssr.rayMaxIterations, Is.EqualTo(authoredCustomSteps));
				Assert.That(ssr.minSmoothness, Is.EqualTo(0.35f).Within(0.001f));
				Assert.That(ssr.smoothnessFadeStart, Is.EqualTo(0.55f).Within(0.001f));
			});
		}

		[Test]
		public void SsrWithoutAuthoredVolumeComponent_StillEnforcesLowAndMediumQuality()
		{
			var (_, profile) = CreateGlobalVolume();
			Assert.That(profile.Has<ScreenSpaceReflection>(), Is.False);

			var settings = BaseSettings();
			settings.ScreenSpaceReflections = true;
			settings.ReflectionQuality = (int)VpeReflectionQuality.Low;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);

			Assert.That(profile.Has<ScreenSpaceReflection>(), Is.True);
			AssertResolved(stack => {
				var ssr = stack.GetComponent<ScreenSpaceReflection>();
				Assert.That(ssr.enabled.value, Is.True);
				Assert.That(ssr.enabledTransparent.value, Is.False);
				Assert.That(ssr.quality.value, Is.EqualTo((int)ScalableSettingLevelParameter.Level.Low));
			});

			settings.ReflectionQuality = (int)VpeReflectionQuality.Medium;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);
			AssertResolved(stack => {
				var ssr = stack.GetComponent<ScreenSpaceReflection>();
				Assert.That(ssr.enabled.value, Is.True);
				Assert.That(ssr.enabledTransparent.value, Is.False);
				Assert.That(ssr.quality.value, Is.EqualTo((int)ScalableSettingLevelParameter.Level.Medium));
			});
		}

		[Test]
		public void Ssgi_ForcesHalfResolutionAndRestoresAuthoredFullResolutionState()
		{
			var (_, profile) = CreateGlobalVolume();
			var authoredGi = profile.Add<GlobalIllumination>(false);
			authoredGi.enable.Override(false);
			authoredGi.fullResolutionSS.Override(true);

			var settings = BaseSettings();
			settings.ScreenSpaceGlobalIllumination = true;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);

			AssertResolved(stack => {
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(gi.enable.value, Is.True);
				Assert.That(gi.tracing.value, Is.EqualTo(RayCastingMode.RayMarching));
				Assert.That(gi.fullResolutionSS.value, Is.False);
			});

			// Turning SSGI off restores the volume's original fullResolutionSS override and value
			settings.ScreenSpaceGlobalIllumination = false;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);

			Assert.That(authoredGi.fullResolutionSS.overrideState, Is.True);
			Assert.That(authoredGi.fullResolutionSS.value, Is.True);
			AssertResolved(stack => {
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(gi.enable.value, Is.False);
			});
		}

		[Test]
		public void Ssgi_ForcesHalfResolutionAndRestoresUnoverriddenParameterState()
		{
			var (_, profile) = CreateGlobalVolume();
			var authoredGi = profile.Add<GlobalIllumination>(false);
			authoredGi.fullResolutionSS.overrideState = false;
			authoredGi.fullResolutionSS.value = true;

			var settings = BaseSettings();
			settings.ScreenSpaceGlobalIllumination = true;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);

			Assert.That(authoredGi.fullResolutionSS.overrideState, Is.True);
			Assert.That(authoredGi.fullResolutionSS.value, Is.False);
			AssertResolved(stack => {
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(gi.enable.value, Is.True);
				Assert.That(gi.fullResolutionSS.value, Is.False);
			});

			// Disabling SSGI restores the exact un-overridden state
			settings.ScreenSpaceGlobalIllumination = false;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);

			Assert.That(authoredGi.fullResolutionSS.overrideState, Is.False);
			Assert.That(authoredGi.fullResolutionSS.value, Is.True);
		}

		[Test]
		public void Ssgi_EnforcesHalfResolutionWhenCameraIsInsideHigherPriorityLocalVolume()
		{
			var (_, globalProfile) = CreateGlobalVolume(priority: 0f);
			var globalGi = globalProfile.Add<GlobalIllumination>(false);
			globalGi.enable.Override(false);
			globalGi.fullResolutionSS.Override(false);

			var (_, localProfile) = CreateLocalVolume(priority: 10f);
			var localGi = localProfile.Add<GlobalIllumination>(false);
			localGi.enable.Override(true);
			localGi.fullResolutionSS.Override(true);

			UnityEngine.Physics.SyncTransforms();

			// Sanity check: before Apply, the higher-priority local Volume wins on the camera's resolved stack
			AssertResolved(stack => {
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(gi.fullResolutionSS.value, Is.True);
			});

			var settings = BaseSettings();
			settings.ScreenSpaceGlobalIllumination = true;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);

			AssertResolved(stack => {
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(gi.enable.value, Is.True);
				Assert.That(gi.fullResolutionSS.value, Is.False);
			});

			// Disabling GI turns it off on the local volume too and restores its original fullResolutionSS
			settings.ScreenSpaceGlobalIllumination = false;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);

			Assert.That(localGi.fullResolutionSS.overrideState, Is.True);
			Assert.That(localGi.fullResolutionSS.value, Is.True);
			AssertResolved(stack => {
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(gi.enable.value, Is.False);
			});
		}

		[Test]
		public void Ssgi_TemporarilyZeroWeightLocalVolume_DoesNotReenableGiWhenWeightReturns()
		{
			var (_, globalProfile) = CreateGlobalVolume(priority: 0f);
			var globalGi = globalProfile.Add<GlobalIllumination>(false);
			globalGi.enable.Override(false);
			globalGi.fullResolutionSS.Override(false);

			var (localVolume, localProfile) = CreateLocalVolume(priority: 10f);
			var localGi = localProfile.Add<GlobalIllumination>(false);
			localGi.enable.Override(false);
			localGi.fullResolutionSS.Override(true);

			UnityEngine.Physics.SyncTransforms();

			// Enable SSGI while the local volume is active
			var settings = BaseSettings();
			settings.ScreenSpaceGlobalIllumination = true;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);

			// Drop the local volume's weight to 0, then disable SSGI, then raise the weight back to 1
			localVolume.weight = 0f;
			settings.ScreenSpaceGlobalIllumination = false;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);
			localVolume.weight = 1f;

			Assert.That(localGi.fullResolutionSS.overrideState, Is.True);
			Assert.That(localGi.fullResolutionSS.value, Is.True);
			AssertResolved(stack => {
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(gi.enable.value, Is.False);
			});
		}

		[Test]
		public void LocalVolume_StartingAtZeroWeightOrInactiveComponent_RespectsOverridesWithoutActivatingInactiveComponents()
		{
			var (_, globalProfile) = CreateGlobalVolume(priority: 0f);
			var globalSsr = globalProfile.Add<ScreenSpaceReflection>(true);
			globalSsr.enabled.Override(true);
			globalSsr.enabledTransparent.Override(true);
			globalSsr.quality.Override((int)ScalableSettingLevelParameter.Level.High);
			globalSsr.minSmoothness = 0.35f;
			globalSsr.smoothnessFadeStart = 0.55f;

			// Local volume that starts at weight 0 with full-res GI and transparent SSR
			var (zeroWeightVolume, zeroWeightProfile) = CreateLocalVolume(priority: 10f);
			zeroWeightVolume.weight = 0f;
			var zeroWeightGi = zeroWeightProfile.Add<GlobalIllumination>(false);
			zeroWeightGi.enable.Override(true);
			zeroWeightGi.fullResolutionSS.Override(true);
			var zeroWeightSsr = zeroWeightProfile.Add<ScreenSpaceReflection>(false);
			zeroWeightSsr.enabled.Override(true);
			zeroWeightSsr.enabledTransparent.Override(true);
			zeroWeightSsr.quality.Override((int)ScalableSettingLevelParameter.Level.High);

			// Higher-priority local volume with an authored-INACTIVE SSR component (minSmoothness = 0)
			var (_, inactiveProfile) = CreateLocalVolume(priority: 20f);
			var inactiveSsr = inactiveProfile.Add<ScreenSpaceReflection>(true);
			inactiveSsr.active = false;
			inactiveSsr.minSmoothness = 0f;
			inactiveSsr.smoothnessFadeStart = 0f;

			UnityEngine.Physics.SyncTransforms();

			var settings = BaseSettings();
			settings.ScreenSpaceReflections = true;
			settings.ReflectionQuality = (int)VpeReflectionQuality.Low;
			settings.ScreenSpaceGlobalIllumination = true;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);

			// Inactive local component must stay inactive so its minSmoothness = 0 does not leak onto the stack
			Assert.That(inactiveSsr.active, Is.False);

			// Raising the previously zero-weight local volume to weight 1 must still obey Low SSR and half-res SSGI
			zeroWeightVolume.weight = 1f;
			AssertResolved(stack => {
				var ssr = stack.GetComponent<ScreenSpaceReflection>();
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(ssr.enabled.value, Is.True);
				Assert.That(ssr.enabledTransparent.value, Is.False);
				Assert.That(ssr.quality.value, Is.EqualTo((int)ScalableSettingLevelParameter.Level.Low));
				Assert.That(ssr.minSmoothness, Is.EqualTo(0.35f).Within(0.001f));
				Assert.That(ssr.smoothnessFadeStart, Is.EqualTo(0.55f).Within(0.001f));
				Assert.That(gi.enable.value, Is.True);
				Assert.That(gi.fullResolutionSS.value, Is.False);
			});
		}

		[Test]
		public void ReplacedLocalVolumeProfile_BetweenApplies_ReceivesUpdatedSsrAndGiOverrides()
		{
			var (_, globalProfile) = CreateGlobalVolume(priority: 0f);
			var globalGi = globalProfile.Add<GlobalIllumination>(false);
			globalGi.enable.Override(false);
			globalGi.fullResolutionSS.Override(false);

			// Local volume initially uses a sharedProfile so HdrpGraphicsApplier clones it into OwnedProfiles
			var originalShared = ScriptableObject.CreateInstance<VolumeProfile>();
			_created.Add(originalShared);
			var originalGi = originalShared.Add<GlobalIllumination>(false);
			originalGi.enable.Override(true);
			originalGi.fullResolutionSS.Override(true);

			var go = new GameObject("HdrpGraphicsApplierReplacedProfileLocalVolume") { layer = TestVolumeLayer };
			go.transform.position = _camera.transform.position;
			_created.Add(go);
			var collider = go.AddComponent<BoxCollider>();
			collider.isTrigger = true;
			collider.size = Vector3.one * 10f;
			var localVolume = go.AddComponent<Volume>();
			localVolume.isGlobal = false;
			localVolume.priority = 10f;
			localVolume.weight = 0f;
			localVolume.sharedProfile = originalShared;

			UnityEngine.Physics.SyncTransforms();

			var settings = BaseSettings();
			settings.ScreenSpaceGlobalIllumination = true;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);

			// Capture the applier-owned clone before replacing with an empty profile (neither SSR nor GI)
			Assert.That(localVolume.HasInstantiatedProfile(), Is.True);
			var firstClone = localVolume.profile;
			Assert.That(firstClone, Is.Not.SameAs(originalShared));

			var emptyReplacement = ScriptableObject.CreateInstance<VolumeProfile>();
			_created.Add(emptyReplacement);
			localVolume.profile = emptyReplacement;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);
			Assert.That(firstClone == null, Is.True, "Detached applier clone should be destroyed even when replacement lacks SSR and GI.");

			// Table code then replaces the local volume's profile with one that authors full-res GI and raises its weight to 1
			var replacementProfile = ScriptableObject.CreateInstance<VolumeProfile>();
			_created.Add(replacementProfile);
			var replacementGi = replacementProfile.Add<GlobalIllumination>(false);
			replacementGi.enable.Override(true);
			replacementGi.fullResolutionSS.Override(true);
			localVolume.profile = replacementProfile;
			localVolume.weight = 1f;

			HdrpGraphicsApplier.ApplyVolumeForTests(settings);
			AssertResolved(stack => {
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(gi.enable.value, Is.True);
				Assert.That(gi.fullResolutionSS.value, Is.False);
			});

			// Disabling SSGI restores the replacement profile's authored fullResolutionSS state
			settings.ScreenSpaceGlobalIllumination = false;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);
			Assert.That(replacementGi.fullResolutionSS.overrideState, Is.True);
			Assert.That(replacementGi.fullResolutionSS.value, Is.True);
			AssertResolved(stack => {
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(gi.enable.value, Is.False);
			});
		}

		[Test]
		public void LocalVolumeOnly_AppliesExistingSsrAndGiWithoutAddingMissingComponentsToLocalProfile()
		{
			var (_, localProfile) = CreateLocalVolume(priority: 10f);
			var localSsr = localProfile.Add<ScreenSpaceReflection>(true);
			localSsr.enabled.Override(true);
			localSsr.enabledTransparent.Override(true);
			localSsr.quality.Override((int)ScalableSettingLevelParameter.Level.High);
			var localGi = localProfile.Add<GlobalIllumination>(false);
			localGi.enable.Override(false);
			localGi.fullResolutionSS.Override(true);

			UnityEngine.Physics.SyncTransforms();

			var settings = BaseSettings();
			settings.ScreenSpaceReflections = true;
			settings.ReflectionQuality = (int)VpeReflectionQuality.Low;
			settings.ScreenSpaceGlobalIllumination = true;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);

			Assert.That(localProfile.Has<HDShadowSettings>(), Is.False);
			Assert.That(localProfile.Has<MotionBlur>(), Is.False);
			Assert.That(localProfile.Has<LightCluster>(), Is.False);
			AssertResolved(stack => {
				var ssr = stack.GetComponent<ScreenSpaceReflection>();
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(ssr.enabled.value, Is.True);
				Assert.That(ssr.enabledTransparent.value, Is.False);
				Assert.That(ssr.quality.value, Is.EqualTo((int)ScalableSettingLevelParameter.Level.Low));
				Assert.That(gi.enable.value, Is.True);
				Assert.That(gi.fullResolutionSS.value, Is.False);
			});
		}

		[Test]
		public void Rtgi_KeepsHalfResolutionSsgiForFallbackAndRestoresOnDisable()
		{
			var (_, profile) = CreateGlobalVolume();
			var authoredGi = profile.Add<GlobalIllumination>(false);
			authoredGi.enable.Override(false);
			authoredGi.fullResolutionSS.Override(true);

			var settings = BaseSettings();
			settings.ScreenSpaceGlobalIllumination = false;
			settings.RayTracedGlobalIllumination = true;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);

			var rtAvailable = HdrpGraphicsApplier.IsRayTracingAvailable();
			AssertResolved(stack => {
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(gi.enable.value, Is.EqualTo(rtAvailable));
				if (rtAvailable) {
					Assert.That(gi.tracing.value, Is.EqualTo(RayCastingMode.RayTracing));
					Assert.That(gi.fullResolutionSS.value, Is.False);
				}
			});

			settings.RayTracedGlobalIllumination = false;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);
			Assert.That(authoredGi.fullResolutionSS.overrideState, Is.True);
			Assert.That(authoredGi.fullResolutionSS.value, Is.True);
		}

		[Test]
		public void SsgiWithoutAuthoredVolumeComponent_AddsComponentAndEnforcesHalfResolution()
		{
			var (_, profile) = CreateGlobalVolume();
			Assert.That(profile.Has<GlobalIllumination>(), Is.False);

			var settings = BaseSettings();
			settings.ScreenSpaceGlobalIllumination = true;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);

			Assert.That(profile.Has<GlobalIllumination>(), Is.True);
			AssertResolved(stack => {
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(gi.enable.value, Is.True);
				Assert.That(gi.fullResolutionSS.value, Is.False);
			});

			settings.ScreenSpaceGlobalIllumination = false;
			HdrpGraphicsApplier.ApplyVolumeForTests(settings);
			AssertResolved(stack => {
				var gi = stack.GetComponent<GlobalIllumination>();
				Assert.That(gi.enable.value, Is.False);
			});
		}

		[Test]
		public void ApplyVolumeForTests_DoesNotMutateStaticShadowOrTracingState()
		{
			var (_, profile) = CreateGlobalVolume();
			profile.Add<ScreenSpaceReflection>(true);
			profile.Add<GlobalIllumination>(false);

			var before = HdrpGraphicsApplier.ShadowStateForTests;

			var offSettings = BaseSettings();
			offSettings.Shadows = (int)VpeShadows.Off;
			offSettings.RayTracedShadows = false;
			offSettings.RayTracedReflections = false;
			HdrpGraphicsApplier.ApplyVolumeForTests(offSettings);
			Assert.That(HdrpGraphicsApplier.ShadowStateForTests, Is.EqualTo(before));

			var rtSettings = BaseSettings();
			rtSettings.Shadows = (int)VpeShadows.High;
			rtSettings.RayTracedShadows = true;
			rtSettings.RayTracedReflections = true;
			rtSettings.RayTracedGlobalIllumination = true;
			HdrpGraphicsApplier.ApplyVolumeForTests(rtSettings);
			Assert.That(HdrpGraphicsApplier.ShadowStateForTests, Is.EqualTo(before));
		}

		[Test]
		public void SsgiAndSsr_RemainConsistentAcrossAllQualityLevels()
		{
			var (_, profile) = CreateGlobalVolume();
			var authoredSsr = profile.Add<ScreenSpaceReflection>(true);
			authoredSsr.enabled.Override(true);
			authoredSsr.enabledTransparent.Override(true);
			authoredSsr.quality.Override((int)ScalableSettingLevelParameter.Level.High);
			authoredSsr.minSmoothness = 0.35f;
			authoredSsr.smoothnessFadeStart = 0.55f;

			var authoredGi = profile.Add<GlobalIllumination>(false);
			authoredGi.fullResolutionSS.Override(true);

			for (var level = 0; level < QualitySettings.names.Length; level++) {
				QualitySettings.SetQualityLevel(level, true);

				var settings = BaseSettings();
				settings.ScreenSpaceReflections = true;
				settings.ReflectionQuality = (int)VpeReflectionQuality.Medium;
				settings.ScreenSpaceGlobalIllumination = true;
				HdrpGraphicsApplier.ApplyVolumeForTests(settings);

				AssertResolved(stack => {
					var ssr = stack.GetComponent<ScreenSpaceReflection>();
					var gi = stack.GetComponent<GlobalIllumination>();
					Assert.That(ssr.minSmoothness, Is.EqualTo(0.35f).Within(0.001f), $"tier {QualitySettings.names[level]}");
					Assert.That(ssr.smoothnessFadeStart, Is.EqualTo(0.55f).Within(0.001f), $"tier {QualitySettings.names[level]}");
					Assert.That(ssr.enabledTransparent.value, Is.False, $"tier {QualitySettings.names[level]}");
					Assert.That(ssr.quality.value, Is.EqualTo((int)ScalableSettingLevelParameter.Level.Medium), $"tier {QualitySettings.names[level]}");
					Assert.That(gi.enable.value, Is.True, $"tier {QualitySettings.names[level]}");
					Assert.That(gi.fullResolutionSS.value, Is.False, $"tier {QualitySettings.names[level]}");
				});
			}
		}

		private (Volume volume, VolumeProfile profile) CreateGlobalVolume(float priority = 100f)
		{
			var go = new GameObject("HdrpGraphicsApplierTestVolume") { layer = TestVolumeLayer };
			_created.Add(go);
			var profile = ScriptableObject.CreateInstance<VolumeProfile>();
			_created.Add(profile);
			var volume = go.AddComponent<Volume>();
			volume.isGlobal = true;
			volume.priority = priority;
			volume.weight = 1f;
			volume.profile = profile;
			return (volume, profile);
		}

		private (Volume volume, VolumeProfile profile) CreateLocalVolume(float priority)
		{
			var go = new GameObject("HdrpGraphicsApplierTestLocalVolume") { layer = TestVolumeLayer };
			go.transform.position = _camera.transform.position;
			_created.Add(go);
			var collider = go.AddComponent<BoxCollider>();
			collider.isTrigger = true;
			collider.size = Vector3.one * 10f;
			var profile = ScriptableObject.CreateInstance<VolumeProfile>();
			_created.Add(profile);
			var volume = go.AddComponent<Volume>();
			volume.isGlobal = false;
			volume.priority = priority;
			volume.weight = 1f;
			volume.profile = profile;
			return (volume, profile);
		}

		private void AssertResolved(System.Action<VolumeStack> assert)
		{
			if (!VolumeManager.instance.isInitialized) {
				var defaults = GraphicsSettings.GetRenderPipelineSettings<HDRPDefaultVolumeProfileSettings>();
				var pipelineProfile = (GraphicsSettings.currentRenderPipeline as HDRenderPipelineAsset)?.volumeProfile;
				VolumeManager.instance.Initialize(defaults != null ? defaults.volumeProfile : null, pipelineProfile);
				_initializedVolumeManager = true;
			}
			var stack = VolumeManager.instance.CreateStack();
			try {
				VolumeManager.instance.Update(stack, _camera.transform, _hdCamera.volumeLayerMask);
				assert(stack);
			} finally {
				VolumeManager.instance.DestroyStack(stack);
			}
		}

		private static void AssertExpectedRaySteps(ScreenSpaceReflection ssr, int expectedSteps)
		{
			var activeAsset = GraphicsSettings.currentRenderPipeline as HDRenderPipelineAsset;
			if (activeAsset != null) {
				Assert.That(activeAsset.currentPlatformRenderPipelineSettings.lightingQualitySettings.SSRMaxRaySteps[ssr.quality.value],
					Is.EqualTo(expectedSteps));
			}
			if (RenderPipelineManager.currentPipeline is HDRenderPipeline && RenderPipelineManager.pipelineSwitchCompleted) {
				Assert.That(ssr.rayMaxIterations, Is.EqualTo(expectedSteps));
			}
		}

		private static VpeGraphicsSettings BaseSettings() => new() {
			AntiAliasing = (int)VpeAntiAliasing.None,
			ScreenSpaceReflections = false,
			AmbientOcclusion = false,
			ScreenSpaceGlobalIllumination = false,
			Bloom = false,
			RayTracedGlobalIllumination = false,
			RayTracedReflections = false,
			RayTracedRecursiveRendering = false,
			Upscaler = (int)VpeUpscaler.Off,
			UpscalerQuality = (int)VpeUpscalerQuality.Quality,
			BallReflections = false,
			MotionBlur = (int)VpeMotionBlur.Off,
			Shadows = (int)VpeShadows.Off,
			RayTracedShadows = false,
			ReflectionQuality = (int)VpeReflectionQuality.Low,
		};
	}
}
