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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unity.Collections;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityEngine.SceneManagement;
using VisualPinball.Unity;
using VisualPinball.Unity.Editor;
using Object = UnityEngine.Object;

namespace VisualPinball.Engine.Unity.Hdrp.Editor
{
	/// <summary>
	/// Authoring VR rooms: a template scene, validation against the room budgets, a table to preview the room with,
	/// and the export to <c>.vpr</c>. Rooms are authored in HDRP, like tables.
	/// </summary>
	public static class HdrpRoomTools
	{
		private const string Menu = "Pinball/VR Room/";
		/// <summary>The exposure tables are calibrated against (HDRP physical camera, EV100, perfect lens).</summary>
		public const float ReferenceExposure = 7.155f;
		private const string ExposureProfilePath = "Assets/VpeRoomReferenceExposure.asset";
		private const string LightingSettingsPath = "Assets/VpeRoomLighting.lighting";
		private const string PreviewName = "VPE Table Preview (not exported)";
		private const int SkySize = 256;
		private const int ProbeSize = 128;

		#region New

		[MenuItem(Menu + "New VR Room", false, 100)]
		public static void NewRoom()
		{
			if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) {
				return;
			}
			var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

			var root = new GameObject("Room");
			var room = root.AddComponent<RoomComponent>();
			room.Title = "New Room";
			room.EnsureId();
			root.AddComponent<RoomEnvironmentComponent>();

			var spot = new GameObject("Primary Spot");
			spot.transform.SetParent(root.transform, false);
			spot.AddComponent<RoomTableSpotComponent>();

			var floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
			floor.name = "Floor";
			Object.DestroyImmediate(floor.GetComponent<UnityEngine.Collider>());
			floor.transform.SetParent(root.transform, false);
			floor.isStatic = true;

			var key = new GameObject("Key Light");
			key.transform.SetParent(root.transform, false);
			key.transform.SetPositionAndRotation(new Vector3(0f, 4f, -2f), Quaternion.Euler(50f, 30f, 0f));
			var light = key.AddComponent<Light>();
			light.type = LightType.Directional;
			light.shadows = LightShadows.Soft;
			light.lightmapBakeType = LightmapBakeType.Realtime;
			if (!key.TryGetComponent<HDAdditionalLightData>(out _)) {
				key.AddComponent<HDAdditionalLightData>();
			}
			light.lightUnit = LightUnit.Lux;
			light.intensity = 80f;

			// a stand-in for the table, outside the room's root so it isn't exported
			var cabinet = GameObject.CreatePrimitive(PrimitiveType.Cube);
			cabinet.name = "Reference Cabinet (not exported)";
			cabinet.tag = "EditorOnly";
			Object.DestroyImmediate(cabinet.GetComponent<UnityEngine.Collider>());
			cabinet.transform.localScale = new Vector3(RoomTableSpotComponent.StandardWidth, RoomTableSpotComponent.LockbarHeight, RoomTableSpotComponent.CabinetLength);
			cabinet.transform.localPosition = new Vector3(0f, RoomTableSpotComponent.LockbarHeight / 2f, RoomTableSpotComponent.CabinetLength / 2f);

			var exposure = new GameObject("Reference Exposure (not exported)") { tag = "EditorOnly" };
			var volume = exposure.AddComponent<Volume>();
			volume.isGlobal = true;
			volume.priority = 100f;
			volume.sharedProfile = ReferenceExposureProfile();

			Lightmapping.lightingSettings = RoomLightingSettings();

			SceneManager.SetActiveScene(scene);
			Selection.activeGameObject = root;
			Debug.Log("A new VR room: author it below 'Room', bake the lighting (baked lights and the probes), then validate and export it. " +
				"The reference cabinet and exposure aren't exported.");
		}

		private static VolumeProfile ReferenceExposureProfile()
		{
			var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(ExposureProfilePath);
			if (profile) {
				return profile;
			}
			profile = ScriptableObject.CreateInstance<VolumeProfile>();
			var exposure = profile.Add<Exposure>(true);
			exposure.mode.value = ExposureMode.Fixed;
			exposure.fixedExposure.value = ReferenceExposure;
			AssetDatabase.CreateAsset(profile, ExposureProfilePath);
			AssetDatabase.AddObjectToAsset(exposure, profile);
			AssetDatabase.SaveAssets();
			return profile;
		}

		private static LightingSettings RoomLightingSettings()
		{
			var settings = AssetDatabase.LoadAssetAtPath<LightingSettings>(LightingSettingsPath);
			if (settings) {
				return settings;
			}
			settings = new LightingSettings {
				name = "VPE Room Lighting",
				bakedGI = true,
				realtimeGI = false,
				lightmapper = LightingSettings.Lightmapper.ProgressiveGPU,
				directionalityMode = LightmapsMode.NonDirectional,
				lightmapMaxSize = 2048,
				lightmapResolution = 20f,
				mixedBakeMode = MixedLightingMode.IndirectOnly,
			};
			AssetDatabase.CreateAsset(settings, LightingSettingsPath);
			return settings;
		}

		#endregion

		#region Validate

		public enum Severity { Info, Warning, Error }

		public readonly struct Finding
		{
			public readonly Severity Severity;
			public readonly string Message;
			public Finding(Severity severity, string message) { Severity = severity; Message = message; }
			public override string ToString() => $"{Severity}: {Message}";
		}

