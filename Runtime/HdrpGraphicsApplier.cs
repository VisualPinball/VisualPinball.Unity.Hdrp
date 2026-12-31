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
using System.Linq;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using VisualPinball.Unity;

[assembly: InternalsVisibleTo("VisualPinball.Engine.Unity.Hdrp.Editor")]
[assembly: InternalsVisibleTo("VisualPinball.Engine.Unity.Hdrp.Tests")]
[assembly: InternalsVisibleTo("VisualPinball.Engine.Player.Hdrp.Tests")]

namespace VisualPinball.Engine.Unity.Hdrp
{
	/// <summary>
	/// Applies the host app's <see cref="VpeGraphicsSettings"/> to HDRP at runtime: camera anti-aliasing,
	/// ball reflections, the shadows of the lights around the table, ray traced or not, and the live Volume effects (SSR/RT
	/// reflections and their quality, SSAO, SSGI/RT-GI, recursive ray tracing, Bloom).
	/// Registered before any scene loads, the same pattern as <c>HdrpMaterialResolver</c>. Engine-level
	/// settings (resolution, vsync, quality level) are applied host-side and don't pass through here.
	/// </summary>
	public sealed class HdrpGraphicsApplier : IVpeGraphicsApplier
	{
		private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

		// HDRP lists the lights of every tile of both eyes in one buffer (PerVoxelLightList in HDRenderPipeline.LightLoop):
		// 128 layers of 64 entries for 32x32 pixels. A little less, as tiles at the edges are only partly covered.
		internal static long MaxEyePixels(long maxBufferBytes)
		{
			const long bytesPerTile = 2 * 128 * 64 * sizeof(uint);
			return maxBufferBytes > 0 ? maxBufferBytes / bytesPerTile * (32 * 32) / 100 * 97 : long.MaxValue;
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		private static void Register()
		{
			VpeGraphics.Register(new HdrpGraphicsApplier());
			VpeGraphics.UpscalerSupport = IsUpscalerSupported;
			VpeGraphics.UpscalerQualitySupport = IsUpscalerQualitySupported;
			DynamicResolutionHandler.SetDynamicResScaler(() => _stpPercentage, DynamicResScalePolicyType.ReturnsPercentage);
			_fsr2PerformanceCrashes = SystemInfo.graphicsDeviceVendorID == 0x10DE
				&& SystemInfo.graphicsDeviceName.IndexOf("RTX", System.StringComparison.OrdinalIgnoreCase) < 0;
			Fsr2Held.Clear();
			RenderPipelineManager.beginContextRendering -= HoldFsr2OnEmptyOutputs;
			RenderPipelineManager.beginContextRendering += HoldFsr2OnEmptyOutputs;
			VpeGraphics.RenderScaleSource = RenderScale;
			VpeVrGraphics.EyeBytesPerPixel = 230;
			VpeVrGraphics.MaxEyePixels = MaxEyePixels(SystemInfo.maxGraphicsBufferSize);
			VpeGraphics.BallReflectionsSupported = true;
			VpeGraphics.MotionBlurSupported = true;
			VpeGraphics.DepthOfFieldHandler = SetDepthOfField;
			VpeGraphics.ReleaseRenderBuffersHandler = ReleaseRenderBuffers;
			VpeGraphics.EffectSupport = IsEffectSupported;
			VpeGraphics.TierEffectSupport = IsEffectSupportedAt;
			VpeGraphics.EffectiveSettingsSource = DescribeEffective;
			ReleaseVrRenderPath();
			DestroyVrVolume();
			_vr = false;
			_shadows = VpeShadows.High;
			_rayTracedShadows = false;
			_tracing = false;
			// without a domain reload, the last play session's holds are still counted
			ReleaseCameraRayTracing();
			ShadowLights.Clear();
			Originals.Clear();
			ManagedVolumes.Clear();
			ParkedFocus.Clear();
			_appliedCamera = null;
			_appliedExplicitly = false;
#if ENABLE_NVIDIA && ENABLE_NVIDIA_MODULE
			ApplyDlssPresets();
#endif
#if UNITY_EDITOR
			UnityEditor.EditorApplication.playModeStateChanged -= OnEditorPlayModeChanged;
			UnityEditor.EditorApplication.playModeStateChanged += OnEditorPlayModeChanged;
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
#endif
		}

#if UNITY_EDITOR
		private static void OnEditorPlayModeChanged(UnityEditor.PlayModeStateChange state)
		{
			if (state == UnityEditor.PlayModeStateChange.ExitingPlayMode) {
				OnBeforeAssemblyReload();
			}
		}

		// The headset's volume is hidden and not saved: it would outlive this class, which knows it.
		private static void OnBeforeAssemblyReload() => DestroyVrVolume(immediately: true);
#endif

		// What the camera's volume stack and frame settings come to, which is what HDRP renders with. The
		// stack is the one HDRP updated for the camera's last frame.
		private static string DescribeEffective(Camera cam)
		{
			var hd = HDCamera.GetOrCreate(cam);
			var stack = hd.volumeStack;
			if (stack == null) {
				return "";
			}
			var frame = hd.frameSettings;
			var bloom = stack.GetComponent<Bloom>();
			var ao = stack.GetComponent<ScreenSpaceAmbientOcclusion>();
			var ssr = stack.GetComponent<ScreenSpaceReflection>();
			var gi = stack.GetComponent<GlobalIllumination>();
			var shadows = stack.GetComponent<HDShadowSettings>();
			var blur = stack.GetComponent<MotionBlur>();
			string On(bool on) => on ? "on" : "off";
			var shadowLights = 0;
			var tracedLights = 0; // of them, the ones whose shadows are ray traced
			foreach (var light in Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude)) {
				if (light.enabled && light.shadows != LightShadows.None) {
					shadowLights++;
					if (frame.IsEnabled(FrameSettingsField.RayTracing) && frame.IsEnabled(FrameSettingsField.ScreenSpaceShadows)
						&& light.TryGetComponent<HDAdditionalLightData>(out var hdLight) && hdLight.useRayTracedShadows
						&& (light.type != LightType.Directional || hdLight.useScreenSpaceShadows)) {
						tracedLights++;
					}
				}
			}
			return string.Format(System.Globalization.CultureInfo.InvariantCulture,
				"asset {0}; aa {1}; bloom {2:0.###} (frame {3}); ao {4:0.###} (frame {5}); ssr {6}/transparent {7} quality {8} (frame {9}); ssgi {10} (frame {11}); "
				+ "shadows {12} light(s), {19} ray traced, {13} cascade(s) to {14:0.##} m (frame {15}); motion blur {16:0.##} (frame {17}); scale {18:0.###}",
				GraphicsSettings.currentRenderPipeline != null ? GraphicsSettings.currentRenderPipeline.name : "none",
				cam.TryGetComponent<HDAdditionalCameraData>(out var data) ? data.antialiasing.ToString() : "?",
				bloom.intensity.value, On(frame.IsEnabled(FrameSettingsField.Bloom)),
				ao.intensity.value, On(frame.IsEnabled(FrameSettingsField.SSAO)),
				On(ssr.enabled.value), On(ssr.enabledTransparent.value), ssr.quality.value, On(frame.IsEnabled(FrameSettingsField.SSR)),
				On(gi.enable.value), On(frame.IsEnabled(FrameSettingsField.SSGI)),
				shadowLights, shadows.cascadeShadowSplitCount.value, shadows.maxShadowDistance.value, On(frame.IsEnabled(FrameSettingsField.ShadowMaps)),
				blur.intensity.value, On(frame.IsEnabled(FrameSettingsField.MotionBlur)),
				RenderScale(cam), tracedLights)
				+ DescribeCost(frame, ssr, gi, ao, bloom)
				+ DescribeDlss(data);
		}

		// HDRP's own word on whether DLSS rendered the camera's last frame: allowing it isn't enough, the asset
		// can rank another upscaler first and path tracing goes without.
		private static readonly System.Reflection.FieldInfo CameraCanRenderDlss = typeof(HDAdditionalCameraData).GetField("cameraCanRenderDLSS",
			System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);

		// The DLSS model that ran, which its cost hangs on more than on anything else.
		private static string DescribeDlss(HDAdditionalCameraData data)
		{
#if ENABLE_NVIDIA && ENABLE_NVIDIA_MODULE
			if (data == null || !data.allowDeepLearningSuperSampling || GraphicsSettings.currentRenderPipeline is not HDRenderPipelineAsset asset) {
				return "";
			}
			if (CameraCanRenderDlss?.GetValue(data) is false) {
				return "";
			}
			var preset = DlssPresetOf(asset.currentPlatformRenderPipelineSettings.dynamicResolutionSettings, _upscalerQuality);
			return "; dlss preset " + PresetName(preset);
#else
			return "";
#endif
		}

		// What the effects' cost hangs on: the size they work at, the steps their rays take and their
		// denoising, as the volumes and the pipeline asset's quality levels resolve them.
		private static string DescribeCost(FrameSettings frame, ScreenSpaceReflection ssr, GlobalIllumination gi, ScreenSpaceAmbientOcclusion ao, Bloom bloom)
		{
			var shadows = GraphicsSettings.currentRenderPipeline is HDRenderPipelineAsset asset
				? asset.currentPlatformRenderPipelineSettings.hdShadowInitParams.punctualShadowFilteringQuality.ToString()
				: "?";
			return string.Format(System.Globalization.CultureInfo.InvariantCulture,
				"; lit {0}; ssr {1}, {2} steps, smoothness {3:0.##}-{4:0.##}; ssgi {5} size, {6} steps, denoise {7}/{8} size/second {9}; ao {10} size, {11} steps x {12}; bloom {13}; punctual shadow filter {14}",
				frame.litShaderMode,
				ssr.usedAlgorithm.value, ssr.rayMaxIterations, ssr.minSmoothness, ssr.smoothnessFadeStart,
				gi.fullResolutionSS.value ? "full" : "half", gi.maxRaySteps,
				gi.denoiseSS ? "on" : "off", gi.halfResolutionDenoiserSS ? "half" : "full", gi.secondDenoiserPassSS ? "on" : "off",
				ao.fullResolution ? "full" : "half", ao.stepCount, ao.directionCount,
				bloom.resolution, shadows);
		}

		// A pipeline asset can leave an effect out (the Performant tier has no SSR and no SSGI): its volume
		// component and frame setting then do nothing.
		private static bool IsEffectSupported(VpeEffect effect) => IsEffectSupported(GraphicsSettings.currentRenderPipeline, effect);

