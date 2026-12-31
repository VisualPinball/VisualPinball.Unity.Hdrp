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
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using VisualPinball.Engine.Unity.Hdrp.Editor;
using VisualPinball.Unity;

namespace VisualPinball.Engine.Unity.Hdrp.Tests
{
	public sealed class HdrpShaderVariantsTests
	{
		[Test]
		public void TheCollectionIsComplete()
		{
			Assert.That(HdrpShaderVariants.Missing(), Is.Empty);
		}

		[Test]
		public void TheCollectionHasEveryUnlitMaterialTheResolverMakes(
			[Values(VpeSurfaceTypes.Opaque, VpeSurfaceTypes.AlphaTest, VpeSurfaceTypes.Transparent)] string surface,
			[Values] bool doubleSided)
		{
			var collection = AssetDatabase.LoadAssetAtPath<ShaderVariantCollection>(HdrpShaderVariants.CollectionPath);
			var template = UnityEngine.Resources.Load<Material>(VpeMaterialResolverBootstrap.UnlitTemplatePath);
			var material = HdrpMaterialResolver.BuildUnlit(template, "Sign",
				new VpeUnlitProfile { SurfaceType = surface, DoubleSided = doubleSided }, null, null);
			try {
				var keywords = material.enabledKeywords.Select(k => k.name).ToArray();
				Assert.That(keywords.Length, Is.EqualTo(surface == VpeSurfaceTypes.Opaque ? 0 : 1), string.Join(" ", keywords));
				Assert.That(collection.Contains(new ShaderVariantCollection.ShaderVariant(
					material.shader, PassType.ScriptableRenderPipeline, keywords)), Is.True, string.Join(" ", keywords));
			} finally {
				Object.DestroyImmediate(material);
			}
		}
	}
}
