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
using Object = UnityEngine.Object;

namespace VisualPinball.Engine.Unity.Hdrp
{
	/// <summary>
	/// Computes and publishes the hoisted <c>_VpeSkyAverageTex</c> (1x1 <c>R32_SFloat</c>) per HDRP render
	/// request via a 1-thread compute pass at <see cref="CustomPassInjectionPoint.BeforeRendering"/> (immediately
	/// after HDRP's <c>SkyManager.UpdateEnvironment</c> binds <c>_SkyTexture</c> for that render request and
	/// before GBuffer/Forward/Transparent insert draws).
	/// </summary>
	/// <remarks>
	/// Because the 1-thread compute dispatch reads HDRP's live RenderGraph <c>_SkyTexture</c> directly on the GPU
	/// in the same pass with zero CPU readback, it stays exact on the very same frame across lighting-override
	/// volume stacks, HDRP main-light selection, on-demand rebakes, realtime skies, custom sky types, and
	/// multi-camera/XR renders. A companion pass at <see cref="CustomPassInjectionPoint.AfterPostProcess"/>
	/// resets <c>_VpeSkyAverageValid</c> to <c>0</c> at the end of every render request so subsequent probes,
	/// multipass XR dependent passes, or preview cameras with Custom Pass disabled never inherit a prior pass's
	/// sky average and cleanly fall back to the 5-tap <c>SampleSkyTexture</c> average in <c>InsertOptics.hlsl</c>.
	/// </remarks>
	public static class HdrpInsertSkyAverage
	{
		private static ComputeSkyAveragePass _computePass;
		private static ResetSkyAveragePass _resetPass;
		private static ComputeShader _shader;
		private static int _cubeArrayKernel = -1;
		private static bool _shaderLoadAttempted;
		private static RenderTexture _skyAverageTex;
		private static bool _passesRegistered;
		private static bool _hooksRegistered;

		private sealed class ComputeSkyAveragePass : CustomPass
		{
			protected override void Execute(CustomPassContext ctx) => ExecuteCompute(ctx);
		}

		private sealed class ResetSkyAveragePass : CustomPass
		{
			protected override void Execute(CustomPassContext ctx)
			{
				ctx.cmd.SetGlobalFloat(VpeInsertSkyAverage.SkyAverageValidPropertyId, 0f);
			}
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		public static void Register()
		{
			if (!_hooksRegistered) {
				_hooksRegistered = true;
				RenderPipelineManager.activeRenderPipelineCreated -= SyncPipelineRegistration;
				RenderPipelineManager.activeRenderPipelineCreated += SyncPipelineRegistration;
				RenderPipelineManager.activeRenderPipelineTypeChanged -= SyncPipelineRegistration;
				RenderPipelineManager.activeRenderPipelineTypeChanged += SyncPipelineRegistration;
#if UNITY_EDITOR
				// In the Editor, Application.quitting also fires on Play Mode exit; use EditorApplication.quitting
				// for full teardown so passes stay alive across Play Mode transitions when domain reload is disabled.
				UnityEditor.EditorApplication.playModeStateChanged -= OnEditorPlayModeChanged;
				UnityEditor.EditorApplication.playModeStateChanged += OnEditorPlayModeChanged;
				UnityEditor.EditorApplication.quitting -= Dispose;
				UnityEditor.EditorApplication.quitting += Dispose;
				UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= Dispose;
				UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += Dispose;
#else
				Application.quitting -= Dispose;
				Application.quitting += Dispose;
#endif
			}
			// HDRP clears its global CustomPass registry before BeforeSceneLoad even when domain reload is disabled,
			// so always re-register the global passes on Register().
			UnregisterPasses();
			SyncPipelineRegistration();
		}

#if UNITY_EDITOR
		private static void OnEditorPlayModeChanged(UnityEditor.PlayModeStateChange state)
		{
			if (state == UnityEditor.PlayModeStateChange.ExitingPlayMode) {
				// Release transient GPU state while keeping passes registered for Scene View / disabled domain reload.
				Shader.SetGlobalFloat(VpeInsertSkyAverage.SkyAverageValidPropertyId, 0f);
				Shader.SetGlobalFloat(VpeInsertSkyAverage.SkyAveragePropertyId, 0f);
				ReleaseTexture();
			}
		}
#endif

		private static void SyncPipelineRegistration()
		{
			if (GraphicsSettings.currentRenderPipeline is HDRenderPipelineAsset) {
				RegisterPasses();
			} else {
				UnregisterPasses();
			}
		}