		private readonly struct Budget
		{
			public readonly long Triangles, TextureBytes;
			public readonly int Lights, ShadowedLights, Lightmaps, Probes;
			public Budget(long triangles, long textureBytes, int lights, int shadowedLights, int lightmaps, int probes)
			{
				Triangles = triangles; TextureBytes = textureBytes; Lights = lights; ShadowedLights = shadowedLights; Lightmaps = lightmaps; Probes = probes;
			}
		}

		// plan 8.6; starting values
		private static Budget BudgetOf(RoomBudgetTier tier) => tier switch {
			RoomBudgetTier.Light => new Budget(20_000, 32L << 20, 2, 1, 0, 1),
			_ => new Budget(300_000, 256L << 20, 4, 1, 4, 4),
		};

		[MenuItem(Menu + "Validate", false, 120)]
		public static void ValidateMenu()
		{
			var room = FindRoom();
			if (!room) {
				return;
			}
			var findings = Validate(room);
			Report(room, findings, "Validation");
		}

		/// <summary>Measures the room against its budget tier. Over budget is a warning; what a player refuses is an error.</summary>
		public static List<Finding> Validate(RoomComponent room)
		{
			var findings = new List<Finding>();
			var root = room.gameObject;
			var budget = BudgetOf(room.BudgetTier);

			if (!RoomComponent.IsValidId(room.RoomId)) {
				findings.Add(new Finding(Severity.Info, "The room gets its id at the export."));
			}
			var spots = root.GetComponentsInChildren<RoomTableSpotComponent>(false);
			if (spots.Length == 0) {
				findings.Add(new Finding(Severity.Error, "The room has no table spot."));
			} else if (spots.Count(s => s.Primary) != 1) {
				findings.Add(new Finding(Severity.Error, $"The room has {spots.Count(s => s.Primary)} primary spots; one is needed."));
			}

			foreach (var behaviour in root.GetComponentsInChildren<MonoBehaviour>(true)) {
				if (behaviour is IPackable && !RuntimeRoomReader.IsAllowed(behaviour.GetType())) {
					findings.Add(new Finding(Severity.Error, $"{behaviour.GetType().Name} on '{behaviour.name}' isn't allowed in a room. Allowed: Room, Room Table Spot, Room Ambience, Room Browser Spot."));
				}
			}

			// as the player counts them: every renderer's mesh, also one many renderers share
			long triangles = 0;
			var counts = new Dictionary<Mesh, long>();
			var materials = new HashSet<Material>();
			var transparent = 0;
			foreach (var renderer in root.GetComponentsInChildren<Renderer>(false)) {
				var mesh = renderer switch {
					SkinnedMeshRenderer skinned => skinned.sharedMesh,
					MeshRenderer => renderer.GetComponent<MeshFilter>()?.sharedMesh,
					_ => null,
				};
				if (mesh) {
					if (!counts.TryGetValue(mesh, out var count)) {
						for (var i = 0; i < mesh.subMeshCount; i++) {
							if (mesh.GetTopology(i) == MeshTopology.Triangles) {
								count += (long)mesh.GetIndexCount(i) / 3;
							}
						}
						counts[mesh] = count;
					}
					triangles += count;
				}
				foreach (var material in renderer.sharedMaterials) {
					if (material && materials.Add(material) && material.renderQueue >= (int)RenderQueue.Transparent) {
						transparent++;
					}
				}
			}
			Over(findings, "triangles", triangles, budget.Triangles);
			if (triangles > RuntimeRoomReader.MaxTriangles) {
				findings.Add(new Finding(Severity.Error, $"{triangles:N0} triangles; a player loads at most {RuntimeRoomReader.MaxTriangles:N0}."));
			}

			var textures = new HashSet<Texture>();
			foreach (var material in materials) {
				var uncovered = HdrpRoomMaterials.Uncovered(material);
				if (uncovered.Length > 0) {
					findings.Add(new Finding(Severity.Warning, $"The material '{material.name}' has shader features the player may not have been built with, " +
						$"and may show without its baked light there: {string.Join(", ", uncovered)}."));
				} else if (material.shader.name == HdrpRoomMaterials.ShaderName) {
					if (material.IsKeywordEnabled(HdrpRoomMaterials.SpecularAntiAliasing)) {
						findings.Add(new Finding(Severity.Warning, $"The material '{material.name}' has Geometric Specular AA, which a player leaves out in a room. " +
							"Make it a little rougher if its highlights shimmer."));
					}
					if (HdrpRoomMaterials.GetsFogAnyway(material)) {
						findings.Add(new Finding(Severity.Warning, $"The material '{material.name}' is transparent, with an emission map and without fog. " +
							"A player shows it with the room's fog."));
					}
				}
				if (material.HasProperty("_NormalMapSpace") && material.GetFloat("_NormalMapSpace") > 0f && material.GetTexture("_NormalMapOS")) {
					findings.Add(new Finding(Severity.Warning, $"The material '{material.name}' has an object space normal map, which isn't exported. Use a tangent space one."));
				}
				if (material.HasProperty("_SurfaceType") && material.GetFloat("_SurfaceType") > 0.5f
				    && material.HasProperty("_AlphaCutoffEnable") && material.GetFloat("_AlphaCutoffEnable") > 0.5f) {
					findings.Add(new Finding(Severity.Warning, $"The material '{material.name}' is transparent with alpha clipping, which isn't exported. " +
						"What it cuts off can show in a player; make those parts fully transparent in its texture, or the material opaque."));
				}
				foreach (var name in material.GetTexturePropertyNames()) {
					var texture = material.GetTexture(name);
					if (texture) {
						textures.Add(texture);
					}
				}
			}
			var textureBytes = textures.Sum(t => UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(t));
			var environment = root.GetComponent<RoomEnvironmentComponent>();
			var backdropBytes = environment ? BackdropBytes(environment) : 0;
			Over(findings, "MB of textures", (textureBytes + backdropBytes) >> 20, budget.TextureBytes >> 20);
			if (textureBytes > RuntimeRoomReader.MaxTextureBytes) {
				findings.Add(new Finding(Severity.Error, $"{textureBytes >> 20} MB of textures; a player loads at most {RuntimeRoomReader.MaxTextureBytes >> 20} MB."));
			}

			var lights = root.GetComponentsInChildren<Light>(false).Where(l => l.enabled && l.lightmapBakeType != LightmapBakeType.Baked).ToList();
			Over(findings, "realtime lights", lights.Count, budget.Lights);
			Over(findings, "shadowed realtime lights", lights.Count(l => l.shadows != LightShadows.None), budget.ShadowedLights);
			foreach (var mixed in root.GetComponentsInChildren<Light>(false).Where(l => l.lightmapBakeType == LightmapBakeType.Mixed)) {
				findings.Add(new Finding(Severity.Warning, $"'{mixed.name}' is mixed; rooms know baked and realtime lights only, so it counts as realtime and lights everything twice."));
			}

			// the scene can have others, of what isn't exported
			var lightmaps = LightmappedRenderers(root).Select(r => r.Index).Distinct().Select(i => LightmapSettings.lightmaps[i]).ToList();
			Over(findings, "lightmaps", lightmaps.Count, budget.Lightmaps);
			if (lightmaps.Count > 0 && LightmapSettings.lightmapsMode == LightmapsMode.CombinedDirectional) {
				findings.Add(new Finding(Severity.Warning, "The lightmaps are directional; a room carries their colour only (non-directional). Bake non-directional to see what the player shows."));
			}
			foreach (var map in lightmaps) {
				if (!IsHdrLightmap(map.lightmapColor)) {
					findings.Add(new Finding(Severity.Error, $"The lightmap '{map.lightmapColor.name}' is encoded (RGBM/dLDR). Set Lightmap Encoding to High Quality and bake again."));
				}
				if (Mathf.Max(map.lightmapColor.width, map.lightmapColor.height) > 2048) {
					findings.Add(new Finding(Severity.Warning, $"The lightmap '{map.lightmapColor.name}' is {map.lightmapColor.width}x{map.lightmapColor.height}, larger than 2048."));
				}
			}
			var probes = Probes(root);
			Over(findings, "reflection probes", probes.Length, budget.Probes);
			if (probes.Length > VpeRoomEnvironmentPayload.MaxReflectionProbes) {
				findings.Add(new Finding(Severity.Error, $"{probes.Length} reflection probes; a player loads at most {VpeRoomEnvironmentPayload.MaxReflectionProbes}."));
			}
			if (transparent > 0) {
				findings.Add(new Finding(Severity.Info, $"{transparent} transparent materials: keep them few, they cost the most in a headset."));
			}

			// a table's scene can be open beside the room's
			foreach (var volume in Object.FindObjectsByType<Volume>(FindObjectsInactive.Exclude).Where(v => v.gameObject.scene == root.scene)) {
				var profile = volume.HasInstantiatedProfile() ? volume.profile : volume.sharedProfile;
				if (profile && profile.TryGet<Exposure>(out var exposure) && exposure.active
					&& ((exposure.mode.overrideState || exposure.fixedExposure.overrideState)
						&& (exposure.mode.value != ExposureMode.Fixed || Mathf.Abs(exposure.fixedExposure.value - ReferenceExposure) > 0.01f)
						|| exposure.compensation.overrideState && Mathf.Abs(exposure.compensation.value) > 0.01f)) {
					findings.Add(new Finding(Severity.Warning, $"The volume on '{volume.name}' sets the exposure to something else than the table's reference (fixed, EV100 {ReferenceExposure}). " +
						"A player keeps the reference, so the room will look different there; fix the room's lights instead."));
				}
			}

			if (environment && environment.Sky == RoomSkyMode.SpotCapture && SpotProbe(room) == null) {
				findings.Add(new Finding(Severity.Error, "The sky is the spot capture, but no baked reflection probe covers the primary spot or is near it. Add one there and bake."));
			}
			if (environment && environment.Backdrop && BackdropProblem(environment) is { } backdropProblem) {
				findings.Add(new Finding(Severity.Warning, backdropProblem));
			}
			foreach (var probe in probes) {
				if (!BakedTexture(probe)) {
					findings.Add(new Finding(Severity.Error, $"The reflection probe '{probe.name}' isn't baked."));
				}
				if (ProbeProblem(probe) is { } problem) {
					findings.Add(new Finding(Severity.Error, problem));
				}
				if (ProbeApproximation(probe) is { } approximation) {
					findings.Add(new Finding(Severity.Warning, approximation));
				}
			}

			findings.Add(new Finding(Severity.Info, $"{triangles:N0} triangles, {textureBytes >> 20} MB of textures, {lights.Count} realtime lights, " +
				$"{lightmaps.Count} lightmaps, {probes.Length} probes{(backdropBytes > 0 ? $", a backdrop of {backdropBytes >> 20} MB" : "")} ({room.BudgetTier} budget)."));
			return findings;
		}