		// The same for a tier that isn't the active one: its asset says what it renders without a switch to it.
		private static bool IsEffectSupportedAt(int qualityLevel, VpeEffect effect)
			=> qualityLevel >= 0 && qualityLevel < QualitySettings.names.Length
				&& IsEffectSupported(QualitySettings.GetRenderPipelineAssetAt(qualityLevel) ?? GraphicsSettings.defaultRenderPipeline, effect);

		private static bool IsEffectSupported(RenderPipelineAsset pipeline, VpeEffect effect)
		{
			if (pipeline is not HDRenderPipelineAsset asset) {
				return false;
			}
			var settings = asset.currentPlatformRenderPipelineSettings;
			return effect switch {
				VpeEffect.ScreenSpaceReflections => settings.supportSSR,
				VpeEffect.AmbientOcclusion => settings.supportSSAO,
				VpeEffect.ScreenSpaceGlobalIllumination => settings.supportSSGI,
				// traced shadows are drawn into the screen-space shadow buffer, which the asset has to have as well
				VpeEffect.RayTracedShadows => SystemInfo.supportsRayTracing && settings.supportRayTracing
					&& settings.hdShadowInitParams.supportScreenSpaceShadows,
				_ => true,
			};
		}

		// HDRP sizes its buffers for the largest camera it rendered and keeps them; after a larger
		// off-screen target is gone, they go back to the screen's size.
		private static void ReleaseRenderBuffers(int width, int height)
		{
			if (RenderPipelineManager.currentPipeline is HDRenderPipeline pipeline && width > 0 && height > 0) {
				pipeline.ResetRTHandleReferenceSize(width, height);
			}
		}

		private static float RenderScale() => RenderScale(VpeGraphics.TargetCamera);

		// HDRP resets the active DynamicResolutionHandler after each render, so read the camera's own size
		private static float RenderScale(Camera cam)
		{
			if (cam == null || cam.pixelWidth <= 0) {
				return 1f;
			}
			// a headset's eye textures already have the VR resolution scale in them, and VPE's VR settings turn HDRP's
			// dynamic resolution and upscalers off for stereo cameras, so nothing renders below the eye textures
			if (cam.stereoEnabled) {
				return 1f;
			}
			var hd = HDCamera.GetOrCreate(cam);
			return hd.actualWidth > 0 ? Mathf.Min(1f, hd.actualWidth / (float)cam.pixelWidth) : 1f;
		}

		// the user's choice, kept so the camera can be reapplied when the cabinet view restricts it (-1 = none yet)
		private static int _antiAliasing = -1;
		private static VpeUpscaler _upscaler = VpeUpscaler.Off;
		private static VpeUpscalerQuality _upscalerQuality = VpeUpscalerQuality.Quality;

		public void Apply(VpeGraphicsSettings settings)
		{
			var cam = VpeGraphics.TargetCamera;
			// a headset renders its profile, and leaves out what it doesn't render, whatever the host asks for
			_vr = VpeVrGraphics.AppliesTo(cam);
			settings = VpeVrGraphics.ForCamera(settings, cam);
			// a headset rig's plain camera gets HDRP's data now, so its profile's anti-aliasing and render path apply
			if (_vr && cam != null && !cam.TryGetComponent<HDAdditionalCameraData>(out _)) {
				// a camera without it sees every volume layer, which it keeps
				cam.gameObject.AddComponent<HDAdditionalCameraData>().volumeLayerMask = ~0;
			}
			_antiAliasing = Mathf.Clamp(settings.AntiAliasing, 0, 3);
			_upscaler = (VpeUpscaler)settings.Upscaler;
			var quality = (VpeUpscalerQuality)Mathf.Clamp(settings.UpscalerQuality, 0, 3);
			_upscalerQuality = VpeGraphics.SupportedUpscalerQuality(_upscaler, quality);
			if (_upscalerQuality != quality) {
				Logger.Info("{Upscaler} doesn't run in {Quality} mode on the {Gpu:l}, {Instead} instead.", _upscaler, quality, SystemInfo.graphicsDeviceName, _upscalerQuality);
			}
			if (!IsUpscalerSupported(_upscaler)) {
				Logger.Info("{Upscaler} doesn't run on the {Gpu:l}, so nothing upscales.", _upscaler, SystemInfo.graphicsDeviceName);
			}
			// what the camera ends up with: the pipeline asset and the cabinet projection can rule the upscaler out too
			ReleasePreviousCamera(cam);
			var upscaling = ApplyCameraAntialiasing(cam);
			ApplyVrRenderPath(cam, settings.AmbientOcclusion);
			if (_vr) {
				SetDepthOfField(false);
			}
			ApplyBallReflections(cam, settings.BallReflections);
			if (!_vr) {
				// in VR, the VR volume takes the blur's intensity away instead
				ApplyCameraMotionBlur(cam, settings.MotionBlur != (int)VpeMotionBlur.Off);
			}
			ApplyVolume(settings);
			ApplyVrVolume(cam, settings.AmbientOcclusion);
			ApplyCameraRayTracing(cam, _tracing);
			HdrpShadowCache.Refresh();
			Logger.Info("Upscaling {Upscaler} {Quality} (DLSS detected: {Dlss}, FSR 2 detected: {Fsr2})",
				upscaling, _upscalerQuality, HDDynamicResolutionPlatformCapabilities.DLSSDetected, HDDynamicResolutionPlatformCapabilities.FSR2Detected);
		}

		// HDRP only blurs where the camera's frame settings allow it, whatever the volume says, and a camera with
		// its own frame settings can have it off (the player's does). The balls move while the camera stands
		// still, so the blur also needs the objects' motion vectors; those stay on once it was wanted.
		private static void ApplyCameraMotionBlur(Camera cam, bool on)
		{
			if (cam == null || !cam.TryGetComponent<HDAdditionalCameraData>(out var hd) || !hd.customRenderingSettings) {
				return;
			}
			ref var mask = ref hd.renderingPathCustomFrameSettingsOverrideMask;
			ref var frame = ref hd.renderingPathCustomFrameSettings;
			mask.mask[(uint)FrameSettingsField.MotionBlur] = true;
			frame.SetEnabled(FrameSettingsField.MotionBlur, on);
			if (on) {
				foreach (var field in new[] { FrameSettingsField.MotionVectors, FrameSettingsField.ObjectMotionVectors }) {
					if (mask.mask[(uint)field] && !frame.IsEnabled(field)) {
						frame.SetEnabled(field, true);
					}
				}
			}
		}

		// With ray tracing in its frame settings, a camera builds the acceleration structure once a light or a
		// volume asks for rays, and leaves out every light that isn't included for ray tracing. So the camera
		// only traces while a setting wants it: with all of them off, it renders as on an asset without ray
		// tracing. Traced shadows are drawn into the screen-space shadow buffer, which the camera needs too.
		// Both go through CameraFrameSettings, which other components (autofocus, ball reflections) share: one
		// of them giving the camera its own settings back would otherwise drop these too.
		private static void ApplyCameraRayTracing(Camera cam, bool on)
		{
			HDAdditionalCameraData hd = null;
			if (cam != null) {
				cam.TryGetComponent(out hd);
			}
			// nothing to keep off where the asset doesn't trace
			if (!IsRayTracingAvailable()) {
				hd = null;
			}
			// by reference: a destroyed camera equals null, and still has to be released
			if (!ReferenceEquals(_rayTracingCamera, hd)) {
				ReleaseCameraRayTracing();
				if (hd == null) {
					return;
				}
				CameraFrameSettings.Enable(hd, FrameSettingsField.RayTracing);
				_rayTracingCamera = hd;
			}
			if (hd == null) {
				return;
			}
			CameraFrameSettings.Set(hd, FrameSettingsField.RayTracing, on);
			if (on != _screenSpaceShadowsHeld) {
				if (on) {
					CameraFrameSettings.Enable(hd, FrameSettingsField.ScreenSpaceShadows);
				} else {
					CameraFrameSettings.Release(hd, FrameSettingsField.ScreenSpaceShadows);
				}
				_screenSpaceShadowsHeld = on;
			}
		}

		private static void ReleaseCameraRayTracing()
		{
			if (!ReferenceEquals(_rayTracingCamera, null)) {
				if (_screenSpaceShadowsHeld) {
					CameraFrameSettings.Release(_rayTracingCamera, FrameSettingsField.ScreenSpaceShadows);
				}
				CameraFrameSettings.Release(_rayTracingCamera, FrameSettingsField.RayTracing);
			}
			_rayTracingCamera = null;
			_screenSpaceShadowsHeld = false;
		}

		// the camera whose ray tracing frame setting the applier holds, and whether it holds its screen-space shadows
		private static HDAdditionalCameraData _rayTracingCamera;
		private static bool _screenSpaceShadowsHeld;

		// The camera the settings went to last, and whether the host had set it.
		private static Camera _appliedCamera;
		private static bool _appliedExplicitly;
		// the auto focus a camera had running when it stopped being the target, to run again when it is again
		private static readonly Dictionary<AutoFocusComponent, bool> ParkedFocus = new();

		// When the host switches the target camera (to a headset and back), the camera that no longer is gives
		// back what it only had for the settings: its ball reflections and its auto focus, which would otherwise
		// keep running next to the new camera's. Ray tracing follows the camera on its own, the ball reflections
		// come back with the settings, and the auto focus as it was when the camera is the target again. Without
		// a camera the host set, nothing changes.
		private static void ReleasePreviousCamera(Camera cam)
		{
			var previous = _appliedCamera;
			var explicitly = VpeGraphics.ExplicitTargetCamera != null;
			var involvesHost = explicitly || _appliedExplicitly;
			_appliedCamera = cam;
			_appliedExplicitly = explicitly;
			// the outgoing camera's first: an auto focus owns its volume while it runs
			if (involvesHost && previous != null && previous != cam) {
				ApplyBallReflections(previous, false);
				var focus = previous.GetComponent<AutoFocusComponent>();
				if (focus != null) {
					ParkedFocus.TryAdd(focus, focus.enabled);
					focus.enabled = false;
				}
			}
			if (cam != null && cam.TryGetComponent<AutoFocusComponent>(out var own) && ParkedFocus.Remove(own, out var wasEnabled)) {
				own.enabled = wasEnabled;
			}
			// destroyed ones have nothing to restore
			foreach (var parked in ParkedFocus.Keys.Where(f => f == null).ToList()) {
				ParkedFocus.Remove(parked);
			}
		}

