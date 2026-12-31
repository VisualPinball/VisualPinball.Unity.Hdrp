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
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;
using VisualPinball.Unity;
using VisualPinball.Unity.Editor;
using VisualPinball.Engine.Unity.Hdrp.Editor;

namespace VisualPinball.Engine.Unity.Hdrp.Tests
{
	public sealed class HdrpRoomToolsTests
	{
		private GameObject _root;
		private RoomComponent _room;
		private LightmapData[] _lightmaps;
		private Texture2D _lightmap;
		private readonly List<Material> _materials = new();

		[SetUp]
		public void SetUp()
		{
			_root = new GameObject("Room");
			_room = _root.AddComponent<RoomComponent>();
			_lightmaps = LightmapSettings.lightmaps;
			_lightmap = new Texture2D(4, 4, TextureFormat.RGBA32, false) { name = "Encoded" };
		}

		[TearDown]
		public void TearDown()
		{
			LightmapSettings.lightmaps = _lightmaps;
			Object.DestroyImmediate(_lightmap);
			Object.DestroyImmediate(_root);
			_materials.ForEach(Object.DestroyImmediate);
			_materials.Clear();
		}

		private bool Finds(string part) => HdrpRoomTools.Validate(_room).Any(f => f.Message.Contains(part));

		[Test]
		public void MaterialsThePlayerDrawsOtherwiseAreTold()
		{
			var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
			wall.transform.SetParent(_root.transform, false);
			var material = new Material(Shader.Find("HDRP/Lit")) { name = "Rail" };
			_materials.Add(material);
			wall.GetComponent<MeshRenderer>().sharedMaterial = material;
			Assert.That(Finds("'Rail'"), Is.False);

			material.EnableKeyword("_ENABLE_GEOMETRIC_SPECULAR_AA");
			Assert.That(Finds("'Rail' has Geometric Specular AA"), Is.True);

			material.EnableKeyword("_MATERIAL_FEATURE_CLEAR_COAT");
			Assert.That(Finds("_MATERIAL_FEATURE_CLEAR_COAT"), Is.True);
		}

		[Test]
		public void LostFogAndObjectSpaceNormalsAreTold()
		{
			var material = Wall("HDRP/Lit", "_EmissiveColorMap").sharedMaterial;
			HDMaterial.SetSurfaceType(material, true);
			material.SetFloat("_EnableFogOnTransparent", 1f);
			HDMaterial.ValidateMaterial(material);
			Assert.That(Finds("the room's fog"), Is.False);
			material.SetFloat("_EnableFogOnTransparent", 0f);
			HDMaterial.ValidateMaterial(material);
			Assert.That(Finds("the room's fog"), Is.True);
			HDMaterial.SetAlphaClipping(material, true);
			Assert.That(material.IsKeywordEnabled("_ALPHATEST_ON"), Is.True);
			Assert.That(Finds("the room's fog"), Is.True, "the export drops the clipping");
			HDMaterial.SetAlphaClipping(material, false);
			material.SetTexture("_EmissiveColorMap", null);
			HDMaterial.ValidateMaterial(material);
			Assert.That(Finds("the room's fog"), Is.False, "the set without fog covers it");

			material.SetTexture("_NormalMapOS", _lightmap);
			Assert.That(Finds("object space"), Is.False, "not in use");
			material.SetFloat("_NormalMapSpace", 1f);
			Assert.That(Finds("object space"), Is.True);
		}

		[TestCase("HDRP/Lit", "_BaseColorMap")]
		[TestCase("HDRP/Unlit", "_UnlitColorMap")]
		public void LostAlphaClippingIsTold(string shader, string property)
		{
			const string clipping = "transparent with alpha clipping";
			var material = Wall(shader, property).sharedMaterial;
			material.SetFloat("_AlphaCutoffEnable", 1f);
			Assert.That(Finds(clipping), Is.False, "an opaque one keeps it");

			material.SetFloat("_SurfaceType", 1f);
			Assert.That(Finds(clipping), Is.True);

			material.SetFloat("_AlphaCutoffEnable", 0f);
			Assert.That(Finds(clipping), Is.False);
		}

		[Test]
		public void OnlyTheLightmapsOfExportedRenderersCount()
		{
			LightmapSettings.lightmaps = new[] { new LightmapData { lightmapColor = _lightmap } };
			var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
			wall.transform.SetParent(_root.transform, false);
			var renderer = wall.GetComponent<MeshRenderer>();
			Assert.That(Finds("'Encoded'"), Is.False, "the scene's, but nothing in the room uses it");

			renderer.lightmapIndex = 0;
			Assert.That(Finds("'Encoded'"), Is.True);

			renderer.enabled = false;
			Assert.That(Finds("'Encoded'"), Is.False, "a disabled renderer isn't exported");
		}

		[Test]
		public void ProbesTheExportOnlyApproximatesAreReported()
		{
			var probe = new GameObject("Probe").AddComponent<ReflectionProbe>();
			probe.transform.SetParent(_root.transform, false);
			var hdrp = probe.gameObject.AddComponent<HDAdditionalReflectionData>();
			var influence = hdrp.influenceVolume;
			influence.shape = InfluenceShape.Box;
			influence.boxSize = Vector3.one * 4f;
			influence.boxBlendDistancePositive = influence.boxBlendDistanceNegative = Vector3.one * 0.5f;
			Assert.That(Finds("spherical influence"), Is.False);
			Assert.That(Finds("depending on the side"), Is.False);

			influence.boxBlendDistanceNegative = new Vector3(0.5f, 0.1f, 0.5f);
			Assert.That(Finds("depending on the side"), Is.True);

			influence.shape = InfluenceShape.Sphere;
			Assert.That(Finds("spherical influence"), Is.True);

			probe.enabled = false;
			Assert.That(Finds("spherical influence"), Is.False, "one that's switched off isn't exported");
		}