		private static void Over(List<Finding> findings, string what, long value, long budget)
		{
			if (value > budget) {
				findings.Add(new Finding(Severity.Warning, $"{value:N0} {what}, the budget is {budget:N0}."));
			}
		}

		private static void Report(RoomComponent room, List<Finding> findings, string title)
		{
			foreach (var finding in findings) {
				switch (finding.Severity) {
					case Severity.Error: Debug.LogError(finding.Message, room); break;
					case Severity.Warning: Debug.LogWarning(finding.Message, room); break;
					default: Debug.Log(finding.Message, room); break;
				}
			}
			var errors = findings.Count(f => f.Severity == Severity.Error);
			var warnings = findings.Count(f => f.Severity == Severity.Warning);
			EditorUtility.DisplayDialog($"Room {title}", $"{errors} errors, {warnings} warnings. The details are in the console.", "OK");
		}

		#endregion

		#region Preview

		[MenuItem(Menu + "Preview With Table…", false, 140)]
		public static async void PreviewWithTable()
		{
			var room = FindRoom();
			if (!room) {
				return;
			}
			var path = EditorUtility.OpenFilePanel("Preview the room with a table", "", "vpe");
			if (string.IsNullOrEmpty(path)) {
				return;
			}
			RemovePreview();
			// a container in the room's scene that is never saved, there before anything of the table is
			var container = new GameObject(PreviewName) { tag = "EditorOnly", hideFlags = HideFlags.DontSaveInEditor };
			SceneManager.MoveGameObjectToScene(container, room.gameObject.scene);
			_preview = container;
			var loading = new System.Threading.CancellationTokenSource();
			_previewLoading = loading;
			GameObject table = null;
			var reader = new RuntimePackageReader(path);
			try {
				// outside play mode nobody registered the pipeline's materials yet
				VpeMaterialResolverBootstrap.EnsureRegistered();
				table = await reader.ImportIntoScene(container.transform, loading.Token);
				if (!container || _preview != container) {
					// removed or replaced meanwhile: nothing of this request stays, also a root made after its
					// container was gone
					if (container) {
						Object.DestroyImmediate(container);
					}
					if (table) {
						Object.DestroyImmediate(table);
					}
					reader.SceneImport?.Dispose();
					return;
				}
				// its meshes, textures and materials go with the preview
				_previewImport = reader.SceneImport;
				foreach (var t in container.GetComponentsInChildren<Transform>(true)) {
					t.gameObject.hideFlags |= HideFlags.DontSaveInEditor;
				}
				var spot = room.GetComponentsInChildren<RoomTableSpotComponent>().FirstOrDefault(s => s.Primary);
				if (spot) {
					PlaceAtSpot(container.transform, table, spot.transform);
				}
				table.SetActive(true);
				Selection.activeGameObject = table;
			} catch (OperationCanceledException) {
				// removed or replaced meanwhile
				reader.SceneImport?.Dispose();
			} catch (Exception e) {
				if (_preview == container) {
					RemovePreview();
				} else if (container) {
					Object.DestroyImmediate(container);
				}
				reader.SceneImport?.Dispose();
				Debug.LogException(e);
				EditorUtility.DisplayDialog("Preview With Table", e.Message, "OK");
			} finally {
				if (_previewLoading == loading) {
					_previewLoading = null;
				}
				loading.Dispose();
			}
		}