		// The component lives on the camera that renders the balls; it's only added once it's wanted.
		private static void ApplyBallReflections(Camera cam, bool on)
		{
			if (cam == null) {
				return;
			}
			var reflections = cam.GetComponent<BallReflectionsComponent>();
			if (reflections == null) {
				if (!on) {
					return;
				}
				reflections = cam.gameObject.AddComponent<BallReflectionsComponent>();
			}
			reflections.enabled = on;
		}

		// The auto focus also lives on the main camera once it's wanted. Restarting it makes it look for the
		// volume again, which a table load replaces. Off goes to every volume the camera sees, since a table's
		// profile can bring a depth of field of its own, which the auto focus never touched.
		private static void SetDepthOfField(bool on)
		{
			var cam = VpeGraphics.TargetCamera;
			if (cam == null) {
				return;
			}
			var focus = cam.GetComponent<AutoFocusComponent>();
			if (focus != null) {
				// set anew: what it had before the camera stopped being the target no longer matters
				ParkedFocus.Remove(focus);
			}
			// a headset has no depth of field: the VR volume turns it off above the tables' own, which keep theirs
			if (VpeVrGraphics.AppliesTo(cam)) {
				if (focus != null) {
					focus.enabled = false;
				}
				return;
			}
			if (focus == null && on) {
				focus = cam.gameObject.AddComponent<AutoFocusComponent>();
				focus.FocusSpeed = 20f; // refocuses as quickly as the tables set it
			} else if (focus != null) {
				focus.enabled = false;
				focus.enabled = on;
			}
			if (!on) {
				foreach (var volume in FindGlobalVolumes(cam)) {
					if (ProfileOf(volume).TryGet<DepthOfField>(out var dof)) {
						dof.focusMode.Override(DepthOfFieldMode.Off);
					}
				}
			}
		}

		// DLSS needs the NVIDIA plugin and an RTX GPU, FSR 2 a DX12 or Vulkan device; HDRP detects both. STP is
		// HDRP's own and needs hardware dynamic resolution, which HDRP has on every API but these.
		private static bool IsUpscalerSupported(VpeUpscaler upscaler) => upscaler switch {
			VpeUpscaler.Dlss => HDDynamicResolutionPlatformCapabilities.DLSSDetected,
			VpeUpscaler.Fsr2 => HDDynamicResolutionPlatformCapabilities.FSR2Detected,
			VpeUpscaler.Stp => SystemInfo.graphicsDeviceType is not (GraphicsDeviceType.Direct3D11 or GraphicsDeviceType.OpenGLES3
				or GraphicsDeviceType.OpenGLCore or GraphicsDeviceType.WebGPU),
			VpeUpscaler.Off => true,
			_ => false,
		};

		// AMD's plugin crashes in FSR 2's Performance mode on NVIDIA GPUs without RTX: on a GTX 1080 (Windows
		// 10, D3D12) it throws on the graphics thread while it sets the upscaler up, every time, right after the
		// table loads. Its other modes run there, and so does Performance on an RTX card.
		private static bool _fsr2PerformanceCrashes;

		private static bool IsUpscalerQualitySupported(VpeUpscaler upscaler, VpeUpscalerQuality quality)
			=> !(upscaler == VpeUpscaler.Fsr2 && quality == VpeUpscalerQuality.Performance && _fsr2PerformanceCrashes);

		// AMD's plugin throws on the graphics thread, unhandled, when FSR 2 runs on an output without pixels, on
		// any GPU: a window sized down to nothing, like the one a start that moves to its playfield monitor can
		// have for its first frames. DLSS and STP take it. HDRP decides per camera, after the context begins to
		// render, whether FSR 2 runs; on a camera whose output is that small, it doesn't, until it's bigger.
		private const int MinFsr2Output = 32;
		private static readonly HashSet<HDAdditionalCameraData> Fsr2Held = new();

		private static void HoldFsr2OnEmptyOutputs(ScriptableRenderContext context, List<Camera> cameras)
		{
			foreach (var cam in cameras) {
				if (cam == null || !cam.TryGetComponent<HDAdditionalCameraData>(out var hd)) {
					continue;
				}
				var empty = cam.pixelWidth < MinFsr2Output || cam.pixelHeight < MinFsr2Output;
				if (empty && hd.allowFidelityFX2SuperResolution) {
					hd.allowFidelityFX2SuperResolution = false;
					Fsr2Held.Add(hd);
					Logger.Info("FSR 2 waits on {Camera:l}: its output is {Width}x{Height}.", cam.name, cam.pixelWidth, cam.pixelHeight);
				} else if (!empty && Fsr2Held.Remove(hd)) {
					hd.allowFidelityFX2SuperResolution = true;
					Logger.Info("FSR 2 runs again on {Camera:l}, at {Width}x{Height}.", cam.name, cam.pixelWidth, cam.pixelHeight);
				}
			}
		}

		/// <summary>
		/// The chosen anti-aliasing, or what the camera's cabinet projection allows instead. Without a choice
		/// from the host, <paramref name="unconfigured"/> stands in for it. Returns the upscaler the camera runs.
		/// </summary>
		internal static VpeUpscaler ApplyCameraAntialiasing(Camera cam, HDAdditionalCameraData.AntialiasingMode? unconfigured = null)
		{
			if (cam == null) {
				return VpeUpscaler.Off;
			}
			var hd = cam.GetComponent<HDAdditionalCameraData>();
			if (hd == null) {
				return VpeUpscaler.Off;
			}
			var requested = _antiAliasing >= 0 ? (VpeAntiAliasing)_antiAliasing : ToVpe(unconfigured ?? hd.antialiasing);
			// DLSS and FSR 2 do the anti-aliasing themselves; HDRP would still run FXAA after them (it jitters
			// regardless). STP is HDRP's TAA upsampling, and only runs where the camera has TAA.
			var upscaler = ApplyCameraUpscaler(cam, hd);
			hd.antialiasing = upscaler switch {
				VpeUpscaler.Stp => HDAdditionalCameraData.AntialiasingMode.TemporalAntialiasing,
				VpeUpscaler.Off => ToHdrp(CabinetProjection.EffectiveAntiAliasing(cam, requested)),
				_ => HDAdditionalCameraData.AntialiasingMode.None,
			};
			return upscaler;
		}

		// The upscalers are temporal like TAA: where the cabinet projection rules out TAA, they're off too.
		// The pipeline assets list DLSS, FSR 2 and STP, in that order, and HDRP takes the first the camera
		// allows: DLSS and FSR 2 by the camera's flags, at the scale their mode implies, and STP when neither
		// is allowed, at the scale the dynamic resolution scaler returns. Returns the one that's active.
		private static VpeUpscaler ApplyCameraUpscaler(Camera cam, HDAdditionalCameraData hd)
		{
			var upscaler = _upscaler;
			if (!IsUpscalerSupported(upscaler) || !AssetOffers(upscaler) || CabinetProjection.EffectiveAntiAliasing(cam, VpeAntiAliasing.Taa) != VpeAntiAliasing.Taa) {
				upscaler = VpeUpscaler.Off;
			}
			hd.allowDynamicResolution = upscaler != VpeUpscaler.Off;
			if (upscaler == VpeUpscaler.Stp) {
				_stpPercentage = 100f * StpScale(_upscalerQuality);
			}

			hd.allowDeepLearningSuperSampling = upscaler == VpeUpscaler.Dlss;
			hd.deepLearningSuperSamplingUseCustomQualitySettings = true;
			hd.deepLearningSuperSamplingQuality = DlssQuality(_upscalerQuality);
			hd.deepLearningSuperSamplingUseCustomAttributes = true;
			hd.deepLearningSuperSamplingUseOptimalSettings = true;

			// a new choice; the next frame holds it back again while the output is too small
			Fsr2Held.Remove(hd);
			hd.allowFidelityFX2SuperResolution = upscaler == VpeUpscaler.Fsr2;
			hd.fidelityFX2SuperResolutionUseCustomQualitySettings = true;
			hd.fidelityFX2SuperResolutionQuality = (uint)_upscalerQuality; // AMD FSR2Quality has the same order
			hd.fidelityFX2SuperResolutionUseCustomAttributes = true;
			hd.fidelityFX2SuperResolutionUseOptimalSettings = true;
			return upscaler;
		}

		// What the dynamic resolution scaler returns, for every camera: STP's screen percentage. DLSS and FSR 2
		// set their own with their optimal settings, and a camera without either doesn't scale at all.
		private static float _stpPercentage = 100f;

		// Whether the settings went to a headset's camera.
		private static bool _vr;

		// What a headset leaves out of the volumes, in a volume of its own above all others, so the tables'
		// profiles keep what they say: no depth of field, no motion blur, no ambient occlusion when the profile
		// has none, and the reference exposure, unless the tables' volumes fix an exposure of their own. Exists
		// while the settings go to a headset.
		private static Volume _vrVolume;