		[Test]
		public void ASpotFarFromTheCentreOfItsProbeStillHasASky()
		{
			const string noSky = "no baked reflection probe covers the primary spot";
			_room.gameObject.AddComponent<RoomEnvironmentComponent>().Sky = RoomSkyMode.SpotCapture;
			var spot = new GameObject("Spot");
			spot.transform.SetParent(_root.transform, false);
			spot.AddComponent<RoomTableSpotComponent>();
			var baked = new Cubemap(4, TextureFormat.RGBAHalf, false);
			try {
				var go = new GameObject("Corridor");
				go.transform.SetParent(_root.transform, false);
				go.transform.SetPositionAndRotation(new Vector3(0f, 1.35f, 0f), Quaternion.Euler(0f, 90f, 0f));
				go.AddComponent<ReflectionProbe>();
				if (!go.TryGetComponent<HDAdditionalReflectionData>(out var probe)) {
					probe = go.AddComponent<HDAdditionalReflectionData>();
				}
				probe.mode = ProbeSettings.Mode.Baked;
				probe.influenceVolume.shape = InfluenceShape.Box;
				probe.influenceVolume.boxSize = new Vector3(3f, 2.8f, 15f);
				probe.bakedTexture = baked;

				// along the turned box, near its end
				spot.transform.position = new Vector3(6f, 0f, 0f);
				Assert.That(Finds(noSky), Is.False);
				probe.mode = ProbeSettings.Mode.Realtime;
				Assert.That(Finds(noSky), Is.True, "the bake of a probe that is realtime now is outdated");
				Assert.That(Finds("'Corridor' isn't baked"), Is.True);
				probe.mode = ProbeSettings.Mode.Baked;

				// as far from the centre, but beside the box
				spot.transform.position = new Vector3(0f, 0f, 6f);
				Assert.That(Finds(noSky), Is.True);
			} finally {
				Object.DestroyImmediate(baked);
			}
		}

		[Test]
		public void ATextureKeepsTheColourSpaceOfEachUse()
		{
			var unlit = Wall("HDRP/Unlit", "_UnlitColorMap");
			var lit = Wall("HDRP/Lit", "_MaskMap");
			foreach (var renderers in new[] { new[] { unlit, lit }, new[] { lit, unlit } }) {
				var payload = Capture(renderers);
				string SpaceOf(VpeTextureRef texture) => payload.Textures.Single(t => t.Id == texture.TextureId).ColorSpace;
				Assert.That(SpaceOf(payload.Profiles.Single(p => p.Unlit != null).Unlit.BaseColor.Texture), Is.EqualTo(VpeColorSpaces.SRgb));
				Assert.That(SpaceOf(payload.Profiles.Single(p => p.Lit != null).Lit.MaskMap), Is.EqualTo(VpeColorSpaces.Linear));
				Assert.That(payload.Textures.Length, Is.EqualTo(2));
			}
		}

		[Test]
		public void AnInsertsBakeKeepsItsOwnColourSpace()
		{
			var renderer = Wall("HDRP/Unlit", "_UnlitColorMap");
			var bake = ScriptableObject.CreateInstance<InsertBakeData>();
			try {
				bake.NormalMap = _lightmap;
				renderer.gameObject.AddComponent<InsertComponent>().SetBake(bake);
				var capture = VpeMaterialTranslator.Capture(_root.transform, new[] { renderer }, t => t.name);
				var textures = capture.Payload.Textures;
				var baked = textures.Single(t => t.Id == capture.TextureIdsByTexture[_lightmap]);
				Assert.That(baked.ColorSpace, Is.EqualTo(VpeColorSpaces.Linear));
				Assert.That(baked.EditorOnly, Is.True);
				var shown = textures.Single(t => t.Id == capture.Payload.Profiles.Single().Unlit.BaseColor.Texture.TextureId);
				Assert.That(shown.ColorSpace, Is.EqualTo(VpeColorSpaces.SRgb));
				Assert.That(shown.EditorOnly, Is.False);

				renderer.sharedMaterial = Wall("HDRP/Lit", "_NormalMap").sharedMaterial;
				capture = VpeMaterialTranslator.Capture(_root.transform, new[] { renderer }, t => t.name);
				var worn = capture.Payload.Profiles.Single(p => p.Lit != null).Lit.NormalMap.TextureId;
				Assert.That(capture.TextureIdsByTexture[_lightmap], Is.EqualTo(worn), "one is enough when both read it alike");
				Assert.That(capture.Payload.Textures.Single(t => t.Id == worn).EditorOnly, Is.False);
			} finally {
				Object.DestroyImmediate(bake);
			}
		}

		[Test]
		public void AnUnlitMaterialLeavesOutWhatItsLastShaderHad()
		{
			var wall = Wall("HDRP/Lit", "_BaseColorMap");
			wall.sharedMaterial.shader = Shader.Find("HDRP/Unlit");
			Assert.That(Capture(wall).Profiles.Single().Unlit.BaseColor.Texture, Is.Null);
		}

		private static VpeMaterialsPayload Capture(params Renderer[] renderers)
			=> VpeMaterialTranslator.Capture(renderers[0].transform.root, renderers, t => t.name).Payload;

		private Renderer Wall(string shader, string property)
		{
			var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
			wall.transform.SetParent(_root.transform, false);
			wall.name = shader;
			var material = new Material(Shader.Find(shader)) { name = shader };
			material.SetTexture(property, _lightmap);
			_materials.Add(material);
			var renderer = wall.GetComponent<Renderer>();
			renderer.sharedMaterial = material;
			return renderer;
		}
	}
}