		private static void RegisterPasses()
		{
			if (_passesRegistered) {
				return;
			}
			_passesRegistered = true;
			_computePass = new ComputeSkyAveragePass {
				name = "VPE Insert Sky Average",
				targetColorBuffer = CustomPass.TargetBuffer.None,
				targetDepthBuffer = CustomPass.TargetBuffer.None,
				clearFlags = ClearFlag.None,
			};
			_resetPass = new ResetSkyAveragePass {
				name = "VPE Insert Sky Average Reset",
				targetColorBuffer = CustomPass.TargetBuffer.None,
				targetDepthBuffer = CustomPass.TargetBuffer.None,
				clearFlags = ClearFlag.None,
			};
			CustomPassVolume.RegisterGlobalCustomPass(CustomPassInjectionPoint.BeforeRendering, _computePass);
			CustomPassVolume.RegisterGlobalCustomPass(CustomPassInjectionPoint.AfterPostProcess, _resetPass);
			Shader.SetGlobalFloat(VpeInsertSkyAverage.SkyAverageValidPropertyId, 0f);
			Shader.SetGlobalFloat(VpeInsertSkyAverage.SkyAveragePropertyId, 0f);
		}

		private static void UnregisterPasses()
		{
			if (_computePass != null) {
				CustomPassVolume.UnregisterGlobalCustomPass(CustomPassInjectionPoint.BeforeRendering, _computePass);
				_computePass = null;
			}
			if (_resetPass != null) {
				CustomPassVolume.UnregisterGlobalCustomPass(CustomPassInjectionPoint.AfterPostProcess, _resetPass);
				_resetPass = null;
			}
			_passesRegistered = false;
			ReleaseTexture();
		}

		private static void ExecuteCompute(CustomPassContext ctx)
		{
			var camera = ctx.hdCamera?.camera;
			if (camera == null) {
				return;
			}

			var cmd = ctx.cmd;
			if (camera.cameraType == CameraType.Preview
				|| !VpeInsertSkyAverage.SupportsComputeSkyAverage()
				|| !EnsureComputeShader()
				|| !EnsureTexture()) {
				cmd.SetGlobalFloat(VpeInsertSkyAverage.SkyAverageValidPropertyId, 0f);
				cmd.SetGlobalFloat(VpeInsertSkyAverage.SkyAveragePropertyId, 0f);
				return;
			}

			cmd.SetComputeTextureParam(_shader, _cubeArrayKernel, VpeInsertSkyAverage.SkyAverageTexOutPropertyId, _skyAverageTex);
			cmd.DispatchCompute(_shader, _cubeArrayKernel, 1, 1, 1);
			cmd.SetGlobalTexture(VpeInsertSkyAverage.SkyAverageTexPropertyId, _skyAverageTex);
			cmd.SetGlobalFloat(VpeInsertSkyAverage.SkyAverageValidPropertyId, 1f);
			cmd.SetGlobalFloat(VpeInsertSkyAverage.SkyAveragePropertyId, 0f);
		}

		private static bool EnsureComputeShader()
		{
			if (_shader != null && _cubeArrayKernel >= 0) {
				return true;
			}
			if (_shaderLoadAttempted) {
				return false;
			}
			_shaderLoadAttempted = true;
			_shader = UnityEngine.Resources.Load<ComputeShader>(VpeInsertSkyAverage.ComputeShaderResourceName);
			if (_shader == null) {
				return false;
			}
			_cubeArrayKernel = _shader.FindKernel(VpeInsertSkyAverage.CubeArrayKernelName);
			return _cubeArrayKernel >= 0;
		}

		private static bool EnsureTexture()
		{
			if (_skyAverageTex == null) {
				_skyAverageTex = VpeInsertSkyAverage.CreateSkyAverageTexture("VPE Insert Sky Average (HDRP)");
				return _skyAverageTex != null;
			}
			if (_skyAverageTex.IsCreated()) {
				return true;
			}
			if (_skyAverageTex.Create()) {
				return true;
			}
			ReleaseTexture();
			return false;
		}

		private static void ReleaseTexture()
		{
			if (_skyAverageTex == null) {
				return;
			}
			_skyAverageTex.Release();
			if (Application.isPlaying) {
				Object.Destroy(_skyAverageTex);
			} else {
				Object.DestroyImmediate(_skyAverageTex);
			}
			_skyAverageTex = null;
		}

		private static void Dispose()
		{
			RenderPipelineManager.activeRenderPipelineCreated -= SyncPipelineRegistration;
			RenderPipelineManager.activeRenderPipelineTypeChanged -= SyncPipelineRegistration;
#if UNITY_EDITOR
			UnityEditor.EditorApplication.playModeStateChanged -= OnEditorPlayModeChanged;
			UnityEditor.EditorApplication.quitting -= Dispose;
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= Dispose;
#else
			Application.quitting -= Dispose;
#endif
			UnregisterPasses();
			_shader = null;
			_cubeArrayKernel = -1;
			_shaderLoadAttempted = false;
			_hooksRegistered = false;
			Shader.SetGlobalFloat(VpeInsertSkyAverage.SkyAverageValidPropertyId, 0f);
			Shader.SetGlobalFloat(VpeInsertSkyAverage.SkyAveragePropertyId, 0f);
		}
	}
}