		// as the player stands a table in a room: the floor point below its lockbar on the spot, its heading the spot's
		private static void PlaceAtSpot(Transform container, GameObject table, Transform spot)
		{
			var component = table.GetComponentInChildren<TableComponent>(true);
			TableReferenceFrame frame;
			try {
				frame = TableReferenceFrame.FromTable(component, simulateActivation: true);
			} catch (Exception e) when (e is ArgumentException) {
				Debug.LogWarning($"The table's lockbar can't be found ({e.Message}); its root stands on the spot instead.");
				container.SetPositionAndRotation(spot.position, Quaternion.Euler(0f, spot.eulerAngles.y, 0f));
				return;
			}
			var turn = Quaternion.Euler(0f, spot.eulerAngles.y - frame.HeadingDegrees, 0f);
			var origin = (Vector3)frame.Origin;
			container.SetPositionAndRotation(spot.position + turn * (container.position - origin), turn * container.rotation);
		}

		[MenuItem(Menu + "Remove Table Preview", false, 141)]
		public static void RemovePreview()
		{
			_previewLoading?.Cancel();
			_previewLoading = null;
			if (_preview) {
				Object.DestroyImmediate(_preview);
			}
			_preview = null;
			_previewImport?.Dispose();
			_previewImport = null;
			// one left from before a domain reload: never saved, so the flags tell it from authored objects
			for (var i = 0; i < SceneManager.sceneCount; i++) {
				var scene = SceneManager.GetSceneAt(i);
				if (!scene.isLoaded) {
					continue;
				}
				foreach (var go in scene.GetRootGameObjects()) {
					if (go.name == PreviewName && (go.hideFlags & HideFlags.DontSaveInEditor) != 0) {
						Object.DestroyImmediate(go);
					}
				}
			}
		}

		private static GameObject _preview;
		private static IDisposable _previewImport;
		private static System.Threading.CancellationTokenSource _previewLoading;

		#endregion

		#region Export

		[MenuItem(Menu + "Export .vpr…", false, 160)]
		public static async void ExportMenu()
		{
			var room = FindRoom();
			if (!room) {
				return;
			}
			var findings = Validate(room);
			if (findings.Any(f => f.Severity == Severity.Error)) {
				Report(room, findings, "Export");
				return;
			}
			foreach (var finding in findings.Where(f => f.Severity == Severity.Warning)) {
				Debug.LogWarning(finding.Message, room);
			}
			var path = EditorUtility.SaveFilePanel("Export the VR room", "", SafeName(room.Title) + RoomFileExtension, RoomFileExtension.TrimStart('.'));
			if (string.IsNullOrEmpty(path)) {
				return;
			}
			RoomExportOptions options;
			try {
				options = ExportOptions(room);
			} catch (Exception e) {
				Debug.LogException(e, room);
				EditorUtility.DisplayDialog("Export .vpr", e.Message, "OK");
				return;
			}
			await VpeExportRunner.RunAsync(PackageWriter.ForRoom(room.gameObject, options), path, "Exporting Room");
		}