		private static void ApplyVrVolume(Camera cam, bool ambientOcclusion)
		{
			if (!_vr) {
				DestroyVrVolume();
				return;
			}
			var mask = cam != null && cam.TryGetComponent<HDAdditionalCameraData>(out var hd) ? (int)hd.volumeLayerMask : 1;
			if (mask == 0) {
				Logger.Warn("The headset's camera sees no volume layer, so it renders with the default profile's exposure.");
				DestroyVrVolume();
				return;
			}
			if (_vrVolume == null) {
				var go = new GameObject("VPE VR Volume") { hideFlags = HideFlags.HideAndDontSave };
				if (Application.isPlaying) {
					Object.DontDestroyOnLoad(go);
				}
				_vrVolume = go.AddComponent<Volume>();
				_vrVolume.isGlobal = true;
				_vrVolume.priority = float.MaxValue;
				var profile = ScriptableObject.CreateInstance<VolumeProfile>();
				profile.hideFlags = HideFlags.HideAndDontSave;
				profile.name = "VPE VR";
				var dof = profile.Add<DepthOfField>();
				dof.focusMode.Override(DepthOfFieldMode.Off);
				var blur = profile.Add<MotionBlur>();
				blur.intensity.Override(0f);
				// screen-space effects that render one eye only, whatever a local volume says
				var ssr = profile.Add<ScreenSpaceReflection>();
				ssr.enabled.Override(false);
				ssr.enabledTransparent.Override(false);
				profile.Add<GlobalIllumination>().enable.Override(false);
				// held off when the profile has none, whatever a local volume above the tables' says
				profile.Add<ScreenSpaceAmbientOcclusion>().intensity.Override(0f);
				var exposure = profile.Add<Exposure>();
				exposure.mode.Override(ExposureMode.Fixed);
				exposure.fixedExposure.Override(VpeVrGraphics.ReferenceExposureEv100);
				// a physical camera's profile adds its compensation, which a fixed exposure subtracts
				exposure.compensation.Override(0f);
				_vrVolume.sharedProfile = profile;
			}
			// on a layer the camera sees: its lowest
			var layer = 0;
			while ((mask & (1 << layer)) == 0) {
				layer++;
			}
			_vrVolume.gameObject.layer = layer;
			if (_vrVolume.sharedProfile.TryGet<ScreenSpaceAmbientOcclusion>(out var heldOff)) {
				heldOff.active = !ambientOcclusion;
			}
			// An automatic exposure pumps with the head, a physical one would take the headset camera's
			// properties. Only a fixed one the tables' volumes set stays: when every volume the camera may see,
			// global or local, that sets an exposure mode sets it fixed.
			var overriding = 0;
			var fixedOnes = 0;
			foreach (var v in Object.FindObjectsByType<Volume>(FindObjectsInactive.Exclude)) {
				if (v == _vrVolume || !v.enabled || v.weight <= 0f || (mask & (1 << v.gameObject.layer)) == 0
					|| v.sharedProfile == null && !v.HasInstantiatedProfile()) {
					continue;
				}
				// read only: no clone of a profile only looked at
				var seen = v.HasInstantiatedProfile() ? v.profile : v.sharedProfile;
				if (seen.TryGet<Exposure>(out var e) && e.active && e.mode.overrideState) {
					// a local volume may not reach the headset: only a global one's fixed exposure is sure to apply,
					// while any other mode keeps the reference
					var isFixed = e.mode.value == ExposureMode.Fixed;
					if (v.isGlobal || !isFixed) {
						overriding++;
					}
					if (v.isGlobal && isFixed) {
						fixedOnes++;
					}
				}
			}
			var authoredFixed = overriding > 0 && fixedOnes == overriding;
			if (_vrVolume.sharedProfile.TryGet<Exposure>(out var fixedExposure)) {
				fixedExposure.active = !authoredFixed;
			}
		}

		private static void DestroyVrVolume(bool immediately = false)
		{
			if (ReferenceEquals(_vrVolume, null)) {
				return;
			}
			if (_vrVolume != null) {
				var profile = _vrVolume.sharedProfile;
				var go = _vrVolume.gameObject;
				// the profile doesn't take its components along
				var components = profile != null ? profile.components.ToArray() : System.Array.Empty<VolumeComponent>();
				if (Application.isPlaying && !immediately) {
					Object.Destroy(go);
					Object.Destroy(profile);
					foreach (var component in components) {
						Object.Destroy(component);
					}
				} else {
					Object.DestroyImmediate(go);
					Object.DestroyImmediate(profile);
					foreach (var component in components) {
						Object.DestroyImmediate(component);
					}
				}
			}
			_vrVolume = null;
		}

		// The camera whose render path a VR profile holds: forward with MSAA, or deferred with TAA. HDRP leaves out
		// MSAA where the asset traces rays, renders water or only renders deferred, which the XR asset doesn't. With MSAA,
		// only the ambient occlusion uses the last frame: without it, the motion vectors would be drawn for both eyes, at
		// every sample, and read by nothing.
		private static HDAdditionalCameraData _vrPathCamera;

		private static void ApplyVrRenderPath(Camera cam, bool ambientOcclusion)
		{
			HDAdditionalCameraData hd = null;
			if (VpeVrGraphics.Active && cam != null) {
				cam.TryGetComponent(out hd);
			}
			if (!ReferenceEquals(_vrPathCamera, hd)) {
				ReleaseVrRenderPath();
				if (hd == null) {
					return;
				}
				CameraFrameSettings.Enable(hd, FrameSettingsField.LitShaderMode);
				CameraFrameSettings.Enable(hd, FrameSettingsField.MotionVectors);
				CameraFrameSettings.HoldMsaa(hd, MSAAMode.None);
				_vrPathCamera = hd;
			}
			if (hd == null) {
				return;
			}
			var samples = VpeVrGraphics.MsaaSamples;
			// the lit shader mode's switch is on for deferred
			CameraFrameSettings.Set(hd, FrameSettingsField.LitShaderMode, samples <= 1);
			CameraFrameSettings.Set(hd, FrameSettingsField.MotionVectors, samples <= 1 || ambientOcclusion);
			CameraFrameSettings.SetMsaa(hd, samples switch {
				>= 8 => MSAAMode.MSAA8X,
				>= 4 => MSAAMode.MSAA4X,
				2 => MSAAMode.MSAA2X,
				_ => MSAAMode.None,
			});
		}

		private static void ReleaseVrRenderPath()
		{
			if (!ReferenceEquals(_vrPathCamera, null)) {
				CameraFrameSettings.ReleaseMsaa(_vrPathCamera);
				CameraFrameSettings.Release(_vrPathCamera, FrameSettingsField.MotionVectors);
				CameraFrameSettings.Release(_vrPathCamera, FrameSettingsField.LitShaderMode);
			}
			_vrPathCamera = null;
		}

		// The share of the output STP renders per mode, as URP's STP and the other upscalers have it.
		private static float StpScale(VpeUpscalerQuality quality) => quality switch {
			VpeUpscalerQuality.Quality => 1f / 1.5f,
			VpeUpscalerQuality.Balanced => 1f / 1.7f,
			VpeUpscalerQuality.Performance => 0.5f,
			_ => 1f / 3f,
		};

		// HDRP only runs an upscaler the active pipeline asset lists, with its dynamic resolution on; without that,
		// asking the camera for one would still turn its own anti-aliasing off.
		private static bool AssetOffers(VpeUpscaler upscaler)
		{
			if (upscaler == VpeUpscaler.Off) {
				return true;
			}
			if (GraphicsSettings.currentRenderPipeline is not HDRenderPipelineAsset asset) {
				return false;
			}
			var drs = asset.currentPlatformRenderPipelineSettings.dynamicResolutionSettings;
			var name = upscaler switch { VpeUpscaler.Dlss => "DLSS", VpeUpscaler.Fsr2 => "FSR2", _ => "STP" };
			// STP also needs the asset's dynamic resolution to be the hardware one (or a forced percentage)
			if (upscaler == VpeUpscaler.Stp && drs.dynResType != DynamicResolutionType.Hardware && !drs.forceResolution) {
				return false;
			}
			return drs.enabled && drs.advancedUpscalerNames != null && drs.advancedUpscalerNames.Contains(name);
		}

		// NVIDIA's DLSSQuality: MaximumPerformance 0, Balanced 1, MaximumQuality 2, UltraPerformance 3.
		private static uint DlssQuality(VpeUpscalerQuality quality) => quality switch {
			VpeUpscalerQuality.Quality => 2,
			VpeUpscalerQuality.Balanced => 1,
			VpeUpscalerQuality.Performance => 0,
			_ => 3,
		};

#if ENABLE_NVIDIA && ENABLE_NVIDIA_MODULE
		// The DLSS model per mode. NVIDIA's defaults in the DLSS that comes with Unity 6.5 (K for Quality, Balanced
		// and DLAA, M for Performance, L for Ultra Performance) are made for RTX 40 and newer. RTX 20 and 30 cards
		// lack the FP8 units they lean on: there M and L cost two to three times what K does, and K nearly three
		// times the older CNN model F. On an RTX 2080 Ti at 4K, F takes 1.3 ms, K 3.5, M 7.5 and L 10.6 (NVIDIA's
		// programming guide), of the 8.3 ms a frame at 120 Hz has, so those cards take the cheapest model a mode
		// has: F where it's offered (Ultra Performance and DLAA), K elsewhere (Ada and Blackwell workstation
		// cards, called RTX 2000 Ada and the like, have FP8). Newer cards get NVIDIA's
		// defaults by name, so that a benchmark can say which model ran. The command line can set one preset
		// for every mode instead: --dlss-preset=f|j|k|l|m|default.
		private static readonly System.Text.RegularExpressions.Regex RtxWithoutFp8 = new(
			@"\bRTX\s*(20|30)\d\d\b|\bTITAN RTX\b|\bQuadro RTX\b|\bRTX\s*A\d{3,4}\b",
			System.Text.RegularExpressions.RegexOptions.IgnoreCase);
		private static readonly System.Text.RegularExpressions.Regex RtxWithFp8 = new(
			@"\bAda\b|\bBlackwell\b|\bRTX PRO\b",
			System.Text.RegularExpressions.RegexOptions.IgnoreCase);

