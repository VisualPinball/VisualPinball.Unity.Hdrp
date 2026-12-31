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
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using VisualPinball.Unity;
using VisualPinball.Unity.Editor;

namespace VisualPinball.Engine.Unity.Hdrp.Tests
{
	public sealed class TableRoomSceneTests
	{
		private string _folder;
		private string RoomScene => _folder + "/Den.unity";
		private string _package;
		private TableRoomComponent _tableRoom;

		[SetUp]
		public void SetUp()
		{
			_folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", "VpeTableRoomSceneTests"));
			_package = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".vpe");
		}

		[TearDown]
		public void TearDown()
		{
			EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
			AssetDatabase.DeleteAsset(_folder);
			File.Delete(_package);
		}

		[Test]
		public void ATableCarriesTheRoomOfAClosedScene()
		{
			MakeRoomScene(_ => new GameObject("Variant").AddComponent<RoomComponent>().gameObject.SetActive(false));
			MakeTable();
			_tableRoom.RoomFile = "no-such-room.vpr";
			var before = SceneManager.GetActiveScene();

			var first = Export();
			Assert.That(first.Title, Is.EqualTo("Den"), "the scene comes before the file");
			Assert.That(SceneManager.sceneCount, Is.EqualTo(1), "the room's scene is closed again");
			Assert.That(SceneManager.GetActiveScene(), Is.EqualTo(before));
			using (var storage = PackageApi.StorageManager.OpenStorage(_package)) {
				Assert.That(VpePackageManifestIo.TryRead(storage).Room, Is.EqualTo(VpePackageKinds.EmbeddedRoomDescriptor));
			}

			Assert.That(RoomComponent.IsValidId(first.RoomId), Is.True);
			Assert.That(Export().RoomId, Is.EqualTo(first.RoomId), "the id the room got is kept in its scene");
		}

		[Test]
		public void AnOpenRoomSceneIsExportedAsItIsAndStaysOpen()
		{
			MakeRoomScene();
			MakeTable();
			EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), _folder + "/Table.unity");
			var scene = EditorSceneManager.OpenScene(RoomScene, OpenSceneMode.Additive);
			scene.GetRootGameObjects().Single().GetComponent<RoomComponent>().Title = "Not saved yet";

			Assert.That(Export().Title, Is.EqualTo("Not saved yet"));
			Assert.That(scene.isLoaded, Is.True);
		}

		[Test]
		public void ARoomThatCantBeExportedStopsTheTable()
		{
			MakeRoomScene(room => UnityEngine.Object.DestroyImmediate(room.GetComponentInChildren<RoomTableSpotComponent>().gameObject));
			MakeTable();
			var saved = File.ReadAllText(RoomScene);
			Assert.That(Assert.Catch(() => Export()).GetBaseException().Message, Does.Contain("no table spot"));
			Assert.That(File.ReadAllText(RoomScene), Is.EqualTo(saved), "a failed export leaves the scene's file alone");
			Assert.That(SceneManager.sceneCount, Is.EqualTo(1), "the room's scene is closed also then");
			Assert.That(SceneManager.GetActiveScene(), Is.EqualTo(_tableRoom.gameObject.scene));

			MakeRoomScene(UnityEngine.Object.DestroyImmediate);
			MakeTable();
			Assert.That(Assert.Catch(() => Export()).GetBaseException().Message, Does.Contain("has no VR room"));

			_tableRoom.RoomScene = null;
			_tableRoom.RoomFile = "no-such-room.vpr";
			Assert.That(Assert.Catch(() => Export()).GetBaseException().Message, Does.Contain("no-such-room.vpr"));

			Assert.That(File.Exists(_package), Is.False);
			Assert.That(SceneManager.sceneCount, Is.EqualTo(1));
		}

		private void MakeRoomScene(Action<RoomComponent> change = null)
		{
			var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
			var room = new GameObject("Room").AddComponent<RoomComponent>();
			room.Title = "Den";
			var spot = new GameObject("Spot");
			spot.transform.SetParent(room.transform, false);
			spot.AddComponent<RoomTableSpotComponent>();
			GameObject.CreatePrimitive(PrimitiveType.Cube).transform.SetParent(room.transform, false);
			change?.Invoke(room);
			EditorSceneManager.SaveScene(scene, RoomScene);
		}

		private void MakeTable()
		{
			EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
			var table = new GameObject("Table");
			table.AddComponent<TableComponent>();
			_tableRoom = table.AddComponent<TableRoomComponent>();
			_tableRoom.RoomScene = AssetDatabase.LoadAssetAtPath<SceneAsset>(RoomScene);
		}

		private VpeRoomDescriptor Export()
		{
			new PackageWriter(_tableRoom.gameObject).WritePackageSync(_package);
			return RuntimeRoomReader.ReadDescriptor(_package);
		}
	}
}