		private const string RoomFileExtension = ".vpr";

		/// <summary>The <see cref="ExportOptions"/> of a room that is valid, with its warnings in the console.</summary>
		/// <exception cref="InvalidOperationException">The room has errors.</exception>
		public static RoomExportOptions CheckedExportOptions(RoomComponent room)
		{
			var findings = Validate(room);
			var errors = findings.Where(f => f.Severity == Severity.Error).Select(f => f.Message).ToArray();
			if (errors.Length > 0) {
				throw new InvalidOperationException($"The VR room '{room.Title}' can't be exported:\n{string.Join("\n", errors)}");
			}
			foreach (var finding in findings.Where(f => f.Severity == Severity.Warning)) {
				Debug.LogWarning($"VR room '{room.Title}': {finding.Message}");
			}
			return ExportOptions(room);
		}

		/// <summary>The environment and generated lighting of the room's export, from its environment component and baked probes.</summary>
		public static RoomExportOptions ExportOptions(RoomComponent room)
		{
			var root = room.gameObject;
			var options = new RoomExportOptions { Environment = new VpeRoomEnvironmentPayload() };
			var environment = root.GetComponent<RoomEnvironmentComponent>();
			if (environment) {
				if (environment.Sky == RoomSkyMode.SpotCapture) {
					var probe = SpotProbe(room) ?? throw new InvalidOperationException("No baked reflection probe covers the primary spot or is near it, so there is no sky.");
					var sky = new VpeRoomEnvironmentPayload.SkyData {
						Kind = VpeRoomEnvironmentPayload.SkyKinds.Cubemap,
						Cubemap = "lighting/sky.dds",
						// the probe's texels are radiance already, divided by HDRP's range compression: the sky
						// shines with them as they were captured
						IntensityEv = Mathf.Log(Mathf.Max(1e-4f, RangeCompression(probe)), 2f),
						Rotation = environment.Rotation,
					};
					options.Lighting[sky.Cubemap] = ToBc6hCube(BakedTexture(probe), SkySize, ToRoom(root));
					options.Environment.Sky = sky;
				} else {
					options.Environment.Sky = RoomExportOptions.AuthoredSky(environment);
				}
				if (environment.Backdrop) {
					var backdrop = new VpeRoomEnvironmentPayload.BackdropData {
						Cubemap = "lighting/backdrop.dds",
						IntensityEv = environment.BackdropIntensityEv,
						// set up in the scene, like the scene's own sky: into the root's axes by its heading, so
						// the picture isn't sampled again
						Rotation = environment.BackdropRotation - root.transform.eulerAngles.y,
					};
					options.Environment.Backdrop = backdrop;
					options.Lighting[backdrop.Cubemap] = ToBc6hCube(environment.Backdrop, (int)environment.BackdropSize, Quaternion.identity);
				}
				options.Environment.Fog = RoomExportOptions.AuthoredFog(environment);
			}
			var index = 0;
			foreach (var probe in Probes(root)) {
				var texture = BakedTexture(probe);
				if (!texture) {
					throw new InvalidOperationException($"The reflection probe '{probe.name}' isn't baked.");
				}
				if (ProbeProblem(probe) is { } problem) {
					throw new InvalidOperationException(problem);
				}
				var file = $"lighting/probe-{index++}.dds";
				options.Lighting[file] = ToBc6hCube(texture, ProbeSize, ToRoom(root));
				options.Environment.ReflectionProbes.Add(ProbeData(probe, file));
				options.ProbeNodes.Add(probe.transform);
			}
			AddLightmaps(root, options);
			return options;
		}

		// what the exported backdrop takes on the GPU: BC6H is a byte per texel, and its mips a third on top
		private static long BackdropBytes(RoomEnvironmentComponent environment)
		{
			if (!environment.Backdrop) {
				return 0;
			}
			long size = Mathf.Min(environment.Backdrop.width, (int)environment.BackdropSize);
			return size * size * 6 * 4 / 3;
		}

