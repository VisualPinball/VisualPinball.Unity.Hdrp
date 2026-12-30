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

// ReSharper disable CheckNamespace

using GLTFast;
using GLTFast.Materials;
using GLTFast.Schema;
using UnityEngine;
using VisualPinball.Unity;
using Material = UnityEngine.Material;

namespace VisualPinball.Engine.Unity.Hdrp
{
	public sealed class HdrpGltfMaterialGenerator : HighDefinitionRPMaterialGenerator
	{
		private static readonly int UnlitColorMap = Shader.PropertyToID("_UnlitColorMap");

		private static Shader _hdrpLit;

		private static Shader HdrpLit
		{
			get
			{
				if (!_hdrpLit) {
					_hdrpLit = Shader.Find("HDRP/Lit");
				}
				if (!_hdrpLit) {
					// Shader.Find can return null on very early calls (gltFast init, before HDRP/Lit
					// is registered). Fall back to the shipped opaque template's shader — also
					// HDRP/Lit and guaranteed in the build — so we never drop through to gltFast's
					// (stripped) shadergraph and log a spurious "shader missing" warning.
					var template = UnityEngine.Resources.Load<Material>("Materials/VpeLitOpaqueTemplate");
					if (template) {
						_hdrpLit = template.shader;
					}
				}
				return _hdrpLit;
			}
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
		private static void Register()
		{
			RuntimeGltfMaterialGenerator.Factory = () => new HdrpGltfMaterialGenerator();
		}

		// gltFast's own glTF HDRP shadergraphs (glTF-pbrMetallicRoughness[StackLit]) ship broken
		// ray-tracing passes that fail to compile in player builds, so we keep them out of the build.
		// Every imported glTF material is replaced at runtime by HdrpMaterialResolver (matched by
		// name), so what gltFast builds here is a transient placeholder that only needs to be a
		// valid, correctly-named HDRP material. Use stock HDRP/Lit; no gltFast shadergraph required.
		protected override Shader GetMetallicShader(MetallicShaderFeatures features)
		{
			return HdrpLit ? HdrpLit : base.GetMetallicShader(features);
		}

		// gltFast's unlit shader graph isn't in player builds either, and there's no hook to replace it: without
		// this, one unlit material can fail the whole import. The resolver takes the colour map from here, and a
		// material it has no profile for stays as it is made here.
		public override Material GenerateMaterial(MaterialBase gltfMaterial, IGltfReadable gltf, bool pointsSupport = false)
		{
			if (gltfMaterial.Extensions?.KHR_materials_unlit == null) {
				return base.GenerateMaterial(gltfMaterial, gltf, pointsSupport);
			}
			var pbr = gltfMaterial.PbrMetallicRoughness;
			var unlit = new VpeUnlitProfile {
				SurfaceType = gltfMaterial.GetAlphaMode() switch {
					MaterialBase.AlphaMode.Blend => VpeSurfaceTypes.Transparent,
					MaterialBase.AlphaMode.Mask => VpeSurfaceTypes.AlphaTest,
					_ => VpeSurfaceTypes.Opaque,
				},
				AlphaCutoff = gltfMaterial.alphaCutoff,
				DoubleSided = gltfMaterial.doubleSided,
			};
			if (pbr != null) {
				unlit.BaseColor.Color = pbr.BaseColor.gamma;
			}
			var template = UnityEngine.Resources.Load<Material>(VpeMaterialResolverBootstrap.UnlitTemplatePath);
			var material = template ? HdrpMaterialResolver.BuildUnlit(template, gltfMaterial.name, unlit, null, null) : null;
			if (!material) {
				return base.GenerateMaterial(gltfMaterial, gltf, pointsSupport);
			}
			if (pbr != null) {
				// its tiling and offset go onto the map; the stock shader has no rotation or UV channel
				TrySetTexture(pbr.BaseColorTexture, material, gltf, UnlitColorMap, MaterialProperty.BaseColorTextureScaleTransform,
					MaterialProperty.BaseColorTextureRotation, MaterialProperty.BaseColorTextureTexCoord);
			}
			return material;
		}

		protected override Material GenerateDefaultMaterial(bool pointsSupport = false)
		{
			return HdrpLit
				? new Material(HdrpLit) { name = DefaultMaterialName }
				: base.GenerateDefaultMaterial(pointsSupport);
		}
	}
}
