using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class AnalyzerWindowTests : AvatarTests
    {
        private static Finding Unused(string name, string detail = "") => new Finding { Key = "unused|" + name, Detail = detail };

        // Parameter names can hold the "#" that ends a card's key.
        [Test]
        public void IgnoringACardLeavesItsSiblingsAlone()
        {
            var avatar = NewAvatar().Root;
            Finding first = Unused("Hat #1"), second = Unused("Hat #2");
            try
            {
                AnalyzerWindow.SetIgnored(avatar, first, true);
                AnalyzerWindow.SetIgnored(avatar, second, true);
                Assert.IsTrue(AnalyzerWindow.IsIgnored(AnalyzerWindow.Ignored(avatar), first));
                AnalyzerWindow.SetIgnored(avatar, second, false);
                Assert.IsTrue(AnalyzerWindow.IsIgnored(AnalyzerWindow.Ignored(avatar), first));
                Assert.IsFalse(AnalyzerWindow.IsIgnored(AnalyzerWindow.Ignored(avatar), second));
                // The same card with other contents replaces the old entry.
                AnalyzerWindow.SetIgnored(avatar, Unused("Hat #1", "changed"), true);
                Assert.IsFalse(AnalyzerWindow.IsIgnored(AnalyzerWindow.Ignored(avatar), first));
            }
            finally { foreach (var f in new[] { first, second }) AnalyzerWindow.SetIgnored(avatar, f, false); }
            CollectionAssert.IsEmpty(AnalyzerWindow.Ignored(avatar));
        }

        // Unity gives every object of a never-saved scene the same empty ID.
        [Test]
        public void TwoAvatarsOfAnUnsavedSceneHaveListsOfTheirOwn()
        {
            GameObject first = NewAvatar("First").Root, second = NewAvatar("Second").Root;
            var card = Unused("Hat");
            try
            {
                AnalyzerWindow.SetIgnored(first, card, true);
                Assert.IsTrue(AnalyzerWindow.IsIgnored(AnalyzerWindow.Ignored(first), card));
                Assert.IsFalse(AnalyzerWindow.IsIgnored(AnalyzerWindow.Ignored(second), card));
            }
            finally { AnalyzerWindow.SetIgnored(first, card, false); }
        }

        // An upload works on a copy, which has no list of its own.
        [Test]
        public void AnUploadsCopyIgnoresWhatItsAvatarDoes()
        {
            var avatar = NewAvatar().Root;
            var card = Unused("Hat");
            try
            {
                AnalyzerWindow.SetIgnored(avatar, card, true);
                var copy = Object.Instantiate(avatar);
                Assert.IsTrue(AnalyzerWindow.IsIgnored(AnalyzerWindow.IgnoredOnOriginal(copy), card));
                Object.Instantiate(avatar).name = avatar.name; // Two avatars of that name: either could be the one.
                Assert.IsFalse(AnalyzerWindow.IsIgnored(AnalyzerWindow.IgnoredOnOriginal(copy), card));
            }
            finally { AnalyzerWindow.SetIgnored(avatar, card, false); }
        }
    }
}
