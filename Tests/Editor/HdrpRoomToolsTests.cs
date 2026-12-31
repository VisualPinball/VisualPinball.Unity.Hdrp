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

using System.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;
using VisualPinball.Unity;
using VisualPinball.Engine.Unity.Hdrp.Editor;

namespace VisualPinball.Engine.Unity.Hdrp.Tests
{
	public sealed class HdrpRoomToolsTests
	{
		private GameObject _root;
		private RoomComponent _room;
		private LightmapData[] _lightmaps;
		private Texture2D _lightmap;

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
		}

		private bool Finds(string part) => HdrpRoomTools.Validate(_room).Any(f => f.Message.Contains(part));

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
		}
	}
}