		// import settings a backdrop suffers from
		private static string BackdropProblem(RoomEnvironmentComponent environment)
		{
			var backdrop = environment.Backdrop;
			var smaller = backdrop.width > (int)environment.BackdropSize;
			if (smaller && backdrop.mipmapCount == 1) {
				return $"The backdrop '{backdrop.name}' has no mipmaps, so its export works on all {backdrop.width} pixels per face, which takes a lot of memory. Turn on Generate Mipmaps in its import settings.";
			}
			if (AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(backdrop)) is TextureImporter importer) {
				var settings = new TextureImporterSettings();
				importer.ReadTextureSettings(settings);
				// a glossy reflection's first mip is sharp, a diffuse one is blurred altogether
				if (settings.cubemapConvolution == TextureImporterCubemapConvolution.Diffuse
				    || smaller && settings.cubemapConvolution == TextureImporterCubemapConvolution.Specular) {
					return $"The backdrop '{backdrop.name}' is imported for lighting, which blurs it. Set Convolution Type to None in its import settings.";
				}
			}
			return null;
		}

		// the exported renderers with a baked lightmap, and its index among the scene's
		private static List<(MeshRenderer Renderer, int Index)> LightmappedRenderers(GameObject root)
		{
			var maps = LightmapSettings.lightmaps ?? Array.Empty<LightmapData>();
			var renderers = new List<(MeshRenderer Renderer, int Index)>();
			foreach (var renderer in root.GetComponentsInChildren<MeshRenderer>(false)) {
				var index = renderer.lightmapIndex;
				// one that is disabled or has no mesh isn't exported
				if (renderer.enabled && renderer.TryGetComponent<MeshFilter>(out var filter) && filter.sharedMesh && index >= 0 && index < maps.Length && maps[index].lightmapColor) {
					renderers.Add((renderer, index));
				}
			}
			return renderers;
		}

		// The baked lightmaps the room's renderers use, renumbered from 0, and each renderer's place in them. The
		// meshes keep their second UV set through the glTF (TEXCOORD_1).
		private static void AddLightmaps(GameObject root, RoomExportOptions options)
		{
			var maps = LightmapSettings.lightmaps;
			var used = new Dictionary<int, int>();
			var renderers = new List<(Renderer Renderer, int Index)>();
			foreach (var (renderer, index) in LightmappedRenderers(root)) {
				if (!used.TryGetValue(index, out var dense)) {
					used[index] = dense = used.Count;
				}
				renderers.Add((renderer, dense));
			}
			if (used.Count == 0) {
				return;
			}
			// non-directional only: directional maps hold world-axis vectors, which would have to turn with the
			// room (at the export and again where the player stands it)
			var lightmaps = new VpeRoomEnvironmentPayload.LightmapsData { Mode = VpeRoomEnvironmentPayload.LightmapModes.NonDirectional };
			foreach (var (source, dense) in used.OrderBy(u => u.Value)) {
				if (!IsHdrLightmap(maps[source].lightmapColor)) {
					throw new InvalidOperationException($"The lightmap '{maps[source].lightmapColor.name}' is {maps[source].lightmapColor.graphicsFormat}, encoded (RGBM/dLDR). Set Lightmap Encoding to High Quality in the player settings and bake again.");
				}
				var map = new VpeRoomEnvironmentPayload.LightmapData { Color = $"lighting/lightmap-{dense}.dds" };
				options.Lighting[map.Color] = To2D(maps[source].lightmapColor, VpeDdsFormat.Bc6h);
				lightmaps.Maps.Add(map);
			}
			foreach (var (renderer, dense) in renderers) {
				var s = renderer.lightmapScaleOffset;
				lightmaps.Renderers.Add(new VpeRoomEnvironmentPayload.RendererData {
					Slot = Array.IndexOf(renderer.GetComponents<Renderer>(), renderer),
					Index = dense,
					ScaleOffset = new[] { s.x, s.y, s.z, s.w },
				});
				options.LightmapRendererNodes.Add(renderer.transform);
			}
			options.Environment.Lightmaps = lightmaps;
		}

		// a lightmap stored as HDR, not RGBM or dLDR, which a plain copy would lose
		private static bool IsHdrLightmap(Texture texture)
			=> texture && GraphicsFormatUtility.IsHDRFormat(texture.graphicsFormat);

		/// <summary>
		/// A 2D texture as BC6H (HDR colour) or BC7 (linear, the directional maps) with all its mips: drawn on the GPU (so
		/// compressed and unreadable sources work), read back and compressed by the editor.
		/// </summary>
		public static VpeDdsImage To2D(Texture source, VpeDdsFormat format)
		{
			if (!source || source.dimension != TextureDimension.Tex2D) {
				throw new InvalidOperationException($"'{(source ? source.name : "nothing")}' is no 2D texture.");
			}
			var hdr = format == VpeDdsFormat.Bc6h;
			var width = source.width;
			var height = source.height;
			var rt = new RenderTexture(width, height, 0, hdr ? RenderTextureFormat.ARGBHalf : RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) {
				useMipMap = true,
				autoGenerateMips = false,
				name = "VPE Room Export",
			};
			rt.Create();
			var texture = new Texture2D(width, height, hdr ? TextureFormat.RGBAHalf : TextureFormat.RGBA32, true, true);
			var active = RenderTexture.active;
			try {
				Graphics.Blit(source, rt);
				RenderTexture.active = active;
				rt.GenerateMips();
				var mips = texture.mipmapCount;
				for (var mip = 0; mip < mips; mip++) {
					var request = AsyncGPUReadback.Request(rt, mip, hdr ? GraphicsFormat.R16G16B16A16_SFloat : GraphicsFormat.R8G8B8A8_UNorm);
					request.WaitForCompletion();
					if (request.hasError) {
						throw new InvalidOperationException($"The GPU couldn't read back mip {mip} of '{source.name}'.");
					}
					texture.SetPixelData(request.GetData<byte>(), mip);
				}
				texture.Apply(false, false);
				EditorUtility.CompressTexture(texture, hdr ? TextureFormat.BC6H : TextureFormat.BC7, TextureCompressionQuality.Normal);
				if (texture.format != (hdr ? TextureFormat.BC6H : TextureFormat.BC7)) {
					throw new InvalidOperationException($"The editor couldn't compress '{source.name}' to {format}.");
				}
				var data = new List<byte>();
				for (var mip = 0; mip < mips; mip++) {
					data.AddRange(texture.GetPixelData<byte>(mip).ToArray());
				}
				return new VpeDdsImage(format, width, height, mips, 1, data.ToArray());
			} finally {
				RenderTexture.active = active;
				Object.DestroyImmediate(texture);
				rt.Release();
				Object.DestroyImmediate(rt);
			}
		}

		// The export drops the room root's own placement: what was baked in world axes goes into the root's.
		private static Quaternion ToRoom(GameObject root) => Quaternion.Inverse(root.transform.rotation);

		// HDRP keeps its probes' settings on HDAdditionalReflectionData; the legacy fields are for the others.
		private static VpeRoomEnvironmentPayload.ProbeData ProbeData(ReflectionProbe probe, string file)
		{
			var hdrp = probe.GetComponent<HDAdditionalReflectionData>();
			if (!hdrp) {
				return new VpeRoomEnvironmentPayload.ProbeData {
					Cubemap = file,
					Size = new PackableFloat3(probe.size.x, probe.size.y, probe.size.z),
					Offset = new PackableFloat3(probe.center.x, probe.center.y, probe.center.z),
					BoxProjection = probe.boxProjection,
					BlendDistance = probe.blendDistance,
					Importance = probe.importance,
					Intensity = probe.intensity,
				};
			}
			var influence = hdrp.influenceVolume;
			var box = influence.shape == InfluenceShape.Box;
			// HDRP sizes its influence in metres, whatever the probe's scale; the package in the node's own units
			var size = Unscaled(box ? influence.boxSize : Vector3.one * (2f * influence.sphereRadius), probe.transform.lossyScale);
			var blend = box
				? Mathf.Max(MaxComponent(influence.boxBlendDistancePositive), MaxComponent(influence.boxBlendDistanceNegative))
				: influence.sphereBlendDistance;
			return new VpeRoomEnvironmentPayload.ProbeData {
				Cubemap = file,
				Size = new PackableFloat3(size.x, size.y, size.z),
				// HDRP captures at the probe, the centre of its influence
				Offset = new PackableFloat3(0f, 0f, 0f),
				BoxProjection = box && !hdrp.isProjectionInfinite,
				BlendDistance = blend,
				Importance = hdrp.importance,
				// the baked texels are divided by the range compression
				Intensity = hdrp.multiplier * RangeCompression(probe),
			};
		}

		private static float MaxComponent(Vector3 v) => Mathf.Max(v.x, Mathf.Max(v.y, v.z));

		private static Vector3 Unscaled(Vector3 size, Vector3 scale) => new(Unscaled(size.x, scale.x), Unscaled(size.y, scale.y), Unscaled(size.z, scale.z));

		private static float Unscaled(float size, float scale) => Mathf.Abs(scale) > 1e-6f ? size / Mathf.Abs(scale) : size;

		private static float RangeCompression(ReflectionProbe probe)
		{
			var hdrp = probe.GetComponent<HDAdditionalReflectionData>();
			return hdrp ? Mathf.Max(1e-4f, hdrp.rangeCompressionFactor) : 1f;
		}

		// the room's probes, without those that are switched off
		private static ReflectionProbe[] Probes(GameObject root) => root.GetComponentsInChildren<ReflectionProbe>(false)
			.Where(p => p.enabled && (!p.TryGetComponent<HDAdditionalReflectionData>(out var hdrp) || hdrp.enabled && !hdrp.IsTurnedOff())).ToArray();

		// what the export can't carry of an HDRP probe
		private static string ProbeProblem(ReflectionProbe probe)
		{
			var hdrp = probe.GetComponent<HDAdditionalReflectionData>();
			if (!hdrp) {
				return null;
			}
			if (hdrp.settings.proxySettings.capturePositionProxySpace.sqrMagnitude > 1e-6f) {
				return $"The reflection probe '{probe.name}' captures away from its centre; rooms capture at the probe. Set its capture position to 0.";
			}
			if (hdrp.influenceVolume.shape != InfluenceShape.Box) {
				return $"The reflection probe '{probe.name}' has a spherical influence; a room's probes are boxes. Set its shape to Box.";
			}
			if (hdrp.proxyVolume) {
				return $"The reflection probe '{probe.name}' has a proxy volume; rooms project on the influence volume. Remove the proxy volume.";
			}
			return null;
		}

		// what of an HDRP probe the export carries only roughly
		private static string ProbeApproximation(ReflectionProbe probe)
		{
			var hdrp = probe.GetComponent<HDAdditionalReflectionData>();
			if (!hdrp) {
				return null;
			}
			var influence = hdrp.influenceVolume;
			var positive = influence.boxBlendDistancePositive;
			var negative = influence.boxBlendDistanceNegative;
			var smallest = Mathf.Min(Mathf.Min(positive.x, Mathf.Min(positive.y, positive.z)), Mathf.Min(negative.x, Mathf.Min(negative.y, negative.z)));
			var largest = Mathf.Max(MaxComponent(positive), MaxComponent(negative));
			return influence.shape == InfluenceShape.Box && largest - smallest > 1e-3f
				? $"The reflection probe '{probe.name}' blends over {smallest:0.##} to {largest:0.##} m depending on the side; a room's probe has one distance, so it's exported with {largest:0.##} m."
				: null;
		}

		private static Texture BakedTexture(ReflectionProbe probe)
		{
			var hdrp = probe.GetComponent<HDAdditionalReflectionData>();
			if (hdrp && hdrp.mode != ProbeSettings.Mode.Baked) {
				// HDRP keeps the last bake of a probe that isn't baked anymore
				return null;
			}
			return hdrp && hdrp.bakedTexture ? hdrp.bakedTexture : probe.bakedTexture;
		}

		// the baked probe the primary spot's capture is: the one whose influence a head at the spot is in, however far its
		// centre is (a corridor has one long box), or else the nearest one within 3 m
		private static ReflectionProbe SpotProbe(RoomComponent room)
		{
			var spot = room.GetComponentsInChildren<RoomTableSpotComponent>(false).FirstOrDefault(s => s.Primary);
			if (!spot) {
				return null;
			}
			var head = spot.transform.TransformPoint(new Vector3(0f, 1.2f, -0.5f));
			return Probes(room.gameObject)
				.Where(p => BakedTexture(p))
				.Select(p => (Probe: p, Covers: Covers(p, head), Distance: (p.transform.position - head).magnitude))
				.Where(p => p.Covers || p.Distance < 3f)
				.OrderByDescending(p => p.Covers)
				.ThenBy(p => p.Distance)
				.Select(p => p.Probe)
				.FirstOrDefault();
		}

		private static bool Covers(ReflectionProbe probe, Vector3 position)
		{
			var hdrp = probe.GetComponent<HDAdditionalReflectionData>();
			if (!hdrp) {
				return probe.bounds.Contains(position);
			}
			// HDRP's influence turns with the probe and is in metres, whatever the probe's scale
			var influence = hdrp.influenceVolume;
			var local = Quaternion.Inverse(probe.transform.rotation) * (position - probe.transform.position);
			return influence.shape == InfluenceShape.Box
				? new Bounds(Vector3.zero, influence.boxSize).Contains(local)
				: local.magnitude <= influence.sphereRadius;
		}

		/// <summary>
		/// A cubemap as BC6H with all its mips, at most <paramref name="maxSize"/> per face: drawn into a half-float cube
		/// on the GPU (so compressed and unreadable sources work), read back and compressed by the editor.
		/// </summary>
		public static VpeDdsImage ToBc6hCube(Texture source, int maxSize, Quaternion rotation)
		{
			if (!source || source.dimension != TextureDimension.Cube) {
				throw new InvalidOperationException($"'{(source ? source.name : "nothing")}' is no cubemap.");
			}
			// turned on the GPU, at the source's first mip that's small enough (HDRP bakes without mips)
			var rendered = VpeCubemapRotation.Rotate(source, rotation, maxSize, "VPE Room Export");
			var size = rendered.width;
			var faces = new Color[6][];
			var readback = new Cubemap(size, TextureFormat.RGBAHalf, false);
			Cubemap cube = null;
			try {
				for (var face = 0; face < 6; face++) {
					var request = AsyncGPUReadback.Request(rendered, 0, 0, size, 0, size, face, 1, TextureFormat.RGBAHalf);
					request.WaitForCompletion();
					if (request.hasError) {
						throw new InvalidOperationException($"The GPU couldn't read back face {face} of '{source.name}'.");
					}
					readback.SetPixelData(request.GetData<byte>(), 0, (CubemapFace)face);
					faces[face] = readback.GetPixels((CubemapFace)face);
				}
				// down to the size asked for, then a box-filtered mip chain (not a specular convolution: HDRP
				// convolves again from the top mip, URP samples these)
				while (size > maxSize && size > 1) {
					for (var face = 0; face < 6; face++) {
						faces[face] = Halve(faces[face], size);
					}
					size /= 2;
				}
				cube = new Cubemap(size, TextureFormat.RGBAHalf, true);
				for (var face = 0; face < 6; face++) {
					cube.SetPixels(faces[face], (CubemapFace)face);
				}
				cube.Apply(true, false);
				var mips = cube.mipmapCount;
				EditorUtility.CompressCubemapTexture(cube, TextureFormat.BC6H, TextureCompressionQuality.Normal);
				if (cube.format != TextureFormat.BC6H) {
					throw new InvalidOperationException("The editor couldn't compress the cubemap to BC6H.");
				}
				var data = new List<byte>();
				for (var face = 0; face < 6; face++) {
					for (var mip = 0; mip < mips; mip++) {
						data.AddRange(cube.GetPixelData<byte>(mip, (CubemapFace)face).ToArray());
					}
				}
				return new VpeDdsImage(VpeDdsFormat.Bc6h, size, size, mips, 6, data.ToArray());
			} finally {
				Object.DestroyImmediate(readback);
				if (cube) {
					Object.DestroyImmediate(cube);
				}
				rendered.Release();
				Object.DestroyImmediate(rendered);
			}
		}

		// a square face at half the size, each texel the mean of four
		private static Color[] Halve(Color[] pixels, int size)
		{
			var half = size / 2;
			var result = new Color[half * half];
			for (var y = 0; y < half; y++) {
				for (var x = 0; x < half; x++) {
					var i = 2 * y * size + 2 * x;
					result[y * half + x] = (pixels[i] + pixels[i + 1] + pixels[i + size] + pixels[i + size + 1]) * 0.25f;
				}
			}
			return result;
		}

		#endregion

		private static RoomComponent FindRoom()
		{
			var selected = Selection.activeGameObject ? Selection.activeGameObject.GetComponentInParent<RoomComponent>() : null;
			if (selected) {
				return selected;
			}
			var rooms = Object.FindObjectsByType<RoomComponent>(FindObjectsInactive.Exclude);
			if (rooms.Length == 1) {
				return rooms[0];
			}
			EditorUtility.DisplayDialog("VR Room", rooms.Length == 0
				? "There is no room in the open scenes. Create one with Pinball > VR Room > New VR Room."
				: "There are several rooms; select the one you mean.", "OK");
			return null;
		}

		private static string SafeName(string title)
		{
			var name = string.IsNullOrWhiteSpace(title) ? "room" : title.Trim();
			foreach (var c in Path.GetInvalidFileNameChars()) {
				name = name.Replace(c, '-');
			}
			return name;
		}
	}
}
