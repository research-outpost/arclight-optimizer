using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Only what neither the material's shader, nor VRChat's fallback, nor lilToon's own step in the upload reads may go.
    internal sealed class StaleMaterialTests : AvatarTests
    {
        // Whether or not the shader has the name.
        private static Material Save(Material material, string name, Texture texture)
        {
            using (var serialized = new SerializedObject(material))
            {
                var list = serialized.FindProperty("m_SavedProperties.m_TexEnvs");
                int at = Enumerable.Range(0, list.arraySize).Where(i => list.GetArrayElementAtIndex(i).FindPropertyRelative("first").stringValue == name).DefaultIfEmpty(-1).First();
                if (at < 0) list.arraySize = (at = list.arraySize) + 1;
                var entry = list.GetArrayElementAtIndex(at);
                entry.FindPropertyRelative("first").stringValue = name;
                entry.FindPropertyRelative("second.m_Texture").objectReferenceValue = texture;
                entry.FindPropertyRelative("second.m_Scale").vector2Value = Vector2.one;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            return material;
        }

        private static string[] Saved(Material material)
        {
            using (var serialized = new SerializedObject(material))
            {
                var list = serialized.FindProperty("m_SavedProperties.m_TexEnvs");
                return Enumerable.Range(0, list.arraySize).Select(i => list.GetArrayElementAtIndex(i).FindPropertyRelative("first").stringValue).ToArray();
            }
        }

        private static Shader Lil(string name)
        {
            var shader = Shader.Find(name);
            Assume.That((bool)shader, "Needs lilToon.");
            return shader;
        }

        [Test]
        public void TheRampOfVRChatsToonFallbackStays()
        {
            var material = Save(Save(new Material(Lil("lilToon")), "_Ramp", Texture2D.whiteTexture), "_BaseMap", Texture2D.whiteTexture);
            CollectionAssert.AreEquivalent(new[] { "_BaseMap" }, StaleTextureCleaner.StaleTextures(material));
        }

        [TestCase("", "_LEFT_OVER")]
        [TestCase("Unlit", "_ALPHABLEND_ON _ALPHATEST_ON _LEFT_OVER")]
        [TestCase("toonstandard", "")]
        public void KeywordsThatChooseTheFallbackStay(string tag, string cleared)
        {
            var material = new Material(Shader.Find("Unlit/Color"));
            material.SetOverrideTag("VRCFallback", tag);
            foreach (string keyword in new[] { "_ALPHATEST_ON", "_LEFT_OVER", "_ALPHABLEND_ON" }) material.EnableKeyword(keyword);
            Assert.AreEqual(cleared, string.Join(" ", StaleTextureCleaner.InvalidKeywords(material).OrderBy(k => k, System.StringComparer.Ordinal)));
        }

        [Test]
        public void OnlyTheKeywordsNothingReadsAreCleared()
        {
            var avatar = NewAvatar();
            var skin = avatar.Material("Skin", avatar.Picture("Skin"), shader: "Unlit/Texture");
            foreach (string keyword in new[] { "_LEFT_OVER", "_ALPHATEST_ON", "_OLDER" }) skin.EnableKeyword(keyword);
            avatar.Skinned("Body", avatar.Panel("Body", new Vector3(0, .8f, 0)), avatar.Hips, skin);
            using (var serialized = new SerializedObject(Same(avatar).Materials.Single()))
            {
                var left = serialized.FindProperty("m_InvalidKeywords");
                CollectionAssert.AreEqual(new[] { "_ALPHATEST_ON" }, Enumerable.Range(0, left.arraySize).Select(i => left.GetArrayElementAtIndex(i).stringValue));
            }
        }

        // lilToon turns on the keyword that samples these two after Arclight has run, when a clip changes the hue or the gradation.
        [TestCase("_MainTexHSVG", "_BaseMap")]
        [TestCase("_MainGradationStrength", "_BaseMap")]
        [TestCase("_Cutoff", "_BaseMap _MainColorAdjustMask _MainGradationTex")]
        public void AnAnimatedHueKeepsItsMaskOnLilToonMulti(string animated, string cleared)
        {
            var material = new Material(Lil("_lil/lilToonMulti"));
            foreach (string name in new[] { "_MainColorAdjustMask", "_MainGradationTex", "_BaseMap" }) Save(material, name, Texture2D.whiteTexture);
            Assert.AreEqual(cleared, string.Join(" ", StaleTextureCleaner.StaleTextures(material, name => name == animated).OrderBy(n => n)));
        }

        [Test]
        public void AVariantDoesNotGetItsParentsLeftoversBack()
        {
            var avatar = NewAvatar();
            Texture2D main = avatar.Picture("Main"), old = avatar.Picture("Old"), recoloured = avatar.Picture("Recoloured"), inherited = avatar.Picture("Inherited");
            var parent = Save(Save(avatar.Material("Original", main), "_OldTex", old), "_InheritedTex", inherited);
            var variant = Save(avatar.Asset(new Material(parent) { parent = parent, color = Color.cyan }, "Recolour"), "_OldTex", recoloured);
            avatar.Skinned("Body", avatar.Panel("Body", new Vector3(0, .8f, 0)), avatar.Hips, variant);
            Assert.IsTrue(variant.isVariant);
            var built = Same(avatar);
            // Without its parent the material holds everything it shows, what comes back from the parent too.
            var alone = new Material(built.Materials.Single()) { parent = null };
            foreach (string name in new[] { "_OldTex", "_InheritedTex" }) CollectionAssert.DoesNotContain(Saved(alone), name);
            Assert.IsFalse(built.Materials.Single().isVariant);
            var shipped = EditorUtility.CollectDependencies(new Object[] { built.Root }).OfType<Texture2D>().Select(t => t.name).ToArray();
            foreach (var texture in new[] { old, recoloured, inherited })
                Assert.IsFalse(shipped.Any(name => name.Contains(texture.name)), texture.name + " is still in the avatar: " + string.Join(", ", shipped));
        }

        // The emission is off. VRChat shows a see-through toon material with Unlit/Transparent, which has the main texture alone (its documentation; not seen in the client).
        [TestCase("lilToon", "", "", "_BaseMap")]
        [TestCase("Hidden/lilToonTransparentOutline", "", "", "_BaseMap _EmissionMap")]
        [TestCase("Hidden/lilToonTransparentOutline", "", "_ALPHATEST_ON", "_BaseMap")]
        [TestCase("Hidden/lilToonTransparentOutline", "Standard", "", "_BaseMap")]
        [TestCase("Hidden/lilToonTransparentOutline", "ToonCutout", "", "_BaseMap")]
        [TestCase("lilToon", "ToonTransparent", "", "_BaseMap _EmissionMap")]
        [TestCase("lilToon", "ToonFadeMatCap", "", "_BaseMap")]
        public void OnlyTheSlotsOfTheFallbackStay(string shader, string tag, string keyword, string cleared)
        {
            var material = new Material(Lil(shader));
            material.SetOverrideTag("VRCFallback", tag);
            if (keyword.Length > 0) material.EnableKeyword(keyword);
            foreach (string name in new[] { "_MainTex", "_Ramp", "_EmissionMap", "_BaseMap" }) Save(material, name, Texture2D.whiteTexture);
            Assert.AreEqual(cleared, string.Join(" ", StaleTextureCleaner.StaleTextures(material, _ => false).OrderBy(n => n, System.StringComparer.Ordinal)));
        }

        // Another optimizer gives the material a shader of another name, which chooses another fallback. A tag it keeps.
        [TestCase("", "_BaseMap")]
        [TestCase("ToonTransparent", "_BaseMap _EmissionMap")]
        public void AShaderThatIsRenamedLaterDoesNotChooseTheFallback(string tag, string cleared)
        {
            var material = new Material(Lil("Hidden/lilToonTransparentOutline"));
            material.SetOverrideTag("VRCFallback", tag);
            foreach (string name in new[] { "_EmissionMap", "_BaseMap" }) Save(material, name, Texture2D.whiteTexture);
            Assert.AreEqual(cleared, string.Join(" ", StaleTextureCleaner.StaleTextures(material, _ => false, renamed: true).OrderBy(n => n, System.StringComparer.Ordinal)));
        }
    }
}
