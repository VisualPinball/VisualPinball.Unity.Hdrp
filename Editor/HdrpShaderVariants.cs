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
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace VisualPinball.Engine.Unity.Hdrp.Editor
{
	/// <summary>
	/// The shader variants of the unlit materials that <see cref="HdrpMaterialResolver"/> makes at runtime.
	/// </summary>
	///
	/// <remarks>
	/// A build only compiles the shader_feature variants that materials or variant collections in the build use, and
	/// the unlit template is only opaque. This collection lists the other surface types, and lives in Resources so
	/// every HDRP build includes it. HDRP/Lit's variants depend on the project's settings, so the player has its own
	/// collection for them.
	/// </remarks>
	public static class HdrpShaderVariants
	{
		public const string CollectionPath = "Packages/org.visualpinball.engine.unity.hdrp/Assets/Resources/VpeHdrpUnlitVariants.shadervariants";

		private const string UnlitShaderName = "HDRP/Unlit";
		private const string AlphaTest = "_ALPHATEST_ON";
		private const string Transparent = "_SURFACE_TYPE_TRANSPARENT";

		// What BuildUnlit can set. Two-sided isn't among them: HDRP/Unlit has no keyword for it, only a cull mode.
		private static readonly string[][] Surfaces = { Array.Empty<string>(), new[] { AlphaTest }, new[] { Transparent } };

		// The shadow caster and motion vector passes only know the alpha test.
		private static readonly string[][] CutoutSurfaces = { Array.Empty<string>(), new[] { AlphaTest } };

		private static readonly (PassType pass, string[][] surfaces)[] Passes = {
			(PassType.ScriptableRenderPipeline, Surfaces),
			(PassType.ShadowCaster, CutoutSurfaces),
			(PassType.MotionVectors, CutoutSurfaces),
		};

		/// <summary>
		/// Whether a variant of a shader has the features of a room's lightmapped material. Unlit ones have no lightmaps.
		/// </summary>
		/// <param name="shader">The variant's shader</param>
		/// <param name="isOn">Whether the variant has a keyword</param>
		public static bool IsRoomMaterial(Shader shader, Func<ShaderKeyword, bool> isOn)
		{
			if (shader.name != HdrpRoomMaterials.ShaderName) {
				return false;
			}
			// The features each set doesn't have. A set may have more than the variant: a pass only knows some of them.
			_roomOthers ??= HdrpRoomMaterials.FeatureSets
				.Select(set => shader.keywordSpace.keywords
					.Where(k => !k.isOverridable && !set.Contains(k.name)) // the pipeline's are overridable
					.Select(k => new ShaderKeyword(shader, k.name))
					.ToArray())
				.ToArray();
			foreach (var others in _roomOthers) {
				if (!Array.Exists(others, k => isOn(k))) {
					return true;
				}
			}
			return false;
		}

		private static ShaderKeyword[][] _roomOthers;

		private static IEnumerable<ShaderVariantCollection.ShaderVariant> Variants(Shader shader)
			=> Passes.SelectMany(p => p.surfaces.Select(s => new ShaderVariantCollection.ShaderVariant(shader, p.pass, s)));

		[MenuItem("VPE/Shaders/Generate HDRP Unlit Variants")]
		public static void Generate()
		{
			var shader = Shader.Find(UnlitShaderName);
			if (!shader) {
				Debug.LogError($"HdrpShaderVariants: {UnlitShaderName} is missing.");
				return;
			}
			var collection = new ShaderVariantCollection { name = System.IO.Path.GetFileNameWithoutExtension(CollectionPath) };
			foreach (var variant in Variants(shader)) {
				collection.Add(variant);
			}
			Debug.Log($"HdrpShaderVariants: writing {collection.variantCount} variants to {CollectionPath}.");

			var existing = AssetDatabase.LoadAssetAtPath<ShaderVariantCollection>(CollectionPath);
			if (existing) {
				EditorUtility.CopySerialized(collection, existing);
				EditorUtility.SetDirty(existing);
				Object.DestroyImmediate(collection);
			} else {
				AssetDatabase.CreateAsset(collection, CollectionPath);
			}
			AssetDatabase.SaveAssets();
		}

		/// <summary>
		/// The variants that the collection at <see cref="CollectionPath"/> doesn't have, or why it can't be checked.
		/// </summary>
		public static IEnumerable<string> Missing()
		{
			var shader = Shader.Find(UnlitShaderName);
			var collection = AssetDatabase.LoadAssetAtPath<ShaderVariantCollection>(CollectionPath);
			if (!shader || !collection) {
				return new[] { $"{(shader ? CollectionPath : UnlitShaderName)} itself" };
			}
			return Variants(shader)
				.Where(v => !collection.Contains(v))
				.Select(v => $"{v.passType} [{string.Join(" ", v.keywords)}]");
		}
	}

	/// <summary>
	/// Fails HDRP player builds whose unlit variant collection is missing or out of date: cutout and transparent unlit
	/// materials would lose their look in the build.
	/// </summary>
	public class HdrpShaderVariantsBuildGuard : IPreprocessBuildWithReport
	{
		public int callbackOrder => 0;

		public void OnPreprocessBuild(BuildReport report)
		{
			if (!UsesHdrp()) {
				return;
			}
			var missing = HdrpShaderVariants.Missing().ToList();
			if (missing.Count > 0) {
				throw new BuildFailedException(
					$"VPE: the unlit shader variant collection lacks {missing.Count} variant(s), e.g. {missing[0]}. " +
					"Run VPE > Shaders > Generate HDRP Unlit Variants and commit the result.");
			}
		}

		// the default pipeline, or the one a quality level overrides it with
		private static bool UsesHdrp()
			=> GraphicsSettings.defaultRenderPipeline is HDRenderPipelineAsset
				|| Enumerable.Range(0, QualitySettings.names.Length)
					.Any(i => QualitySettings.GetRenderPipelineAssetAt(i) is HDRenderPipelineAsset);
	}
}
