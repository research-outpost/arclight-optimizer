using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class AnalyzerFixTests : AvatarTests
    {
        [SetUp]
        public void KeepBackupsInTheFixture() => Fixes.Folder = Folder + "/Analyzer";

        [TearDown]
        public void ResetFolder() => Fixes.Folder = "Assets/Arclight/Analyzer";

        private static Finding Card(TestAvatar avatar, string key) => AvatarAnalyzer.Group(AvatarAnalyzer.Check(avatar.Root)).SingleOrDefault(f => f.Key.StartsWith(key, System.StringComparison.Ordinal));

        private static List<GameObject> Offered(Finding card) => card?.Data is Fixes.StartStates start ? start.Objects.Select(o => o.Object).ToList() : new List<GameObject>();

        // The avatar starts without its tail, which the scene shows. The state that shows it has no curve: Write Defaults brings back what the scene
        // says, so hiding the tail there would hide it for good.
        [TestCase(true)]
        [TestCase(false)] // A blend tree that can weigh its clip 0.
        public void MatchTheGameLeavesAToggleThatNeedsTheScene(bool empty)
        {
            var avatar = NewAvatar();
            GameObject tail = avatar.Bone("Tail", avatar.Root.transform, Vector3.zero).gameObject, hat = avatar.Bone("Hat", avatar.Root.transform, Vector3.zero).gameObject;
            AnimationClip Set(GameObject o, float on) => avatar.Clip(o.name + on, (o.transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(on)));
            Motion shown = null;
            if (!empty)
            {
                var tree = new BlendTree { name = "Tail", blendType = BlendTreeType.Direct };
                AssetDatabase.AddObjectToAsset(tree, avatar.Fx);
                tree.children = new[] { new ChildMotion { motion = Set(tail, 1), directBlendParameter = "Weight", timeScale = 1 } };
                shown = tree;
            }
            var layer = avatar.Toggle("NoTail", null, Set(tail, 0), start: true, writeDefaults: true);
            layer.stateMachine.states.Single(s => s.state.name == "Off").state.motion = shown;
            avatar.Toggle("NoHat", Set(hat, 1), Set(hat, 0), start: true, writeDefaults: true);

            var card = Card(avatar, "start|");

            StringAssert.Contains("Tail: off in game", card.Detail);
            CollectionAssert.AreEqual(new[] { hat }, Offered(card));
            StringAssert.Contains("Leave \"Tail\" as it is in the scene", card.Fix);
        }

        // The first layer hides the tail; the second plays over it. A clip that blinks leaves open how the tail starts.
        [TestCase(true)]
        [TestCase(false)]
        public void AToggleThatBlinksHasNoStart(bool blinks)
        {
            var avatar = NewAvatar();
            var tail = avatar.Bone("Tail", avatar.Root.transform, Vector3.zero);
            avatar.Layer("Hide").stateMachine.AddState("Hide").motion = avatar.Clip("Hide", (tail, typeof(GameObject), "m_IsActive", TestAvatar.Still(0)));
            avatar.Layer("Blink").stateMachine.AddState("Blink").motion = avatar.Clip("Blink", (tail, typeof(GameObject), "m_IsActive", blinks ? AnimationCurve.Linear(0, 0, 1, 1) : TestAvatar.Still(0)));
            Assert.AreEqual(blinks, Card(avatar, "start|") == null);
        }

        // Another avatar plays the same clip but is not in an open scene.
        [TestCase(true)]
        [TestCase(false)]
        public void AFixThatChangesAnotherAvatarsFileNamesThatAvatar(bool prefab)
        {
            var other = NewAvatar("Other");
            var top = other.Bone("Top", other.Root.transform, Vector3.zero);
            var clip = other.Clip("Top", (top, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)), (other.Hips, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)));
            other.Layer("Top").stateMachine.AddState("Top").motion = clip;
            Object.DestroyImmediate(top.gameObject);
            var mine = Object.Instantiate(other.Root);
            mine.name = "Mine";
            var own = PrefabUtility.SaveAsPrefabAssetAndConnect(mine, Folder + "/Mine.prefab", InteractionMode.AutomatedAction);
            var finding = Card(other, "path|FX");
            Assert.IsInstanceOf<Fixes.Curves>(finding.Data);

            AssetDatabase.SaveAssets(); // What a file on disk uses is read from the files.
            if (prefab) PrefabUtility.SaveAsPrefabAsset(other.Root, Folder + "/Other.prefab");
            else
            {
                Object.DestroyImmediate(mine);
                EditorSceneManager.SaveScene(other.Root.scene, Folder + "/Elsewhere.unity");
            }
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            CollectionAssert.AreEqual(new[] { prefab ? "Other" : "Elsewhere.unity" }, Fixes.SharedWith(finding, own));
            CollectionAssert.IsEmpty(Fixes.SharedWith(finding, prefab ? AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "/Other.prefab") : own).Except(new[] { "Mine", "Elsewhere.unity" }));
        }

        // A scene with only this avatar's own prefab is not another avatar.
        [Test]
        public void ASceneWithTheSameAvatarIsNotAnotherOne()
        {
            var avatar = NewAvatar();
            avatar.Layer("Gone").stateMachine.AddState("Gone").motion = avatar.Clip("Gone", (avatar.Hips, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)));
            var own = PrefabUtility.SaveAsPrefabAssetAndConnect(avatar.Root, Folder + "/Mine.prefab", InteractionMode.AutomatedAction);
            AssetDatabase.SaveAssets();
            EditorSceneManager.SaveScene(avatar.Root.scene, Folder + "/Mine.unity");
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var finding = new Finding { Target = avatar.Fx, Data = new Fixes.Parameters() };
            CollectionAssert.IsEmpty(Fixes.SharedWith(finding, own));
        }

        // Templates send the jaw as bits, the eyes plain: without sync, others would never see the eyes move.
        [Test]
        public void OnlyTrackingValuesThatHaveBitsAreAddedWithoutSync()
        {
            var avatar = NewAvatar();
            foreach (string name in new[] { "FT/v2/JawOpen", "FT/v2/JawOpen1", "FT/v2/EyeLeftX" }) avatar.Parameter(name, AnimatorControllerParameterType.Float, expression: false);

            var card = Card(avatar, "ft|");

            CollectionAssert.AreEqual(new[] { "FT/v2/JawOpen" }, ((Fixes.ExpressionAdds)card.Data).Names.Select(n => n.Name).ToList());
            StringAssert.Contains("\"FT/v2/EyeLeftX\", \"FT/v2/JawOpen1\" to Expression Parameters by hand with Synced on (as Bool where the name ends in a number or Negative)", card.Fix);
            StringAssert.Contains("cost 9 synced bits", card.Fix);
        }

        // Unity makes a new entry as a copy of the last one, which here has a size and sign of its own.
        [Test]
        public void AnAddedParameterHasTheUsualSizeAndSign()
        {
            var avatar = NewAvatar();
            avatar.Parameter("Mood", AnimatorControllerParameterType.Int);
            foreach (string name in new[] { "FT/v2/JawOpen", "FT/v2/JawOpen1" }) avatar.Parameter(name, AnimatorControllerParameterType.Float, expression: false);
            using (var serialized = new SerializedObject(avatar.Descriptor.expressionParameters))
            {
                var list = serialized.FindProperty("parameters");
                var last = list.GetArrayElementAtIndex(list.arraySize - 1);
                Assume.That(last.FindPropertyRelative("bitWidth") != null, "Needs an SDK in which a parameter has a size.");
                last.FindPropertyRelative("bitWidth").intValue = 3;
                last.FindPropertyRelative("flippedRepresentation").boolValue = true;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }

            Assert.IsNotNull(Fixes.Apply(Card(avatar, "ft|"), "avatar"));

            using (var serialized = new SerializedObject(avatar.Descriptor.expressionParameters))
            {
                var list = serialized.FindProperty("parameters");
                var added = list.GetArrayElementAtIndex(list.arraySize - 1);
                Assert.AreEqual(("FT/v2/JawOpen", 8, false), (added.FindPropertyRelative("name").stringValue, added.FindPropertyRelative("bitWidth").intValue, added.FindPropertyRelative("flippedRepresentation").boolValue));
            }
        }

        // Added with a type its conditions can't test, a parameter stays as broken as a missing one.
        [TestCase(null, AnimatorControllerParameterType.Int, AnimatorConditionMode.Greater, AnimatorConditionMode.Equals)]
        [TestCase(AnimatorControllerParameterType.Bool, AnimatorControllerParameterType.Float, AnimatorConditionMode.Greater, AnimatorConditionMode.Less)]
        [TestCase(AnimatorControllerParameterType.Int, AnimatorControllerParameterType.Int, AnimatorConditionMode.Greater, AnimatorConditionMode.Less)]
        [TestCase(null, AnimatorControllerParameterType.Bool, AnimatorConditionMode.If, AnimatorConditionMode.IfNot)]
        public void AMissingParameterIsAddedWithATypeItsConditionsCanTest(AnimatorControllerParameterType? listed, AnimatorControllerParameterType type, AnimatorConditionMode first, AnimatorConditionMode second)
        {
            var avatar = NewAvatar();
            var machine = avatar.Layer("Tracking").stateMachine;
            AnimatorState a = machine.AddState("A"), b = machine.AddState("B");
            a.AddTransition(b).AddCondition(first, 1, "Tracking");
            b.AddTransition(a).AddCondition(second, 1, "Tracking");
            if (listed.HasValue)
            {
                avatar.Parameter("Tracking", listed.Value);
                avatar.Fx.RemoveParameter(avatar.Fx.parameters.Length - 1);
            }

            Assert.IsNotNull(Fixes.Apply(Card(avatar, "missing|FX"), "avatar"));

            Assert.AreEqual(type, avatar.Fx.parameters.Single(p => p.name == "Tracking").type);
            Assert.IsNull(Card(avatar, "condtype|FX"));
        }

        // Remove puts a curve back when the clip would get shorter, so it can do nothing for a clip's only one.
        [Test]
        public void AClipsOnlyCurveIsReportedWithoutAButton()
        {
            var avatar = NewAvatar();
            var gone = avatar.Bone("Gone", avatar.Root.transform, Vector3.zero);
            avatar.Layer("Wait").stateMachine.AddState("Wait").motion = avatar.Clip("Wait", (gone, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)));
            Object.DestroyImmediate(gone.gameObject);
            var card = Card(avatar, "path|FX");
            StringAssert.Contains("Gone", card.Detail);
            Assert.IsNull(Fixes.For(card));
        }

        // A prefab asset has no scene to undo in, and no backup is made of it.
        [TestCase(true)]
        [TestCase(false)]
        public void TheSizeCapIsSetOnlyInAScene(bool prefab)
        {
            var root = NewAvatar().Root;
            if (prefab) root = PrefabUtility.SaveAsPrefabAsset(root, Folder + "/Mine.prefab");
            Assert.AreEqual(prefab, Fixes.For(new Finding { Data = new Fixes.SmallerTextures { Component = root.GetComponent<AvatarTextureOptimizer>() } }) == null);
        }

        // The size cap costs more visually, so it is offered once Compact Textures is on.
        [Test]
        public void LargeTexturesAreOfferedCompactTexturesFirst()
        {
            var avatar = NewAvatar();
            avatar.Plain("Patch", avatar.Panel("Patch", Vector3.up), avatar.Root.transform, avatar.Material("Skin", avatar.Picture("Skin", 2048)));
            Fixes.Apply(Card(avatar, "texcap|"), "avatar");
            Assert.IsTrue(avatar.Settings.compactTextures);
            Assert.AreEqual(TextureSizeCap.Off, avatar.Settings.textureSizeCap);
            Fixes.Apply(Card(avatar, "texcap|"), "avatar");
            Assert.AreEqual(TextureSizeCap.Size1024, avatar.Settings.textureSizeCap);
            Assert.IsNull(Card(avatar, "texcap|"));
        }

        // Compact Textures leaves normal maps alone: an offer of it would end in "changed nothing".
        [Test]
        public void TexturesCompactTexturesCannotChangeAreOfferedTheSizeCap()
        {
            var avatar = NewAvatar();
            var bumps = avatar.Picture("Bumps", 2048, i => i.textureType = TextureImporterType.NormalMap);
            avatar.Plain("Patch", avatar.Panel("Patch", Vector3.up), avatar.Root.transform, avatar.Material("Skin", bumps));
            Fixes.Apply(Card(avatar, "texcap|"), "avatar");
            Assert.IsFalse(avatar.Settings.compactTextures);
            Assert.AreEqual(TextureSizeCap.Size1024, avatar.Settings.textureSizeCap);
        }

        // That list is about the size, which Compact Textures keeps.
        [Test]
        public void ATextureKeptAtFullSizeIsOfferedCompactTexturesOnly()
        {
            var avatar = NewAvatar();
            var skin = avatar.Picture("Skin", 2048);
            avatar.Plain("Patch", avatar.Panel("Patch", Vector3.up), avatar.Root.transform, avatar.Material("Skin", skin));
            avatar.Settings.textureSizeCapExclude.Add(skin);
            StringAssert.Contains(skin.name, Card(avatar, "texcap|").Identity);
            Fixes.Apply(Card(avatar, "texcap|"), "avatar");
            Assert.IsTrue(avatar.Settings.compactTextures);
            Assert.IsNull(Card(avatar, "texcap|"));
        }

        // It says which backup belongs to which file, and a merge conflict in it can be mended.
        [Test]
        public void AHistoryThatCannotBeReadIsKeptAside()
        {
            const string Broken = "<<<<<<< HEAD";
            System.IO.Directory.CreateDirectory(Fixes.Folder);
            System.IO.File.WriteAllText(Fixes.Folder + "/FixHistory.json", Broken);
            UnityEngine.TestTools.LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("fix history couldn't be read"));

            Fixes.Apply(new Finding { Data = new Fixes.StartStates { Objects = { (NewAvatar().Hips.gameObject, false) } } }, "avatar");

            Assert.AreEqual(1, Fixes.History().Count);
            Assert.AreEqual(Broken, System.IO.File.ReadAllText(System.IO.Directory.GetFiles(Fixes.Folder, "FixHistory.broken-*.json").Single()));
        }
    }
}
