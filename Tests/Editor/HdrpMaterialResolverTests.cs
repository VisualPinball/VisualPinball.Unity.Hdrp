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
using NUnit.Framework;
using UnityEngine;
using VisualPinball.Unity;

namespace VisualPinball.Engine.Unity.Hdrp.Tests
{
	public sealed class HdrpMaterialResolverTests
	{
		private const string Keyword = "_ENABLE_GEOMETRIC_SPECULAR_AA";

		private readonly List<Object> _made = new();
		private bool _xrActive;

		[SetUp]
		public void SetUp() => _xrActive = VpeGraphics.XrActive;

		[TearDown]
		public void TearDown()
		{
			VpeGraphics.XrActive = _xrActive;
			_made.ForEach(Object.DestroyImmediate);
			_made.Clear();
		}

		private Material Resolve(bool headset, bool smoothed, float variance, float threshold, bool adapts = true)
		{
			VpeGraphics.XrActive = headset;
			var template = new Material(Shader.Find("HDRP/Lit"));
			_made.Add(template);
			var material = new HdrpMaterialResolver(template, template, adaptsToHeadset: adapts).CreateMaterial(new VpeMaterialProfile {
				Name = "Wire",
				Type = VpeMaterialTypes.Lit,
				Lit = new VpeLitProfile {
					Hdrp = new VpeHdrpLitHints {
						GeometricSpecularAa = smoothed,
						SpecularAaScreenSpaceVariance = variance,
						SpecularAaThreshold = threshold
					}
				}
			}, null, null);
			_made.Add(material);
			return material;
		}

		[TestCase(false, true, 0.1f, 0.2f, 0.1f, 0.2f, TestName = "Highlights_OnTheDesktop_AreSmoothedAsAuthored")]
		[TestCase(true, true, 0.1f, 0.2f, 0.25f, 0.42f, TestName = "Highlights_InAHeadset_AreSmoothedMore")]
		[TestCase(true, true, 0.5f, 0.8f, 0.5f, 0.8f, TestName = "Highlights_InAHeadset_AreNeverSmoothedLess")]
		[TestCase(true, false, 0.1f, 0.2f, 0.1f, 0.2f, TestName = "Highlights_InAHeadset_StayUnsmoothedWhenAuthoredSo")]
		public void SmoothsHighlights(bool headset, bool smoothed, float variance, float threshold, float expectedVariance, float expectedThreshold)
		{
			var material = Resolve(headset, smoothed, variance, threshold);

			Assert.That(material.IsKeywordEnabled(Keyword), Is.EqualTo(smoothed));
			Assert.That(material.GetFloat("_SpecularAAScreenSpaceVariance"), Is.EqualTo(expectedVariance).Within(1e-5f));
			Assert.That(material.GetFloat("_SpecularAAThreshold"), Is.EqualTo(expectedThreshold).Within(1e-5f));
		}

		[Test]
		public void MaterialsToBeSaved_InAHeadset_KeepTheAuthoredSmoothing()
		{
			var material = Resolve(true, true, 0.1f, 0.2f, adapts: false);

			Assert.That(material.GetFloat("_SpecularAAScreenSpaceVariance"), Is.EqualTo(0.1f).Within(1e-5f));
			Assert.That(material.GetFloat("_SpecularAAThreshold"), Is.EqualTo(0.2f).Within(1e-5f));
		}

		[TestCase(false, 0.043f, 0.1f, 0.043f, TestName = "MetalHighlights_OnTheDesktop_AreSmoothedAsAuthored")]
		[TestCase(true, 0.043f, 0.25f, 0.42f, TestName = "MetalHighlights_InAHeadset_AreSmoothedMore")]
		[TestCase(true, 0f, 0.1f, 0f, TestName = "MetalHighlights_InAHeadset_StayUnsmoothedWhenAuthoredSo")]
		public void SmoothsHighlightsOfTheMetalGraph(bool headset, float threshold, float expectedVariance, float expectedThreshold)
		{
			VpeGraphics.XrActive = headset;
			var shader = UnityEngine.Resources.Load<Shader>("Graphs/Metal");
			Assert.That(shader, Is.Not.Null);
			var template = new Material(shader);
			_made.Add(template);
			template.SetFloat("_VpeSpecularAAScreenSpaceVariance", 0.1f);
			template.SetFloat("_VpeSpecularAAThreshold", threshold);
			var resolver = new HdrpMaterialResolver(template, template,
				materialOverrides: new Dictionary<string, Material> { ["Metal"] = template }, adaptsToHeadset: true);

			var material = resolver.CreateMaterial(new VpeMaterialProfile {
				Name = "Wire",
				Type = VpeMaterialTypes.Metal,
				Metal = new VpeShaderGraphProfile { TemplateName = "Metal" }
			}, null, null);
			_made.Add(material);

			Assert.That(material.GetFloat("_VpeSpecularAAScreenSpaceVariance"), Is.EqualTo(expectedVariance).Within(1e-5f));
			Assert.That(material.GetFloat("_VpeSpecularAAThreshold"), Is.EqualTo(expectedThreshold).Within(1e-5f));
			Assert.That(template.GetFloat("_VpeSpecularAAThreshold"), Is.EqualTo(threshold).Within(1e-5f), "the shared template");
		}

		[Test]
		public void AnUnlitMaterialNamedLikeATemplateStaysUnlit()
		{
			var lit = new Material(Shader.Find("HDRP/Lit"));
			var unlit = new Material(Shader.Find("HDRP/Unlit"));
			_made.Add(lit);
			_made.Add(unlit);
			var resolver = new HdrpMaterialResolver(lit, lit,
				materialOverrides: new Dictionary<string, Material> { ["Metal"] = lit }, unlitTemplate: unlit);

			var material = resolver.CreateMaterial(new VpeMaterialProfile {
				Name = "Metal",
				Type = VpeMaterialTypes.Unlit,
				Unlit = new VpeUnlitProfile { BaseColor = new VpeColorAndTexture { Color = Color.green } }
			}, null, null);
			_made.Add(material);

			Assert.That(material.shader, Is.EqualTo(unlit.shader));
			Assert.That(material.GetColor("_UnlitColor"), Is.EqualTo(Color.green));
		}
	}
}