		// Only in a player, before the first frame: a new setting for the active pipeline asset makes HDRP build
		// the pipeline again, and in the editor the assets would keep what was set.
		private static void ApplyDlssPresets()
		{
			if (Application.isEditor || SystemInfo.graphicsDeviceVendorID != 0x10DE) {
				return;
			}
			var forced = CommandLineDlssPreset();
			var name = SystemInfo.graphicsDeviceName;
			var older = RtxWithoutFp8.IsMatch(name) && !RtxWithFp8.IsMatch(name);
			var offered = new List<string>();
			UnityEngine.NVIDIA.DLSSPreset For(UnityEngine.NVIDIA.DLSSQuality mode)
			{
				// the DLSS knows which models it has for a mode (in 310.5, F only for Ultra Performance and DLAA);
				// where it can't tell, the first choice stands
				var available = UnityEngine.NVIDIA.GraphicsDevice.GetAvailableDLSSPresetsForQuality(mode);
				bool Has(UnityEngine.NVIDIA.DLSSPreset preset) => available == 0 || (available & (uint)preset) != 0;
				offered.Add($"{mode} {(available == 0 ? "?" : string.Join("", System.Enum.GetValues(typeof(UnityEngine.NVIDIA.DLSSPreset)).Cast<UnityEngine.NVIDIA.DLSSPreset>().Where(p => p != UnityEngine.NVIDIA.DLSSPreset.Preset_Default && (available & (uint)p) != 0).Select(PresetName)))}");
				var choices = forced is { } one ? new[] { one }
					: older ? new[] { UnityEngine.NVIDIA.DLSSPreset.Preset_F, UnityEngine.NVIDIA.DLSSPreset.Preset_K } // the cheapest there is
					: new[] { mode switch {
						UnityEngine.NVIDIA.DLSSQuality.MaximumPerformance => UnityEngine.NVIDIA.DLSSPreset.Preset_M,
						UnityEngine.NVIDIA.DLSSQuality.UltraPerformance => UnityEngine.NVIDIA.DLSSPreset.Preset_L,
						_ => UnityEngine.NVIDIA.DLSSPreset.Preset_K,
					} };
				foreach (var preset in choices) {
					if (preset == UnityEngine.NVIDIA.DLSSPreset.Preset_Default || Has(preset)) {
						return preset;
					}
				}
				Logger.Warn("DLSS has no preset {Presets} for {Mode} here, NVIDIA's default instead.", string.Join(" or ", choices.Select(PresetName)), mode);
				return UnityEngine.NVIDIA.DLSSPreset.Preset_Default;
			}
			var quality = For(UnityEngine.NVIDIA.DLSSQuality.MaximumQuality);
			var balanced = For(UnityEngine.NVIDIA.DLSSQuality.Balanced);
			var performance = For(UnityEngine.NVIDIA.DLSSQuality.MaximumPerformance);
			var ultra = For(UnityEngine.NVIDIA.DLSSQuality.UltraPerformance);
			var dlaa = For(UnityEngine.NVIDIA.DLSSQuality.DLAA);

			var assets = new List<HDRenderPipelineAsset>();
			for (var i = 0; i < QualitySettings.names.Length; i++) {
				if (QualitySettings.GetRenderPipelineAssetAt(i) is HDRenderPipelineAsset asset && !assets.Contains(asset)) {
					assets.Add(asset);
				}
			}
			if (GraphicsSettings.defaultRenderPipeline is HDRenderPipelineAsset fallback && !assets.Contains(fallback)) {
				assets.Add(fallback);
			}
			foreach (var asset in assets) {
				var settings = asset.currentPlatformRenderPipelineSettings;
				var drs = settings.dynamicResolutionSettings;
				if (drs.DLSSRenderPresetForQuality == (uint)quality && drs.DLSSRenderPresetForBalanced == (uint)balanced
					&& drs.DLSSRenderPresetForPerformance == (uint)performance && drs.DLSSRenderPresetForUltraPerformance == (uint)ultra
					&& drs.DLSSRenderPresetForDLAA == (uint)dlaa) {
					continue;
				}
				drs.DLSSRenderPresetForQuality = (uint)quality;
				drs.DLSSRenderPresetForBalanced = (uint)balanced;
				drs.DLSSRenderPresetForPerformance = (uint)performance;
				drs.DLSSRenderPresetForUltraPerformance = (uint)ultra;
				drs.DLSSRenderPresetForDLAA = (uint)dlaa;
				settings.dynamicResolutionSettings = drs;
				asset.currentPlatformRenderPipelineSettings = settings;
			}
			Logger.Info("DLSS presets on the {Gpu:l} ({Why:l}): quality {Quality:l}, balanced {Balanced:l}, performance {Performance:l}, ultra performance {Ultra:l}, DLAA {Dlaa:l} (offered: {Offered:l})",
				name, forced != null ? "--dlss-preset" : older ? "RTX 20 or 30, the cheapest model" : "NVIDIA's defaults",
				PresetName(quality), PresetName(balanced), PresetName(performance), PresetName(ultra), PresetName(dlaa), string.Join(", ", offered));
		}

