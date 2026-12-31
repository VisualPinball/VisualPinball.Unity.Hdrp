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
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;
using RenderPipeline = UnityEngine.Rendering.RenderPipeline;

namespace VisualPinball.Engine.Unity.Hdrp.Tests
{
	public sealed class HdrpRoomMaterialsTests
	{
		private const string CollectionPath = "Assets/Settings/VpeResolverVariants.shadervariants";

		private readonly List<Object> _made = new();

		[TearDown]
		public void TearDown()
		{
			_made.ForEach(Object.DestroyImmediate);
			_made.Clear();
		}

		private T Made<T>(T made) where T : Object
		{
			_made.Add(made);
			return made;
		}

		private Material Lit(Action<Material> setUp = null)
		{
			var material = Made(new Material(Shader.Find("HDRP/Lit")) { name = "Wall" });
			material.SetColor("_BaseColor", new Color(0.7f, 0.4f, 0.2f, 0.6f));
			material.SetFloat("_Metallic", 0.3f);
			material.SetFloat("_Smoothness", 0.65f);
			setUp?.Invoke(material);
			HDMaterial.ValidateMaterial(material);
			return material;
		}

		private Texture2D Map(Func<float, Color> color, bool linear)
		{
			var map = Made(new Texture2D(16, 16, TextureFormat.RGBA32, false, linear));
			for (var i = 0; i < 256; i++) {
				map.SetPixel(i % 16, i / 16, color((i % 16) / 15f));
			}
			map.Apply();
			return map;
		}

		private Texture2D Mask() => Map(x => new Color(x, 1f - x * 0.5f, 0f, 1f - x), true);

		private static void Transparent(Material material)
		{
			HDMaterial.SetSurfaceType(material, true);
			material.SetFloat("_ReceivesSSRTransparent", 0f);
		}

		private static readonly Dictionary<string, Action<HdrpRoomMaterialsTests, Material>> Looks = new() {
			["plain"] = (_, _) => { },
			["two-sided"] = (_, m) => m.SetFloat("_DoubleSidedEnable", 1f),
			["mask"] = (t, m) => m.SetTexture("_MaskMap", t.Mask()),
			["emissive"] = (t, m) => {
				m.SetTexture("_EmissiveColorMap", t.Map(x => new Color(x, 0f, 1f - x), false));
				m.SetColor("_EmissiveColor", Color.white * 100f);
			},
			["glowing without a map"] = (_, m) => m.SetColor("_EmissiveColor", Color.red * 100f),
			["cut out"] = (t, m) => {
				m.SetColor("_BaseColor", Color.white);
				m.SetTexture("_BaseColorMap", t.Map(x => new Color(1f, x, 1f, Mathf.Repeat(x * 2.2f, 1f)), false));
				HDMaterial.SetAlphaClipping(m, true);
			},
			["transparent"] = (_, m) => Transparent(m),
			["transparent, two-sided, no fog"] = (_, m) => {
				Transparent(m);
				m.SetFloat("_DoubleSidedEnable", 1f);
				m.SetFloat("_EnableFogOnTransparent", 0f);
			}
		};

		private static IEnumerable<string> LookNames => Looks.Keys;

		[TestCaseSource(nameof(LookNames))]
		public void AnAdaptedMaterialHasOneOfTheSetsAndLooksTheSame(string look)
		{
			var material = Lit(m => Looks[look](this, m));
			var before = Render(material);
			// what changes from picture to picture anyway
			var noise = Difference(before, Render(material));
			var blank = Render(null);

			HdrpRoomMaterials.Adapt(material);

			var keywords = material.enabledKeywords.Select(k => k.name).OrderBy(k => k, StringComparer.Ordinal).ToArray();
			Assert.That(HdrpRoomMaterials.FeatureSets.Any(s => s.SequenceEqual(keywords)), Is.True, string.Join(" ", keywords));
			var after = Render(material);
			Assert.That(Difference(before, blank), Is.GreaterThan(1f), "the picture shows the material");
			Assert.That(Difference(before, after), Is.LessThan(noise + 0.02f), $"noise {noise}");
			TestContext.WriteLine($"{look}: {Difference(before, after)}, noise {noise}, against nothing {Difference(before, blank)}");
		}

		[Test]
		public void FogOnlyChangesATransparentMaterialThatHasIt()
		{
			var fogged = Lit(Transparent);
			var clear = Lit(m => {
				Transparent(m);
				m.SetFloat("_EnableFogOnTransparent", 0f);
			});
			Assert.That(Difference(Render(fogged), Render(clear)), Is.GreaterThan(1f), "the pictures have fog");
			HdrpRoomMaterials.Adapt(fogged);
			HdrpRoomMaterials.Adapt(clear);
			Assert.That(Difference(Render(fogged), Render(clear)), Is.GreaterThan(1f));
		}

		[Test]
		public void AMaterialKeepsItsOwnMapsAndCulling()
		{
			var mask = Mask();
			var material = Lit(m => {
				m.SetTexture("_MaskMap", mask);
				m.SetFloat("_MetallicRemapMax", 0.5f);
				m.SetFloat("_AORemapMin", 0.2f);
			});
			var cull = material.GetFloat("_CullMode");

			HdrpRoomMaterials.Adapt(material);

			Assert.That(material.GetTexture("_MaskMap"), Is.SameAs(mask));
			Assert.That(material.GetFloat("_MetallicRemapMax"), Is.EqualTo(0.5f));
			Assert.That(material.GetFloat("_AORemapMin"), Is.EqualTo(0.2f));
			Assert.That(material.GetFloat("_CullMode"), Is.EqualTo(cull));
		}

