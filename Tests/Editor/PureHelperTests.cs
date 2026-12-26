using System;
using System.Collections.Generic;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // No engine calls: these run in the fast tier and in EditMode.
    [Category("Fast")]
    public sealed class PureHelperTests
    {
        [Test]
        public void MaterialPropertyNameStripsOnlyChannelSuffixes()
        {
            Assert.AreEqual("_MainTex_ST", AnimationSnapshot.MaterialPropertyName("material._MainTex_ST.x"));
            Assert.AreEqual("_Color", AnimationSnapshot.MaterialPropertyName("material._Color.r"));
            Assert.AreEqual("_Cutoff", AnimationSnapshot.MaterialPropertyName("material._Cutoff"));
            Assert.AreEqual("_EmissionMap", AnimationSnapshot.MaterialPropertyName("material._EmissionMap"));
            // A trailing ".xy" is not a single channel, and a property may end in a channel letter without a dot.
            Assert.AreEqual("_Color.xy", AnimationSnapshot.MaterialPropertyName("material._Color.xy"));
            Assert.AreEqual("_UseAlpha", AnimationSnapshot.MaterialPropertyName("material._UseAlpha"));
        }

        [Test]
        public void DxbcInputsAssumesReadableWhenNothingIsFound()
        {
            Assert.IsTrue(DxbcInputs.Has(null, "SV_VertexID"));
            Assert.IsTrue(DxbcInputs.Has(Array.Empty<byte>(), "SV_VertexID"));
            Assert.IsTrue(DxbcInputs.Has(new byte[] { 1, 2, 3 }, "SV_VertexID"));
        }

        // The smallest container: one chunk, an ISGN with one element named POSITION.
        [Test]
        public void DxbcInputsReadsTheInputSignature()
        {
            var bytes = new byte[85];
            void Text(int at, string text) => System.Text.Encoding.ASCII.GetBytes(text).CopyTo(bytes, at);
            Text(0, "DXBC"); bytes[28] = 1; bytes[32] = 36; // Chunk count, offset of the first chunk.
            Text(36, "ISGN"); bytes[44] = 1; bytes[52] = 32; // Element count, offset of the name from the chunk's data (44).
            Text(76, "POSITION");
            Assert.IsTrue(DxbcInputs.Has(bytes, "position"));
            Assert.IsFalse(DxbcInputs.Has(bytes, "SV_VertexID"));
        }

        // The bit depth at its place in a PSD's header.
        [TestCase(8, false)]
        [TestCase(16, true)]
        [TestCase(32, true)]
        public void APsdSaysHowDeepItIs(int bits, bool deep)
        {
            var file = new byte[26];
            file[23] = (byte)bits;
            Assert.AreEqual(deep, SourceImages.Deep("Skin.PSD", file));
            Assert.IsFalse(SourceImages.Deep("Skin.tga", file), "Only PSD and TIFF are read this way.");
        }

        // One tag, BitsPerSample, in a directory after other bytes. Up to two values stand in the tag itself, more stand elsewhere.
        [TestCase(true, 1, 8)]
        [TestCase(true, 1, 16)]
        [TestCase(true, 3, 8)]
        [TestCase(true, 3, 16)]
        [TestCase(false, 1, 8)]
        [TestCase(false, 1, 16)]
        [TestCase(false, 4, 8)]
        [TestCase(false, 4, 16)]
        public void ATiffSaysHowDeepItIs(bool little, int samples, int bits)
        {
            var file = new byte[64];
            void Write(int at, int size, int value) { for (int i = 0; i < size; i++) file[at + i] = (byte)(value >> 8 * (little ? i : size - 1 - i)); }
            file[0] = file[1] = (byte)(little ? 'I' : 'M');
            Write(2, 2, 42); Write(4, 4, 20);
            Write(20, 2, 1); Write(22, 2, 258); Write(24, 2, 3); Write(26, 4, samples);
            if (samples <= 2) Write(30, 2, bits); else { Write(30, 4, 40); for (int i = 0; i < samples; i++) Write(40 + 2 * i, 2, bits); }
            Assert.AreEqual(bits > 8, SourceImages.Deep("Skin.tif", file));
        }

        // Its header has another layout: nothing at the usual place is a directory.
        [TestCase(true)]
        [TestCase(false)]
        public void ABigTiffCountsAsDeep(bool little)
        {
            var file = new byte[64];
            file[0] = file[1] = (byte)(little ? 'I' : 'M');
            file[little ? 2 : 3] = 43; file[little ? 4 : 5] = 8; file[little ? 8 : 15] = 16;
            Assert.IsTrue(SourceImages.Deep("Skin.tiff", file));
        }

        [TestCase("Body Sheet.png", "Body_Sheet_png")]
        [TestCase("a/b\\c:d", "a_b_c_d")]
        [TestCase("keep-name_1", "keep-name_1")]
        public void SafeNameReplacesUnsafeCharacters(string input, string expected) =>
            Assert.AreEqual(expected, GeneratedFiles.SafeName(input));

        [Test]
        public void SafeNameTruncatesToThirtySixCharacters() =>
            Assert.AreEqual(36, GeneratedFiles.SafeName(new string('x', 60)).Length);

        [Test]
        public void OutputPathCarriesTwelveDigitSignatureAndTail()
        {
            string path = GeneratedFiles.OutputPath("Assets/Cache", "Sheet", "0123456789abcdef", ".png");
            StringAssert.Contains("_0123456789ab.png", path);
            StringAssert.StartsWith("Assets/Cache/Sheet_", path);
        }

        [Test]
        public void CurveFactsFlatAcceptsZeroAndSteppedOnly()
        {
            Assert.IsTrue(CurveFacts.Flat(0f));
            Assert.IsTrue(CurveFacts.Flat(float.PositiveInfinity));
            Assert.IsFalse(CurveFacts.Flat(0.5f));
            Assert.IsFalse(CurveFacts.Flat(float.NaN));
        }

        [Test]
        public void HoldsOneValueNeedsFlatTangentsAndEqualValues()
        {
            Assert.IsFalse(CurveFacts.HoldsOneValue(null));
            Assert.IsFalse(CurveFacts.HoldsOneValue(Array.Empty<Keyframe>()));
            Assert.IsTrue(CurveFacts.HoldsOneValue(new[] { new Keyframe(0f, 1f, 0f, 0f) }));
            Assert.IsTrue(CurveFacts.HoldsOneValue(new[]
            {
                new Keyframe(0f, 2f, float.PositiveInfinity, float.PositiveInfinity),
                new Keyframe(1f, 2f, 0f, 0f),
            }));
            Assert.IsFalse(CurveFacts.HoldsOneValue(new[]
            {
                new Keyframe(0f, 1f, 0f, 0f),
                new Keyframe(1f, 1f, 1f, 0f), // finite in-tangent bulges between keys
            }));
            Assert.IsFalse(CurveFacts.HoldsOneValue(new[]
            {
                new Keyframe(0f, 1f, 0f, 0f),
                new Keyframe(1f, 2f, 0f, 0f),
            }));
        }

        [Test]
        public void AnalyzerPluralisationAndShortening()
        {
            Assert.AreEqual("1 layer", AvatarAnalyzer.N(1, "layer"));
            Assert.AreEqual("3 layers", AvatarAnalyzer.N(3, "layer"));
            Assert.AreEqual("2 classes", AvatarAnalyzer.N(2, "class"));
            Assert.AreEqual("1 layer never does", AvatarAnalyzer.N(1, "layer", "never does", "never do"));
            Assert.AreEqual("2 layers never do", AvatarAnalyzer.N(2, "layer", "never does", "never do"));
            Assert.AreEqual("a/b/c", AvatarAnalyzer.Short("a/b/c"));
            Assert.AreEqual("…/c/d/e", AvatarAnalyzer.Short("a/b/c/d/e"));
        }

        [Test]
        public void AnalyzerJoinQuotesAndCountsTheRest()
        {
            Assert.AreEqual("\"a\", \"b\"", AvatarAnalyzer.Join(new List<string> { "a", "b" }, 2));
            Assert.AreEqual("\"a\" and 2 more", AvatarAnalyzer.Join(new List<string> { "a", "b", "c" }, 1));
        }
    }
}