		// --dlss-preset=k or --dlss-preset k; null where the command line doesn't set one.
		private static UnityEngine.NVIDIA.DLSSPreset? CommandLineDlssPreset()
		{
			var args = System.Environment.GetCommandLineArgs();
			for (var i = 0; i < args.Length; i++) {
				string value = null;
				if (args[i].StartsWith("--dlss-preset=", System.StringComparison.OrdinalIgnoreCase)) {
					value = args[i].Substring("--dlss-preset=".Length);
				} else if (string.Equals(args[i], "--dlss-preset", System.StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) {
					value = args[i + 1];
				}
				if (value == null) {
					continue;
				}
				value = value.Trim();
				if (string.Equals(value, "default", System.StringComparison.OrdinalIgnoreCase)) {
					return UnityEngine.NVIDIA.DLSSPreset.Preset_Default;
				}
				if (System.Enum.TryParse<UnityEngine.NVIDIA.DLSSPreset>("Preset_" + value.ToUpperInvariant(), out var preset)) {
					return preset;
				}
				Logger.Warn("--dlss-preset: no preset \"{Value:l}\" (f, j, k, l, m or default).", value);
			}
			return null;
		}

		private static UnityEngine.NVIDIA.DLSSPreset DlssPresetOf(GlobalDynamicResolutionSettings drs, VpeUpscalerQuality quality) => (UnityEngine.NVIDIA.DLSSPreset)(quality switch {
			VpeUpscalerQuality.Quality => drs.DLSSRenderPresetForQuality,
			VpeUpscalerQuality.Balanced => drs.DLSSRenderPresetForBalanced,
			VpeUpscalerQuality.Performance => drs.DLSSRenderPresetForPerformance,
			_ => drs.DLSSRenderPresetForUltraPerformance,
		});

		private static string PresetName(UnityEngine.NVIDIA.DLSSPreset preset)
			=> preset == UnityEngine.NVIDIA.DLSSPreset.Preset_Default ? "default" : preset.ToString().Replace("Preset_", "");
#endif

		// HDRP orders its modes None, FXAA, TAA, SMAA; VPE's are None, FXAA, SMAA, TAA.
		private static HDAdditionalCameraData.AntialiasingMode ToHdrp(VpeAntiAliasing aa) => aa switch {
			VpeAntiAliasing.Fxaa => HDAdditionalCameraData.AntialiasingMode.FastApproximateAntialiasing,
			VpeAntiAliasing.Smaa => HDAdditionalCameraData.AntialiasingMode.SubpixelMorphologicalAntiAliasing,
			VpeAntiAliasing.Taa => HDAdditionalCameraData.AntialiasingMode.TemporalAntialiasing,
			_ => HDAdditionalCameraData.AntialiasingMode.None,
		};

		private static VpeAntiAliasing ToVpe(HDAdditionalCameraData.AntialiasingMode aa) => aa switch {
			HDAdditionalCameraData.AntialiasingMode.FastApproximateAntialiasing => VpeAntiAliasing.Fxaa,
			HDAdditionalCameraData.AntialiasingMode.SubpixelMorphologicalAntiAliasing => VpeAntiAliasing.Smaa,
			HDAdditionalCameraData.AntialiasingMode.TemporalAntialiasing => VpeAntiAliasing.Taa,
			_ => VpeAntiAliasing.None,
		};

		// The share of the frame time the shutter stays open (HDRP's own default is 0.5). At 60 frames a second a
		// fast ball crosses about its own width per frame, so High streaks it by less than half of that.
		private static float MotionBlurIntensity(int level) => (VpeMotionBlur)level switch {
			VpeMotionBlur.Low => 0.3f,
			VpeMotionBlur.Medium => 0.6f,
			VpeMotionBlur.High => 1.2f,
			_ => 0f,
		};

		// A volume with what its profile holds, for the log: the components, and for the effects the settings
		// switch, the value that says whether they render (a star marks one the profile overrides).
		private static string DescribeVolume(Volume volume)
			=> $"{volume.name} (priority {volume.priority.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}{(volume.HasInstantiatedProfile() ? "" : ", shared profile")}) {DescribeProfile(volume.HasInstantiatedProfile() ? volume.profile : volume.sharedProfile)}";

		private static string DescribeProfile(VolumeProfile profile, bool effectsOnly = false)
		{
			if (profile == null) {
				return "none";
			}
			string Mark(VolumeParameter parameter) => parameter.overrideState ? "*" : "";
			var parts = new List<string>();
			foreach (var component in profile.components) {
				if (component == null) {
					continue;
				}
				var text = component.GetType().Name + (component.active ? "" : " (inactive)");
				if (effectsOnly && component is not (Bloom or ScreenSpaceAmbientOcclusion or ScreenSpaceReflection or GlobalIllumination)) {
					continue; // a default profile has every component there is
				}
				switch (component) {
					case Bloom bloom:
						text += $" intensity {bloom.intensity.value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}{Mark(bloom.intensity)}";
						break;
					case ScreenSpaceAmbientOcclusion ao:
						text += $" intensity {ao.intensity.value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}{Mark(ao.intensity)}";
						break;
					case ScreenSpaceReflection ssr:
						text += $" enabled {ssr.enabled.value}{Mark(ssr.enabled)} transparent {ssr.enabledTransparent.value}{Mark(ssr.enabledTransparent)}";
						break;
					case GlobalIllumination gi:
						text += $" enable {gi.enable.value}{Mark(gi.enable)} fullRes {gi.fullResolutionSS.value}{Mark(gi.fullResolutionSS)}";
						break;
				}
				parts.Add(text);
			}
			return $"{profile.name} [{string.Join(", ", parts)}]";
		}

		// What a volume parameter held before a setting overrode it, with the component it belongs to: a
		// setting that's turned up again gives the volume's own value back.
		private static readonly Dictionary<VolumeParameter, (VolumeComponent Owner, bool Overridden, object Value)> Originals = new(new ByReference());

		// A volume parameter equals another one with the same value, and its hash changes with its value: as a
		// key it has to be the object itself.
		private sealed class ByReference : IEqualityComparer<VolumeParameter>
		{
			public bool Equals(VolumeParameter a, VolumeParameter b) => ReferenceEquals(a, b);
			public int GetHashCode(VolumeParameter parameter) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(parameter);
		}

		private static void Force<T>(VolumeComponent owner, VolumeParameter<T> parameter, T value)
		{
			if (!Originals.ContainsKey(parameter)) {
				Originals[parameter] = (owner, parameter.overrideState, parameter.value);
			}
			parameter.Override(value);
		}

		private static void Release<T>(VolumeParameter<T> parameter)
		{
			if (Originals.Remove(parameter, out var original)) {
				parameter.value = (T)original.Value;
				parameter.overrideState = original.Overridden;
			}
		}

		private static void ForgetOrphanedOriginals()
		{
			ManagedVolumes.RemoveWhere(v => v == null);
			List<VolumeParameter> orphaned = null;
			foreach (var entry in Originals) {
				if (entry.Value.Owner == null) {
					(orphaned ??= new List<VolumeParameter>()).Add(entry.Key);
				}
			}
			if (orphaned != null) {
				foreach (var parameter in orphaned) {
					Originals.Remove(parameter);
				}
			}
		}

		internal static void ApplyVolumeForTests(VpeGraphicsSettings s) => ApplyVolume(s, applySceneEffects: false);

		internal static (VpeShadows Shadows, bool RayTracedShadows, bool Tracing) ShadowStateForTests => (_shadows, _rayTracedShadows, _tracing);

		private static void ApplyVolume(VpeGraphicsSettings s, bool applySceneEffects = true)
		{
			// All active global volumes blend, and the table's and the player's can share a priority, so
			// the settings go to every one of them that has the effect, not just the one that happens to
			// win the tie (which made the result depend on load order). Local volumes and previously managed
			// volumes also receive SSR/GI overrides so they cannot bypass reflection quality or full-res SSGI.
			ReleaseOrphanedProfiles();
			ForgetOrphanedOriginals();
			var shadowsSetting = (VpeShadows)Mathf.Clamp(s.Shadows, 0, 2);
			// ray-traced effects only where the active pipeline asset can trace
			var rayTracing = IsRayTracingAvailable();
			var rayTracedShadows = s.RayTracedShadows && shadowsSetting != VpeShadows.Off && IsEffectSupported(VpeEffect.RayTracedShadows);
			var cam = VpeGraphics.TargetCamera;
			var camMask = VolumeLayerMaskOf(cam);
			var globalVolumes = FindGlobalVolumes(cam);
			var localVolumes = FindLocalVolumes(cam);
			// the other ray-traced effects run on a global volume; traced shadows are the lights' own
			var rtReflections = s.RayTracedReflections && rayTracing && globalVolumes.Count > 0;
			var rtGlobalIllumination = s.RayTracedGlobalIllumination && rayTracing && globalVolumes.Count > 0;
			var recursive = s.RayTracedRecursiveRendering && rayTracing && globalVolumes.Count > 0;
			// what needs the light cluster; traced shadows don't
			var tracing = rtReflections || rtGlobalIllumination || recursive;
			if (applySceneEffects) {
				_shadows = shadowsSetting;
				_rayTracedShadows = rayTracedShadows;
				_tracing = rayTracedShadows || tracing;
				ApplyLightShadows();
			}
			var reflections = s.ScreenSpaceReflections || rtReflections;
			var globalIllumination = s.ScreenSpaceGlobalIllumination || rtGlobalIllumination;
			var reflectionQuality = (VpeReflectionQuality)Mathf.Clamp(s.ReflectionQuality, 0, 2);
			if (globalVolumes.Count == 0) {
				// without a global volume we still enforce SSR/GI on existing local/managed components without adding
				// baseline components to local profiles (which only apply inside their collider bounds)
				ApplyNonGlobalReflectionAndGi(globalVolumes, localVolumes, reflections, rtReflections, reflectionQuality, globalIllumination, rtGlobalIllumination, applySceneEffects ? (int?)null : camMask);
				if (applySceneEffects) {
					// no global volume runs the recursive rendering, so no glass may stay flagged for it (it wouldn't draw)
					ApplyRecursiveMaterials(false);
					FittedClusters.Clear();
					FittedShadows.Clear();
					FitToPlayfield();
				}
				return;
			}
			var primary = PrimaryVolume(globalVolumes);
			Logger.Info("Volumes the settings go to: {Volumes:l}; default profile {Default:l}, quality profile {Quality:l}",
				string.Join("; ", globalVolumes.ConvertAll(DescribeVolume)), DescribeProfile(VolumeManager.instance.globalDefaultProfile, true), DescribeProfile(VolumeManager.instance.qualityDefaultProfile, true));

			// a table's profile may lack the component an enabled effect runs on
			var primaryProfile = ProfileOf(primary);
			if (tracing && !globalVolumes.Exists(v => ProfileOf(v).Has<LightCluster>())) {
				primaryProfile.Add<LightCluster>();
			}
			// always ensure SSR exists so quality/transparent overrides and off states don't fall back to the default profile
			if (!globalVolumes.Exists(v => ProfileOf(v).Has<ScreenSpaceReflection>())) {
				primaryProfile.Add<ScreenSpaceReflection>();
			}
			if (globalIllumination && !globalVolumes.Exists(v => ProfileOf(v).Has<GlobalIllumination>())) {
				primaryProfile.Add<GlobalIllumination>();
			}
			if (recursive && !globalVolumes.Exists(v => ProfileOf(v).Has<RecursiveRendering>())) {
				primaryProfile.Add<RecursiveRendering>();
			}

			// HDRP's default profile blurs at half the frame time, so off needs a component that says so too
			if (!_vr && !globalVolumes.Exists(v => ProfileOf(v).Has<MotionBlur>())) {
				primaryProfile.Add<MotionBlur>();
			}
			// The same goes for the other effects: where no volume has one, the default profile's applies, and
			// an inactive component hands over to it as well. So an effect that's off needs a component that
			// stays active and says so.
			if (!s.AmbientOcclusion && !globalVolumes.Exists(v => ProfileOf(v).Has<ScreenSpaceAmbientOcclusion>())) {
				primaryProfile.Add<ScreenSpaceAmbientOcclusion>();
			}
			if (!s.Bloom && !globalVolumes.Exists(v => ProfileOf(v).Has<Bloom>())) {
				primaryProfile.Add<Bloom>();
			}
			// one cascade that ends behind the table, instead of the default profile's four over 150 m
			if (!globalVolumes.Exists(v => ProfileOf(v).Has<HDShadowSettings>())) {
				primaryProfile.Add<HDShadowSettings>();
			}

			if (applySceneEffects) {
				FittedClusters.Clear();
				FittedShadows.Clear();
			}
			foreach (var volume in globalVolumes) {
				var profile = ProfileOf(volume);
				if (profile.TryGet<HDShadowSettings>(out var shadows)) {
					shadows.active = true;
					shadows.cascadeShadowSplitCount.Override(1);
					shadows.maxShadowDistance.Override(DefaultShadowDistance);
					if (applySceneEffects) {
						FittedShadows.Add(shadows);
					}
				}
				// in VR, the VR volume turns the blur off above the tables' volumes, which keep what they had
				if (!_vr && profile.TryGet<MotionBlur>(out var motionBlur)) {
					motionBlur.active = true;
					motionBlur.intensity.Override(MotionBlurIntensity(s.MotionBlur));
				}
				if (applySceneEffects && tracing && profile.TryGet<LightCluster>(out var cluster)) {
					FittedClusters.Add(cluster);
				}
				if (profile.TryGet<ScreenSpaceReflection>(out var ssr)) {
					ManagedVolumes.Add(volume);
					ApplyScreenSpaceReflection(ssr, reflections, rtReflections, reflectionQuality, activate: true);
				}
				if (profile.TryGet<ScreenSpaceAmbientOcclusion>(out var ao)) {
					ao.active = true;
					if (s.AmbientOcclusion) {
						Release(ao.intensity);
					} else {
						Force(ao, ao.intensity, 0f);
					}
					// no setting asks for ray-traced occlusion, whatever a table's profile says
					ao.rayTracing.Override(false);
				}
				if (profile.TryGet<SubSurfaceScattering>(out var sss)) {
					// the player build strips the passes of ray-traced subsurface scattering (RayTracingPassStripper)
					sss.rayTracing.Override(false);
				}
				if (profile.TryGet<PathTracing>(out var pathTracing)) {
					// and path tracing
					pathTracing.enable.Override(false);
				}
				if (profile.TryGet<Bloom>(out var bloom)) {
					bloom.active = true;
					if (s.Bloom) {
						Release(bloom.intensity);
					} else {
						Force(bloom, bloom.intensity, 0f);
					}
				}
				if (profile.TryGet<GlobalIllumination>(out var gi)) {
					ManagedVolumes.Add(volume);
					ApplyGlobalIllumination(gi, globalIllumination, rtGlobalIllumination, activate: true);
				}
				if (profile.TryGet<RecursiveRendering>(out var rr)) {
					rr.active = recursive;
					rr.enable.Override(recursive);
					// one mask for all of them, since which materials can be flagged depends on it
					rr.layerMask.Override(~0);
				}
			}
			ApplyNonGlobalReflectionAndGi(globalVolumes, localVolumes, reflections, rtReflections, reflectionQuality, globalIllumination, rtGlobalIllumination, applySceneEffects ? (int?)null : camMask);
			if (applySceneEffects) {
				ApplyRecursiveMaterials(recursive);
				if (!tracing) {
					FittedClusters.Clear();
				}
				FitToPlayfield();
			}
			Logger.Info("Ray tracing {State} (GPU support: {Gpu}, pipeline asset: {Asset}, volumes: {Volumes}); shadows {Shadows}, reflections {Reflections}, GI {Gi}, recursive {Recursive}.",
				rayTracing ? "available" : "unavailable", SystemInfo.supportsRayTracing,
				GraphicsSettings.currentRenderPipeline != null ? GraphicsSettings.currentRenderPipeline.name : "none",
				string.Join(", ", globalVolumes.ConvertAll(v => v.name)), rayTracedShadows, rtReflections, rtGlobalIllumination, recursive);
		}

		private static void ApplyScreenSpaceReflection(ScreenSpaceReflection ssr, bool reflections, bool rtReflections, VpeReflectionQuality reflectionQuality, bool activate)
		{
			if (activate) {
				ssr.active = true;
			}
			ssr.enabled.Override(reflections);
			ssr.tracing.Override(rtReflections ? RayCastingMode.RayTracing : RayCastingMode.RayMarching);
			if (!reflections) {
				// transparent surfaces trace on their own switch
				Force(ssr, ssr.enabledTransparent, false);
				Release(ssr.quality);
			} else if (reflectionQuality == VpeReflectionQuality.High || rtReflections) {
				Release(ssr.enabledTransparent);
				Release(ssr.quality);
			} else {
				// fewer steps per ray via HDRP's scalable quality tier (16/32), and no second trace for transparents
				Force(ssr, ssr.enabledTransparent, false);
				Force(ssr, ssr.quality, (int)reflectionQuality);
			}
		}

		private static void ApplyGlobalIllumination(GlobalIllumination gi, bool globalIllumination, bool rtGlobalIllumination, bool activate)
		{
			if (activate) {
				gi.active = true;
			}
			// the component does nothing until its own switch is on, and profiles can have it off
			gi.enable.Override(globalIllumination);
			gi.tracing.Override(rtGlobalIllumination ? RayCastingMode.RayTracing : RayCastingMode.RayMarching);
			if (globalIllumination) {
				// half-resolution SSGI avoids the 4x raymarch cost of full-res fallback or authored volumes
				// (including when RTGI falls back to screen-space GI without a valid acceleration structure)
				Force(gi, gi.fullResolutionSS, false);
			} else {
				Release(gi.fullResolutionSS);
			}
		}

		private static void ApplyNonGlobalReflectionAndGi(List<Volume> globalVolumes, List<Volume> localVolumes, bool reflections, bool rtReflections, VpeReflectionQuality reflectionQuality, bool globalIllumination, bool rtGlobalIllumination, int? managedLayerMaskFilter)
		{
			if (localVolumes.Count == 0 && ManagedVolumes.Count == 0) {
				return;
			}
			var handled = new HashSet<Volume>(globalVolumes);
			foreach (var volume in localVolumes) {
				if (handled.Add(volume) && TryApplyExistingReflectionAndGi(volume, reflections, rtReflections, reflectionQuality, globalIllumination, rtGlobalIllumination)) {
					ManagedVolumes.Add(volume);
				}
			}
			foreach (var volume in ManagedVolumes) {
				if (volume == null || !handled.Add(volume)) {
					continue;
				}
				if (managedLayerMaskFilter is { } mask && (mask & (1 << volume.gameObject.layer)) == 0) {
					continue;
				}
				TryApplyExistingReflectionAndGi(volume, reflections, rtReflections, reflectionQuality, globalIllumination, rtGlobalIllumination);
			}
		}

		private static bool TryApplyExistingReflectionAndGi(Volume volume, bool reflections, bool rtReflections, VpeReflectionQuality reflectionQuality, bool globalIllumination, bool rtGlobalIllumination)
		{
			var existingProfile = volume.HasInstantiatedProfile() ? volume.profile : volume.sharedProfile;
			if (existingProfile == null || (!existingProfile.Has<ScreenSpaceReflection>() && !existingProfile.Has<GlobalIllumination>())) {
				return false;
			}
			var profile = ProfileOf(volume);
			// Preserve authored active state on local/non-active volumes so inactive components never start contributing unrelated overrides
			var activate = volume.isGlobal;
			if (profile.TryGet<ScreenSpaceReflection>(out var ssr)) {
				ApplyScreenSpaceReflection(ssr, reflections, rtReflections, reflectionQuality, activate);
			}
			if (profile.TryGet<GlobalIllumination>(out var gi)) {
				ApplyGlobalIllumination(gi, globalIllumination, rtGlobalIllumination, activate);
			}
			return true;
		}


		// HDRP's ray tracing light cluster is a fixed 64x32x64 grid around the camera, as wide as the LightCluster
		// range and clipped to the lights' bounds. The room's work lights reach 10 m, so at the default range the
		// whole playfield fell into a few 30 cm cells, many with more lamps than a cell holds (HDRP leaves the rest
		// out of the reflections). Every frame, the range shrinks to the smallest cube around the camera that still
		// holds the playfield up to the glass, which keeps the cells a few centimetres wide wherever the camera is.
		//
		// The shadows are fitted the same way. A directional light's shadow map covers what the camera sees up
		// to the maximum shadow distance. The default profile spreads four cascades over 150 m, which renders
		// the table four times and gives it no more texels than one cascade that ends right behind it.
		private const float ClusterRangeMargin = 0.1f;
		private const float ShadowDistanceMargin = 0.25f;
		private const float DefaultShadowDistance = 8f; // without a table to fit to
		private static readonly List<LightCluster> FittedClusters = new List<LightCluster>();
		private static readonly List<HDShadowSettings> FittedShadows = new List<HDShadowSettings>();
		private static PlayfieldComponent _clusterPlayfield;

		private static void FitToPlayfield()
		{
			RenderPipelineManager.beginContextRendering -= FitToPlayfield;
			var on = FittedClusters.Count > 0 || FittedShadows.Count > 0 && _shadows != VpeShadows.Off;
			_clusterPlayfield = on ? Object.FindAnyObjectByType<PlayfieldComponent>() : null;
			if (on && _clusterPlayfield != null) {
				// before HDRP evaluates the cameras' volumes, and after the camera has moved for the frame
				RenderPipelineManager.beginContextRendering += FitToPlayfield;
			}
		}

		private static void FitToPlayfield(ScriptableRenderContext context, List<Camera> cameras)
		{
			var cam = VpeGraphics.TargetCamera;
			if (cam == null || _clusterPlayfield == null) {
				return;
			}
			if (FittedClusters.Count > 0) {
				var range = ClusterRange(cam.transform.position, _clusterPlayfield);
				foreach (var cluster in FittedClusters) {
					if (cluster != null) {
						cluster.cameraClusterRange.Override(range);
					}
				}
			}
			if (FittedShadows.Count > 0) {
				var distance = ShadowDistance(cam.transform.position, _clusterPlayfield);
				foreach (var shadows in FittedShadows) {
					if (shadows != null) {
						shadows.maxShadowDistance.Override(distance);
					}
				}
			}
		}

		// How far the playfield's farthest corner is from the camera, surface to glass.
		private static float ShadowDistance(Vector3 cameraPosition, PlayfieldComponent playfield)
		{
			var toWorld = playfield.transform.localToWorldMatrix * (Matrix4x4)VisualPinball.Unity.Physics.VpxToWorld;
			var distance = 0f;
			for (var i = 0; i < 8; i++) {
				var corner = toWorld.MultiplyPoint3x4(new Vector3(
					(i & 1) == 0 ? playfield.Left : playfield.Right,
					(i & 2) == 0 ? playfield.Top : playfield.Bottom,
					(i & 4) == 0 ? 0f : playfield.GlassHeight));
				distance = Mathf.Max(distance, Vector3.Distance(corner, cameraPosition));
			}
			distance = Mathf.Max(distance, LampShadowDistance(cameraPosition));
			return Mathf.Clamp(distance + ShadowDistanceMargin, 1f, 50f);
		}

		// HDRP fades a spot's shadows out over the last tenth of the maximum shadow distance, by how far the
		// camera is from the spot and not from what it lights: a spot behind the backbox would lose them.
		private const float ShadowFadeStart = 0.9f;
		private static readonly List<Light> ShadowLamps = new List<Light>();

		/// <summary>Whether the shadow distance reaches this spot, so its shadows stay wherever the camera is.</summary>
		internal static void KeepShadowsOf(Light spot, bool keep)
		{
			ShadowLamps.RemoveAll(lamp => lamp == null || lamp == spot);
			if (keep) {
				ShadowLamps.Add(spot);
			}
		}

		/// <summary>How far shadows must reach for the lamps that are on to keep theirs, 0 without any.</summary>
		internal static float LampShadowDistance(Vector3 cameraPosition)
		{
			var distance = 0f;
			foreach (var lamp in ShadowLamps) {
				if (lamp != null && lamp.isActiveAndEnabled && lamp.type == LightType.Spot) {
					distance = Mathf.Max(distance, Vector3.Distance(lamp.transform.position, cameraPosition) / ShadowFadeStart);
				}
			}
			return distance;
		}

		// The lights around the table (the room's and the studio setups') are the only ones that cast shadows:
		// the lamps on the table never do. Off takes their shadows away and Low gives them a small map; what
		// they were set up with is kept, for High to give back.
		private const int LowShadowResolution = 256;
		private static VpeShadows _shadows = VpeShadows.High;
		// whether the directional light traces its shadows, and whether anything traces at all
		private static bool _rayTracedShadows;
		private static bool _tracing;
		private static readonly Dictionary<Light, (LightShadows Shadows, bool UseOverride, int Override, int Level)> ShadowLights = new();

		internal static void ForgetDestroyedLights()
		{
			List<Light> gone = null;
			foreach (var light in ShadowLights.Keys) {
				if (light == null) {
					(gone ??= new List<Light>()).Add(light);
				}
			}
			if (gone != null) {
				foreach (var light in gone) {
					ShadowLights.Remove(light);
				}
			}
		}

		private static void ApplyLightShadows()
		{
			ForgetDestroyedLights();
			foreach (var light in Object.FindObjectsByType<HDAdditionalLightData>(FindObjectsInactive.Include)) {
				ApplyLightShadows(light);
			}
		}

		/// <summary>
		/// Gives a light the shadows the graphics settings allow. For lights set up after the settings were
		/// applied, such as a studio setup's.
		/// </summary>
		internal static void ApplyLightShadows(HDAdditionalLightData hd)
		{
			if (hd == null || !hd.TryGetComponent<Light>(out var light)) {
				return;
			}
			ApplyShadowMaps(hd, light);
			ApplyRayTracedShadows(hd, light);
		}

		// How many rays a pixel sends towards the light, and how far the denoiser looks, in pixels. A traced
		// light costs both per pixel: on an RTX 4090 at 3840 x 2160, 0.8 ms per ray, and 1.3 ms to denoise at
		// 8 pixels (2.2 ms at HDRP's 16). The table stands still under a camera that does too, so the
		// denoiser's history holds: one ray with half the reach gives the same still picture as four with
		// all of it, at well under half the time.
		private const int ShadowRays = 1;
		private const int ShadowFilterSize = 8;

		// Only the directional light traces its shadows: it is the one whose shadows show most, and every
		// traced light costs the same again (the room's four together took a 4K frame from 6 to 16 ms). The
		// spots keep their shadow maps. Whether a light traces is the setting's to say, not the table's: a
		// light a package brought with traced shadows would otherwise trace on its own. The shadow is as soft
		// as the light's angular diameter makes it, and coloured by what is transparent on the way, so clear
		// plastics and ramps still cast one. A directional light only traces into the screen-space shadow
		// buffer, and would be rasterized into it when it doesn't trace. A camera that traces also leaves out
		// the lights that aren't included for ray tracing, in what it rasterizes too: the bulb models used to
		// leave their light out, and packages exported with them still do, so every light is included: no
		// lamp may go dark with the setting.
		private static void ApplyRayTracedShadows(HDAdditionalLightData hd, Light light)
		{
			var directional = light.type == LightType.Directional;
			var trace = _rayTracedShadows && directional && light.shadows != LightShadows.None;
			hd.useRayTracedShadows = trace;
			hd.rayTraceContactShadow = false;
			if (directional) {
				hd.useScreenSpaceShadows = trace;
			}
			if (_tracing) {
				hd.includeForRayTracing = true;
			}
			if (!trace) {
				return;
			}
			hd.numRayTracingSamples = ShadowRays;
			hd.filterTracedShadow = true;
			hd.filterSizeTraced = ShadowFilterSize;
			hd.colorShadow = true;
		}

		private static void ApplyShadowMaps(HDAdditionalLightData hd, Light light)
		{
			if (!ShadowLights.TryGetValue(light, out var original)) {
				if (light.shadows == LightShadows.None || _shadows == VpeShadows.High) {
					return; // casts none, or keeps what it has
				}
				var resolution = hd.shadowResolution;
				original = (light.shadows, resolution.useOverride, resolution.@override, resolution.level);
				ShadowLights[light] = original;
			}
			switch (_shadows) {
				case VpeShadows.Off:
					light.shadows = LightShadows.None;
					break;
				case VpeShadows.Low:
					light.shadows = original.Shadows;
					hd.SetShadowResolutionOverride(true);
					hd.SetShadowResolution(LowShadowResolution);
					break;
				default:
					light.shadows = original.Shadows;
					hd.shadowResolution.level = original.Level;
					hd.shadowResolution.@override = original.Override;
					hd.SetShadowResolutionOverride(original.UseOverride);
					ShadowLights.Remove(light);
					break;
			}
		}

		/// <summary>
		/// A light was set up anew, which says whether it casts shadows: that replaces what the settings
		/// kept of it. Setting it up doesn't touch its shadow resolution, so where the settings lowered that,
		/// what is kept is still the one to give back.
		/// </summary>
		internal static void LightConfigured(HDAdditionalLightData hd)
		{
			if (hd != null && hd.TryGetComponent<Light>(out var light) && ShadowLights.TryGetValue(light, out var kept)) {
				ShadowLights[light] = (light.shadows, kept.UseOverride, kept.Override, kept.Level);
			}
			ApplyLightShadows(hd);
		}

		// The largest distance along any axis from the camera to a corner of the playfield's box, surface to glass.
		private static float ClusterRange(Vector3 cameraPosition, PlayfieldComponent playfield)
		{
			var toWorld = playfield.transform.localToWorldMatrix * (Matrix4x4)VisualPinball.Unity.Physics.VpxToWorld;
			var range = 0f;
			for (var i = 0; i < 8; i++) {
				var corner = toWorld.MultiplyPoint3x4(new Vector3(
					(i & 1) == 0 ? playfield.Left : playfield.Right,
					(i & 2) == 0 ? playfield.Top : playfield.Bottom,
					(i & 4) == 0 ? 0f : playfield.GlassHeight));
				var d = corner - cameraPosition;
				range = Mathf.Max(range, Mathf.Max(Mathf.Abs(d.x), Mathf.Max(Mathf.Abs(d.y), Mathf.Abs(d.z))));
			}
			return Mathf.Min(range + ClusterRangeMargin, 50f);
		}

		// Profiles we instantiated (Volume.profile clones the shared one on first access), so they and their
		// components can be destroyed once their volume is gone; nothing unloads them otherwise.
		private static readonly Dictionary<Volume, VolumeProfile> OwnedProfiles = new Dictionary<Volume, VolumeProfile>();
		// Volumes whose SSR/GI components have been updated, so temporarily disabled or zero-weight volumes
		// still receive off/restore transitions instead of re-enabling stale overrides later.
		private static readonly HashSet<Volume> ManagedVolumes = new HashSet<Volume>();

		private static VolumeProfile ProfileOf(Volume volume)
		{
			if (OwnedProfiles.TryGetValue(volume, out var owned)) {
				if (volume.HasInstantiatedProfile() && ReferenceEquals(volume.profile, owned)) {
					return owned;
				}
				// the volume's profile was replaced; release our detached clone before following the new one
				DestroyProfile(owned);
				OwnedProfiles.Remove(volume);
				ForgetOrphanedOriginals();
			}
			if (volume.HasInstantiatedProfile()) {
				return volume.profile; // someone else's clone
			}
			var profile = volume.profile;
			OwnedProfiles[volume] = profile;
			return profile;
		}

		private static void ReleaseOrphanedProfiles()
		{
			var orphaned = new List<Volume>();
			foreach (var entry in OwnedProfiles) {
				if (entry.Key == null || !entry.Key.HasInstantiatedProfile() || !ReferenceEquals(entry.Key.profile, entry.Value)) {
					orphaned.Add(entry.Key);
					DestroyProfile(entry.Value);
				}
			}
			foreach (var volume in orphaned) {
				OwnedProfiles.Remove(volume);
			}
		}

		private static void DestroyProfile(VolumeProfile profile)
		{
			if (profile == null) {
				return;
			}
			foreach (var component in profile.components) {
				DestroyObject(component);
			}
			DestroyObject(profile);
		}

		private static void DestroyObject(Object obj)
		{
			if (obj == null) {
				return;
			}
			if (Application.isPlaying) {
				Object.Destroy(obj);
			} else {
				Object.DestroyImmediate(obj);
			}
		}

		internal static void CleanupOrphanedState()
		{
			ReleaseOrphanedProfiles();
			ForgetOrphanedOriginals();
		}

		private static int VolumeLayerMaskOf(Camera cam)
			=> cam != null && cam.TryGetComponent<HDAdditionalCameraData>(out var hd) ? (int)hd.volumeLayerMask : ~0;

		// The active global volumes with a profile.
		// Only the volumes the camera sees: a zero-weight one, or one on a layer the camera leaves out, would
		// otherwise count as already having an effect and keep it from being added where it shows.
		private static List<Volume> FindGlobalVolumes(Camera cam)
		{
			var mask = VolumeLayerMaskOf(cam);
			var result = new List<Volume>();
			foreach (var v in Object.FindObjectsByType<Volume>(FindObjectsInactive.Exclude)) {
				if (v.isGlobal && v.enabled && v.gameObject.activeInHierarchy && v.weight > 0f && (mask & (1 << v.gameObject.layer)) != 0
					&& !HdrpEnvironmentApplier.Owns(v) && v != _vrVolume
					&& (v.sharedProfile != null || v.HasInstantiatedProfile())) {
					result.Add(v);
				}
			}
			return result;
		}

		// Local volumes on the camera's volume layers with a profile (including ones that start disabled or at
		// zero weight, so fading or enabling them later cannot bypass SSR/GI overrides).
		private static List<Volume> FindLocalVolumes(Camera cam)
		{
			var mask = VolumeLayerMaskOf(cam);
			var result = new List<Volume>();
			foreach (var v in Object.FindObjectsByType<Volume>(FindObjectsInactive.Include)) {
				if (!v.isGlobal && (mask & (1 << v.gameObject.layer)) != 0
					&& !HdrpEnvironmentApplier.Owns(v)
					&& (v.sharedProfile != null || v.HasInstantiatedProfile())) {
					result.Add(v);
				}
			}
			return result;
		}

		// Where missing components go: the highest priority, and on a tie the one with the effects.
		private static Volume PrimaryVolume(List<Volume> volumes)
		{
			Volume best = null;
			var bestScore = 0;
			foreach (var v in volumes) {
				var p = ProfileOf(v);
				var score = (p.Has<ScreenSpaceReflection>() ? 1 : 0) + (p.Has<GlobalIllumination>() ? 1 : 0);
				if (best == null || v.priority > best.priority || (Mathf.Approximately(v.priority, best.priority) && score > bestScore)) {
					best = v;
					bestScore = score;
				}
			}
			return best;
		}

		/// <summary>
		/// Whether the active pipeline asset supports ray tracing on this GPU. Reads the asset rather than
		/// the running pipeline, since a quality-level swap only rebuilds the pipeline on the next frame.
		/// </summary>
		internal static bool IsRayTracingAvailable()
			=> SystemInfo.supportsRayTracing
				&& GraphicsSettings.currentRenderPipeline is HDRenderPipelineAsset hdrp
				&& hdrp.currentPlatformRenderPipelineSettings.supportRayTracing;

		// Recursive rendering only draws materials flagged for it: HDRP checks the _RayTracing property and
		// renders the material's RayTracingPrepass pass (which the editor's material validation normally
		// toggles). We flag the clear, refractive materials, the ones whose screen-space refraction gets it
		// most wrong, and restore the ones we flagged when it's turned off. Insert covers keep their own optics.
		private const string RayTracingProperty = "_RayTracing";
		private const string RayTracingPrepassPass = "RayTracingPrepass";
		private static readonly HashSet<Material> RecursiveMaterials = new HashSet<Material>();

		private static void ApplyRecursiveMaterials(bool on)
		{
			// restore what we flagged before, then decide again (renderers may have changed)
			foreach (var material in RecursiveMaterials) {
				if (material != null) {
					SetRecursive(material, false);
				}
			}
			RecursiveMaterials.Clear();
			if (!on) {
				return;
			}
			// A flagged material isn't rasterized anymore, so a renderer outside the acceleration structure
			// would disappear: such a renderer's materials are left alone.
			var candidates = new HashSet<Material>();
			var excluded = new HashSet<Material>();
			var renderers = Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include);
			foreach (var renderer in renderers) {
				var traced = renderer.rayTracingMode != UnityEngine.Experimental.Rendering.RayTracingMode.Off;
				foreach (var material in renderer.sharedMaterials) {
					if (IsRecursiveCandidate(material)) {
						(traced ? candidates : excluded).Add(material);
					}
				}
			}
			foreach (var material in candidates) {
				if (!excluded.Contains(material) && RecursiveMaterials.Add(material)) {
					SetRecursive(material, true);
				}
			}
			Logger.Info("Recursive ray tracing on {Count} material(s).", RecursiveMaterials.Count);
		}

