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
using NLog;
using UnityEngine;
using Logger = NLog.Logger;

namespace VisualPinball.Engine.Unity.Hdrp
{
	/// <summary>
	/// Brings a room's HDRP/Lit materials down to four sets of shader features: opaque, alpha tested, and transparent
	/// with and without fog.
	/// </summary>
	///
	/// <remarks>
	/// A player build only has HDRP/Lit for the feature sets of the materials and the variant collection it was built
	/// with, each with every lighting variant (lightmaps, both eyes, MSAA's light lists). A room comes later, with any mix
	/// of maps. For a set the build lacks, Unity silently draws with another one, usually without the lightmaps. A set
	/// costs a clean build several minutes, so instead of one for every mix, a room's material gets every map: the ones it
	/// lacks are white or flat, with the plain values as their range. The sets are in the player's
	/// VpeResolverVariants.shadervariants.
	/// </remarks>
	internal static class HdrpRoomMaterials
	{
		internal const string ShaderName = "HDRP/Lit";

		private const string AlphaTest = "_ALPHATEST_ON";
		private const string Transparent = "_SURFACE_TYPE_TRANSPARENT";
		private const string DoubleSided = "_DOUBLESIDED_ON";
		private const string Emissive = "_EMISSIVE_COLOR_MAP";
		/// <summary>Dropped, although it shows on polished edges: the room tools tell the author.</summary>
		internal const string SpecularAntiAliasing = "_ENABLE_GEOMETRIC_SPECULAR_AA";
		private const string Fog = "_ENABLE_FOG_ON_TRANSPARENT";

		private static readonly string[] Common = {
			DoubleSided, "_MASKMAP", "_NORMALMAP", "_NORMALMAP_TANGENT_SPACE"
		};

		private static readonly string[] TransparentOnly = {
			Transparent, "_DISABLE_SSR_TRANSPARENT"
		};

		// what a material can do without: it looks nearly the same
		private static readonly HashSet<string> Dropped = new() {
			"_DISABLE_DECALS", "_DISABLE_SSR", "_DISABLE_SSR_TRANSPARENT", SpecularAntiAliasing,
			"_TRANSPARENT_WRITES_MOTION_VEC", "_BLENDMODE_PRE_MULTIPLY", "_BLENDMODE_PRESERVE_SPECULAR_LIGHTING"
		};

		private static readonly int Metallic = Shader.PropertyToID("_Metallic");
		private static readonly int Smoothness = Shader.PropertyToID("_Smoothness");
		private static readonly int MaskMap = Shader.PropertyToID("_MaskMap");
		private static readonly int NormalMap = Shader.PropertyToID("_NormalMap");
		private static readonly int EmissiveColorMap = Shader.PropertyToID("_EmissiveColorMap");
		private static readonly int DoubleSidedConstants = Shader.PropertyToID("_DoubleSidedConstants");

		private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

		private static Texture2D _flatNormalMap;

		// Unity's own flat normal map has 128/255 for a half, which tilts the surface a little. This one is exact.
		private static Texture2D FlatNormalMap
		{
			get {
				if (!_flatNormalMap) {
					_flatNormalMap = new Texture2D(1, 1, TextureFormat.RGBAHalf, false, true) {
						name = "Flat Normal Map",
						hideFlags = HideFlags.HideAndDontSave
					};
					_flatNormalMap.SetPixel(0, 0, new Color(0.5f, 0.5f, 1f, 1f));
					_flatNormalMap.Apply(false, true);
				}
				return _flatNormalMap;
			}
		}

		/// <summary>The feature sets a room's materials end up with, each sorted.</summary>
		internal static IEnumerable<string[]> FeatureSets
		{
			get {
				yield return Features(false, false, true);
				yield return Features(true, false, true);
				yield return Features(false, true, true);
				yield return Features(false, true, false);
			}
		}

		/// <summary>
		/// Changes a finished material, whose keywords HDRP has already derived. One that isn't HDRP/Lit, or that does
		/// something the sets don't cover (refraction, a clear coat, a detail map), stays as it is.
		/// </summary>
		internal static void Adapt(Material material)
		{
			if (!material || !material.shader || material.shader.name != ShaderName) {
				return;
			}
			var uncovered = Uncovered(material);
			if (uncovered.Length > 0) {
				Logger.Info("The room's material {Material} keeps its own shader features ({Features:l}): a player build may lack them.",
					material.name, string.Join(" ", uncovered));
				return;
			}
			var transparent = material.IsKeywordEnabled(Transparent);
			var emissive = !transparent || material.IsKeywordEnabled(Fog) || GetsFogAnyway(material);

			if (!material.GetTexture(MaskMap)) {
				SetRange(material, "_MetallicRemap", material.GetFloat(Metallic));
				SetRange(material, "_SmoothnessRemap", material.GetFloat(Smoothness));
				SetRange(material, "_AORemap", 1f);
				material.SetTexture(MaskMap, Texture2D.whiteTexture);
			}
			if (!material.GetTexture(NormalMap)) {
				material.SetTexture(NormalMap, FlatNormalMap);
			}
			if (emissive && !material.GetTexture(EmissiveColorMap)) {
				material.SetTexture(EmissiveColorMap, Texture2D.whiteTexture);
			}
			if (!material.IsKeywordEnabled(DoubleSided)) {
				// its back faces stay culled. This leaves the normal alone should one show
				material.SetVector(DoubleSidedConstants, new Vector4(1f, 1f, 1f, 0f));
			}
			material.shaderKeywords = Features(!transparent && material.IsKeywordEnabled(AlphaTest), transparent, emissive);
		}

		/// <summary>
		/// The shader features of a HDRP/Lit material that none of the sets has: a player build may draw it with others,
		/// and without its lightmap. Empty for another shader's.
		/// </summary>
		internal static string[] Uncovered(Material material)
		{
			if (!material || !material.shader || material.shader.name != ShaderName) {
				return System.Array.Empty<string>();
			}
			// alpha testing a transparent material as well is dropped, as the export does
			var features = Features(true, material.IsKeywordEnabled(Transparent), true);
			return material.enabledKeywords.Select(k => k.name)
				.Where(k => !Dropped.Contains(k) && !features.Contains(k))
				.ToArray();
		}

		/// <summary>
		/// Whether a HDRP/Lit material the sets cover gets the room's fog although it has it off: a transparent one with
		/// an emissive map, which the set without fog lacks.
		/// </summary>
		internal static bool GetsFogAnyway(Material material)
			=> material.IsKeywordEnabled(Transparent) && !material.IsKeywordEnabled(Fog) && material.GetTexture(EmissiveColorMap);

		private static void SetRange(Material material, string property, float value)
		{
			material.SetFloat(property + "Min", value);
			material.SetFloat(property + "Max", value);
		}

		private static string[] Features(bool alphaTest, bool transparent, bool emissive)
		{
			var features = new List<string>(Common);
			if (alphaTest) {
				features.Add(AlphaTest);
			}
			if (transparent) {
				features.AddRange(TransparentOnly);
				if (emissive) {
					features.Add(Fog);
				}
			}
			if (emissive) {
				features.Add(Emissive);
			}
			features.Sort(string.CompareOrdinal);
			return features.ToArray();
		}
	}
}
