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

using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using VisualPinball.Unity;

namespace VisualPinball.Engine.Unity.Hdrp
{
	/// <summary>
	/// Sets up a room's environment under HDRP: one volume of its own above every other one, with the room's sky
	/// as an HDRI sky (HDRP derives the ambient light and the default reflections from it) and its fog. A room with a
	/// backdrop gets a <see cref="RoomBackdropSky"/> instead, which shows one and lights with the other. Giving the
	/// environment back is switching that volume off.
	/// </summary>
	public sealed class HdrpRoomEnvironmentApplier : IVpeRoomEnvironmentApplier, IVpeRoomMaterialAdapter
	{
		// above the scene's, a table's, the HDRI switch's (900) and the sky intensity's (1000)
		private const float VolumePriority = 5000f;

		private static HdrpRoomEnvironmentApplier _instance;

		private Volume _volume;
		private VolumeProfile _profile;
		private VisualEnvironment _environment;
		private HDRISky _sky;
		private RoomBackdropSky _backdropSky;
		private Fog _fog;

		/// <summary>Whether a room's environment is in place, which then decides the sky alone.</summary>
		internal static bool IsActive => _instance != null && _instance._volume != null && _instance._volume.enabled;

		/// <summary>Whether a volume is the room's.</summary>
		internal static bool Owns(Volume volume) => _instance != null && volume != null && _instance._volume == volume;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Register()
		{
			_instance?.Dispose();
			_instance = new HdrpRoomEnvironmentApplier();
			VpeRoomEnvironment.Register(_instance);
			VpeGraphics.TargetCameraChanged -= OnTargetCameraChanged;
			VpeGraphics.TargetCameraChanged += OnTargetCameraChanged;
			VpeRoomEnvironment.RoomPlaced -= HdrpShadowCache.RoomPlaced;
			VpeRoomEnvironment.RoomPlaced += HdrpShadowCache.RoomPlaced;
#if UNITY_EDITOR
			UnityEditor.EditorApplication.playModeStateChanged -= OnEditorPlayModeChanged;
			UnityEditor.EditorApplication.playModeStateChanged += OnEditorPlayModeChanged;
#endif
		}

#if UNITY_EDITOR
		private static void OnEditorPlayModeChanged(UnityEditor.PlayModeStateChange state)
		{
			if (state == UnityEditor.PlayModeStateChange.ExitingPlayMode) {
				VpeRoomEnvironment.Restore();
				_instance?.Dispose();
			}
		}
#endif

		// the headset's camera may look for volumes on other layers than the desktop one
		private static void OnTargetCameraChanged()
		{
			if (IsActive) {
				_instance._volume.gameObject.layer = CameraVolumeLayer();
			}
		}

		public void Apply(VpeRoomEnvironmentFrame frame)
		{
			EnsureVolume();

			var sky = frame.Sky;
			var hasBackdrop = sky.Backdrop != null;
			_environment.skyType.Override(hasBackdrop ? RoomBackdropSky.UniqueId : (int)SkyType.HDRI);
			_environment.skyAmbientMode.Override(SkyAmbientMode.Dynamic);

			// the one that isn't used keeps no texture of a room
			_sky.hdriSky.Override(hasBackdrop ? null : sky.Cubemap);
			_sky.enableBackplate.Override(false);
			SetSky(_sky, sky);
			_backdropSky.lighting.Override(hasBackdrop ? sky.Cubemap : null);
			_backdropSky.backdrop.Override(sky.Backdrop);
			_backdropSky.backdropExposure.Override(sky.BackdropExposureEv);
			_backdropSky.backdropRotation.Override(sky.BackdropRotation);
			SetSky(_backdropSky, sky);

			var fog = frame.Fog;
			_fog.enabled.Override(fog.Enabled);
			if (fog.Enabled) {
				_fog.colorMode.Override(FogColorMode.ConstantColor);
				_fog.color.Override(fog.Color);
				_fog.albedo.Override(fog.Color);
				// HDRP's fog is exponential: the distance at which it takes away 63% of the light
				var meanFreePath = fog.Density > 0f ? 1f / fog.Density : Mathf.Max(1f, fog.End - fog.Start);
				_fog.meanFreePath.Override(Mathf.Max(1f, meanFreePath));
				_fog.maxFogDistance.Override(fog.End > 0f ? fog.End : 5000f);
				_fog.baseHeight.Override(-1000f);
				_fog.maximumHeight.Override(1000f);
				_fog.enableVolumetricFog.Override(false);
			}

			_volume.gameObject.layer = CameraVolumeLayer();
			_volume.enabled = true;
			HdrpEnvironmentApplier.RoomChanged();
		}