		private static bool IsRecursiveCandidate(Material material)
			=> material != null && material.shader != null
				&& material.HasProperty(RayTracingProperty) && material.GetFloat(RayTracingProperty) < 0.5f
				&& material.HasProperty("_RefractionModel") && material.GetFloat("_RefractionModel") > 0.5f
				&& (material.IsKeywordEnabled("_SURFACE_TYPE_TRANSPARENT") || material.renderQueue > (int)RenderQueue.GeometryLast)
				&& material.shader.name.IndexOf("Insert", System.StringComparison.OrdinalIgnoreCase) < 0;

		private static void SetRecursive(Material material, bool on)
		{
			material.SetFloat(RayTracingProperty, on ? 1f : 0f);
			material.SetShaderPassEnabled(RayTracingPrepassPass, on);
		}

		// The active global Volume with the highest priority (we read its .profile instance, so we don't
		// dirty the shared asset).
		internal static Volume FindGlobalVolume(int layerMask = ~0)
		{
			var volumes = Object.FindObjectsByType<Volume>(FindObjectsInactive.Exclude);
			Volume best = null;
			foreach (var v in volumes) {
				if (!v.isGlobal || !v.enabled || !v.gameObject.activeInHierarchy || (layerMask & (1 << v.gameObject.layer)) == 0
					|| HdrpEnvironmentApplier.Owns(v) || v == _vrVolume) {
					continue;
				}
				if (best == null || v.priority > best.priority) {
					best = v;
				}
			}
			return best;
		}
	}
}