		[Test]
		public void WhatTheSetsDontCoverStaysAsItIs()
		{
			var glass = Lit(m => {
				Transparent(m);
				m.EnableKeyword("_REFRACTION_PLANE");
			});
			glass.EnableKeyword("_REFRACTION_PLANE");
			Assert.That(HdrpRoomMaterials.Uncovered(glass), Is.EqualTo(new[] { "_REFRACTION_PLANE" }));
			Assert.That(HdrpRoomMaterials.Uncovered(Lit()), Is.Empty);
			var unlit = Made(new Material(Shader.Find("HDRP/Unlit")));
			foreach (var material in new[] { glass, unlit }) {
				var before = material.shaderKeywords;
				HdrpRoomMaterials.Adapt(material);
				Assert.That(material.shaderKeywords, Is.EquivalentTo(before));
			}
			Assert.DoesNotThrow(() => HdrpRoomMaterials.Adapt(null));
		}

		// only the player's project has the collection
		[Test]
		public void ThePlayersBuildHasTheSets()
		{
			var collection = AssetDatabase.LoadAssetAtPath<ShaderVariantCollection>(CollectionPath);
			if (!collection) {
				Assert.Ignore("This project has no variant collection.");
			}
			// the entries of HDRP/Lit's own passes, the forward one among them
			var text = System.IO.File.ReadAllText(CollectionPath);
			var guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(Shader.Find("HDRP/Lit")));
			var lit = text.Split("- first:").Single(s => s.Contains(guid));
			var lines = Regex.Matches(lit, @"- keywords:([^:]*?)\s+passType: (\d+)").Cast<Match>()
				.Where(m => int.Parse(m.Groups[2].Value) == (int)PassType.ScriptableRenderPipeline)
				.Select(m => Regex.Split(m.Groups[1].Value.Trim(), @"\s+").Where(k => k.StartsWith("_")).ToArray())
				.ToArray();
			foreach (var features in HdrpRoomMaterials.FeatureSets) {
				Assert.That(lines.Any(l => l.Length == features.Length && l.All(features.Contains)), Is.True, string.Join(" ", features));
			}
		}

		private Color32[] Render(Material material)
		{
			const int size = 128;
			const int layer = 31;
			var root = new GameObject("Look");
			var target = new RenderTexture(size, size, 24, RenderTextureFormat.ARGB32);
			var picture = new Texture2D(size, size, TextureFormat.RGBA32, false);
			try {
				var at = new Vector3(0f, 5000f, 0f);
				var camera = new GameObject("Camera").AddComponent<Camera>();
				camera.transform.SetParent(root.transform);
				camera.transform.position = at + new Vector3(0f, 0f, -2f);
				camera.fieldOfView = 40f;
				camera.cullingMask = 1 << layer;
				camera.targetTexture = target;
				var data = camera.gameObject.AddComponent<HDAdditionalCameraData>();
				data.clearColorMode = HDAdditionalCameraData.ClearColorMode.Color;
				data.backgroundColorHDR = Color.black;
				data.volumeLayerMask = 1 << layer;
				var volume = new GameObject("Volume") { layer = layer }.AddComponent<Volume>();
				volume.transform.SetParent(root.transform);
				volume.priority = 10000f;
				volume.sharedProfile = ScriptableObject.CreateInstance<VolumeProfile>();
				var exposure = volume.sharedProfile.Add<Exposure>(true);
				exposure.mode.Override(ExposureMode.Fixed);
				exposure.fixedExposure.Override(7f);
				var fog = volume.sharedProfile.Add<Fog>(true);
				fog.enabled.Override(true);
				fog.meanFreePath.Override(4f);
				fog.baseHeight.Override(10000f);
				fog.colorMode.Override(FogColorMode.ConstantColor);
				fog.color.Override(Color.green * 50f);
				var light = new GameObject("Light").AddComponent<Light>();
				light.transform.SetParent(root.transform);
				light.transform.rotation = Quaternion.Euler(30f, 35f, 0f);
				light.type = LightType.Directional;
				light.gameObject.AddComponent<HDAdditionalLightData>();
				light.intensity = 500f;
				if (material) {
					var ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
					ball.transform.SetParent(root.transform);
					ball.transform.position = at;
					ball.layer = layer;
					ball.GetComponent<Renderer>().sharedMaterial = material;
				}
				var request = new RenderPipeline.StandardRequest { destination = target };
				var async = ShaderUtil.allowAsyncCompilation;
				ShaderUtil.allowAsyncCompilation = false;
				try {
					for (var i = 0; i < 4; i++) {
						RenderPipeline.SubmitRenderRequest(camera, request);
					}
				} finally {
					ShaderUtil.allowAsyncCompilation = async;
				}
				Object.DestroyImmediate(volume.sharedProfile);
				var active = RenderTexture.active;
				RenderTexture.active = target;
				picture.ReadPixels(new Rect(0, 0, size, size), 0, 0);
				RenderTexture.active = active;
				return picture.GetPixels32();
			} finally {
				Object.DestroyImmediate(root);
				Object.DestroyImmediate(target);
				Object.DestroyImmediate(picture);
			}
		}

		private static float Difference(Color32[] a, Color32[] b)
			=> a.Zip(b, (x, y) => (Mathf.Abs(x.r - y.r) + Mathf.Abs(x.g - y.g) + Mathf.Abs(x.b - y.b)) / 3f).Average();
	}
}