		private static void SetSky(SkySettings settings, in VpeRoomSky sky)
		{
			settings.skyIntensityMode.Override(SkyIntensityMode.Exposure);
			settings.exposure.Override(sky.ExposureEv);
			settings.multiplier.Override(1f);
			// HDRP turns its sky the other way round than a transform turns
			settings.rotation.Override(Mathf.Repeat(-sky.Rotation, 360f));
			settings.updateMode.Override(EnvironmentUpdateMode.OnChanged);
		}

		public void Restore()
		{
			if (_volume == null || !_volume.enabled) {
				return;
			}
			_volume.enabled = false;
			// nothing of the room stays referenced: the room's textures go with it
			if (_sky != null) {
				_sky.hdriSky.Override(null);
			}
			if (_backdropSky != null) {
				_backdropSky.lighting.Override(null);
				_backdropSky.backdrop.Override(null);
			}
			HdrpEnvironmentApplier.RoomChanged();
		}

		public void AdaptMaterial(Material material) => HdrpRoomMaterials.Adapt(material);

		public ReflectionProbe AddReflectionProbe(Transform node, in VpeRoomReflectionProbe spec)
		{
			// HDRP centres a probe's influence on its transform and keeps the capture point apart, in proxy space,
			// which is the influence volume's when it projects onto the box: the probe sits at the box's centre and
			// looks back at the node. HDRP ignores the transform's scale, so the node's goes into the sizes, which the
			// package has in the node's units, as the built-in probes read them (VpeRoomEnvironment.AddBuiltInProbe).
			var scale = node.lossyScale;
			var go = new GameObject("Reflection Probe");
			go.SetActive(false);
			go.transform.SetParent(node, false);
			go.transform.localPosition = spec.Offset;
			var probe = go.AddComponent<ReflectionProbe>();
			var data = go.AddComponent<HDAdditionalReflectionData>();
			data.mode = ProbeSettings.Mode.Custom;
			data.customTexture = spec.Cubemap;
			data.importance = spec.Importance;
			data.multiplier = spec.Intensity;
			var influence = data.influenceVolume;
			influence.shape = InfluenceShape.Box;
			// a mirrored node turns the box around, it doesn't make it smaller
			influence.boxSize = Vector3.Scale(spec.Size, new Vector3(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
			var blend = Vector3.one * Mathf.Max(0f, spec.BlendDistance);
			influence.boxBlendDistancePositive = blend;
			influence.boxBlendDistanceNegative = blend;
			ref var proxy = ref data.settingsRaw.proxySettings;
			proxy.useInfluenceVolumeAsProxyVolume = spec.BoxProjection;
			proxy.capturePositionProxySpace = -Vector3.Scale(spec.Offset, scale);
			go.SetActive(true);
			return probe;
		}

		// where the game camera looks for volumes: the lowest of its layers
		private static int CameraVolumeLayer()
		{
			var camera = VpeGraphics.TargetCamera;
			var data = camera != null ? camera.GetComponent<HDAdditionalCameraData>() : null;
			var mask = data != null ? (int)data.volumeLayerMask : ~0;
			var layer = 0;
			while (layer < 31 && (mask & (1 << layer)) == 0) {
				layer++;
			}
			return layer;
		}

		private void EnsureVolume()
		{
			if (_volume != null) {
				return;
			}
			var go = new GameObject("VPE Room Environment");
			if (Application.isPlaying) {
				Object.DontDestroyOnLoad(go);
			}
			_volume = go.AddComponent<Volume>();
			_volume.isGlobal = true;
			_volume.priority = VolumePriority;
			_volume.enabled = false;
			_profile = ScriptableObject.CreateInstance<VolumeProfile>();
			_profile.name = "VPE Room Environment";
			// as the volume's own profile, so that reading Volume.profile never clones it
			_volume.profile = _profile;
			_environment = _profile.Add<VisualEnvironment>();
			_sky = _profile.Add<HDRISky>();
			_backdropSky = _profile.Add<RoomBackdropSky>();
			_fog = _profile.Add<Fog>();
		}

		private void Dispose()
		{
			if (_volume != null) {
				Destroy(_volume.gameObject);
			}
			if (_environment != null) {
				Destroy(_environment);
			}
			if (_sky != null) {
				Destroy(_sky);
			}
			if (_backdropSky != null) {
				Destroy(_backdropSky);
			}
			if (_fog != null) {
				Destroy(_fog);
			}
			if (_profile != null) {
				Destroy(_profile);
			}
			_volume = null;
			_profile = null;
			_environment = null;
			_sky = null;
			_backdropSky = null;
			_fog = null;
		}

		private static void Destroy(Object obj)
		{
			if (Application.isPlaying) {
				Object.Destroy(obj);
			} else {
				Object.DestroyImmediate(obj);
			}
		}
	}
}
