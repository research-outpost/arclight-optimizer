using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor.Analyzer;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal sealed class AnalyzerTests : AvatarTests
    {
        private static Finding Card(TestAvatar avatar, string key) => AvatarAnalyzer.Group(AvatarAnalyzer.Check(avatar.Root)).SingleOrDefault(f => f.Key.StartsWith(key, System.StringComparison.Ordinal));

        // MMD worlds switch off the first three FX layers; the empty ones keep the hat's toggle out of there.
        [TestCase("FX", 3, 1)]
        [TestCase("FX", 2, 2)] // The hat is switched off there anyway.
        public void AnEmptyLayerIsOnlyALeftoverWhereItHoldsNoPlace(string playable, int hatAt, int leftovers)
        {
            var avatar = NewAvatar();
            var hat = avatar.Bone("Hat", avatar.Root.transform, Vector3.zero);
            for (int i = 1; i < hatAt; i++) avatar.Layer("Empty " + i);
            avatar.ToggleObject("Hat", hat.gameObject);
            avatar.Layer("Leftover");
            var layers = (Fixes.Layers)Card(avatar, "layer|" + playable).Data;
            CollectionAssert.AreEqual(hatAt == 3 ? new[] { "Leftover" } : new[] { "Empty 1", "Leftover" }, layers.Names);
            Assert.AreEqual(leftovers, layers.Names.Count);
        }

        // Unity writes the first material's stored colour to every slot for a layer at weight 0.
        [Test]
        public void AWeightlessLayerThatRecoloursIsNoLeftover()
        {
            var avatar = NewAvatar();
            var body = avatar.Plain("Body", avatar.Panel("Body", Vector3.up), avatar.Root.transform, avatar.Material("Body"));
            foreach (var (name, type, property) in new[] { ("Tint", typeof(MeshRenderer), "material._Color.r"), ("Hide", typeof(GameObject), "m_IsActive") })
            {
                var state = avatar.Layer(name, 0).stateMachine.AddState(name);
                state.motion = avatar.Clip(name, (body.transform, type, property, TestAvatar.Still(0))); state.writeDefaultValues = false;
            }

            CollectionAssert.AreEqual(new[] { "Hide" }, ((Fixes.Layers)Card(avatar, "layer|FX").Data).Names);
        }

        // The card speaks to the wearer, for whom IsLocal is on.
        [Test]
        public void AWearerOnlyObjectStartsAsTheWearerSeesIt()
        {
            var avatar = NewAvatar();
            var hud = avatar.Bone("Hud", avatar.Root.transform, Vector3.zero).gameObject;
            avatar.Parameter("IsLocal", expression: false);
            var layer = avatar.ToggleObject("IsLocal", hud);
            layer.stateMachine.AddEntryTransition(layer.stateMachine.states.Single(s => s.state.name == "On").state).AddCondition(UnityEditor.Animations.AnimatorConditionMode.If, 0, "IsLocal");
            StringAssert.Contains("Hud: on in game", Card(avatar, "start|").Detail);
        }

        // Unity's own lookup misses an object with "/" in its name; the avatar still animates it.
        [Test]
        public void AWorkingCurveOnAnObjectWithASlashInItsNameIsNotReported()
        {
            var avatar = NewAvatar();
            var top = avatar.Skinned("Top/Bottom", avatar.Panel("Top", new Vector3(0, 1, 0)), avatar.Hips, avatar.Material("Top"));
            TestAvatar.AddShape(top.sharedMesh, "Open", Vector3.up * .1f);
            var clip = avatar.Clip("Top", (top.transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)),
                (top.transform, typeof(SkinnedMeshRenderer), "blendShape.Open", TestAvatar.Still(1)), (top.transform, typeof(SkinnedMeshRenderer), "blendShape.Gone", TestAvatar.Still(1)));
            avatar.Layer("Top").stateMachine.AddState("Top").motion = clip;

            var card = Card(avatar, "path|FX");

            CollectionAssert.AreEqual(new[] { "blendShape.Gone" }, ((Fixes.Curves)card.Data).Bindings.Select(b => b.Binding.propertyName).ToList());
        }

        // A clip can still animate a component whose package is not in the project.
        [TestCase(true)]
        [TestCase(false)] // The object is gone too.
        public void ACurveOfAMissingScriptIsReported(bool objectThere)
        {
            var avatar = NewAvatar();
            var tail = avatar.Bone("Tail", avatar.Root.transform, Vector3.zero);
            var clip = avatar.Clip("Tail", (avatar.Hips, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)));
            avatar.AddMissingScriptCurve(clip, tail);
            avatar.Layer("Tail").stateMachine.AddState("Tail").motion = clip;
            if (!objectThere) Object.DestroyImmediate(tail.gameObject);

            StringAssert.Contains("Tail", Card(avatar, "path|FX").Detail);
        }

        private static VRCAvatarDescriptor.CustomAnimLayer FxLayer(RuntimeAnimatorController controller) =>
            new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.FX, animatorController = controller, isDefault = !controller };

        // VRChat plays only the last entry of each type, even when that one is its own default.
        [TestCase(true)]
        [TestCase(false)]
        public void OnlyTheLastPlayableLayerOfATypeCounts(bool custom)
        {
            var avatar = NewAvatar();
            var controller = custom ? UnityEditor.Animations.AnimatorController.CreateAnimatorControllerAtPath(avatar.Folder + "/Last.controller") : null;
            avatar.Descriptor.baseAnimationLayers = avatar.Descriptor.baseAnimationLayers.Append(FxLayer(controller)).ToArray();
            CollectionAssert.AreEqual(custom ? new[] { controller } : new UnityEditor.Animations.AnimatorController[0], AvatarAnalyzer.Read(avatar.Root).Playables.Select(p => p.Controller).ToList());
        }

        // An Animator Override Controller plays the named controller's layers, with some clips swapped.
        [Test]
        public void AnOverrideControllerIsReadThroughToWhatPlays()
        {
            var avatar = NewAvatar();
            Transform hat = avatar.Bone("Hat", avatar.Root.transform, Vector3.zero), gone = avatar.Bone("Gone", avatar.Root.transform, Vector3.zero);
            AnimationClip Clip(string name, Transform target) => avatar.Clip(name, (target, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)), (avatar.Hips, typeof(GameObject), "m_IsActive", TestAvatar.Still(1)));
            AnimationClip off = Clip("Hat off", hat), on = Clip("Hat on", hat), other = Clip("Other", gone);
            avatar.Toggle("Hat", off, on);
            Object.DestroyImmediate(gone.gameObject);
            var over = avatar.Asset(new AnimatorOverrideController(avatar.Fx), "Over");
            over[on] = other;
            avatar.Descriptor.baseAnimationLayers = avatar.Descriptor.baseAnimationLayers.Take(4).Append(FxLayer(over)).ToArray();

            Assert.IsNull(Card(avatar, "unused|"), "The controller's own parameter was not seen.");
            CollectionAssert.AreEqual(new[] { other }, ((Fixes.Curves)Card(avatar, "path|FX").Data).Bindings.Select(b => b.Clip).ToList());
        }

        private T Behaviour<T>(TestAvatar avatar) where T : StateMachineBehaviour => avatar.Layer("Behaviour").stateMachine.AddState("Behaviour").AddStateMachineBehaviour<T>();

        // Removing one, as the card for unused ones advises, breaks the behaviour that reads it.
        [TestCase(true)]
        [TestCase(false)]
        public void AnExpressionParameterOnlyABehaviourReadsIsUsed(bool audio)
        {
            var avatar = NewAvatar();
            var list = avatar.Descriptor.expressionParameters;
            list.parameters = new[] { "Read", "Unread" }.Select(n => new VRCExpressionParameters.Parameter { name = n, valueType = VRCExpressionParameters.ValueType.Int }).ToArray();
            if (audio)
            {
                var play = Behaviour<VRCAnimatorPlayAudio>(avatar);
                play.PlaybackOrder = VRC.SDKBase.VRC_AnimatorPlayAudio.Order.Parameter;
                play.ParameterName = "Read";
            }
            else
            {
                avatar.Parameter("Target", expression: false);
                Behaviour<VRCAvatarParameterDriver>(avatar).parameters.Add(new VRC.SDKBase.VRC_AvatarParameterDriver.Parameter { type = VRC.SDKBase.VRC_AvatarParameterDriver.ChangeType.Copy, name = "Target", source = "Read" });
            }
            Assert.IsNull(Card(avatar, "unused|Read"));
            Assert.IsNotNull(Card(avatar, "unused|Unread"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void APlayAudioWithoutAPathPlaysOnTheAvatarRoot(bool source)
        {
            var avatar = NewAvatar();
            Behaviour<VRCAnimatorPlayAudio>(avatar);
            if (source) avatar.Root.AddComponent<AudioSource>();
            Assert.AreEqual(!source, Card(avatar, "playdead|") != null);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AReceiverThatWritesToMaterialsDoesSomething(bool writes)
        {
            var avatar = NewAvatar();
            var receiver = avatar.Hips.gameObject.AddComponent<VRC.SDK3.Dynamics.Contact.Components.VRCContactReceiver>();
            receiver.parameter = "Touched";
            receiver.writeToMaterials = writes;
            Assert.AreEqual(!writes, Card(avatar, "receivers") != null);
            if (writes) return;
            const string option = "turn on Keep Parameters for OSC Apps";
            StringAssert.Contains(option, Card(avatar, "receivers").Fix);
            avatar.Settings.keepOscParameters = true;
            StringAssert.DoesNotContain(option, Card(avatar, "receivers").Fix);
            receiver.parameter = "OGB/Touch/Head/Self"; // The haptics app reads it.
            Assert.IsNull(Card(avatar, "receivers"));
        }

        [Test]
        public void AnAlmostEmptyDecalIsNamedWithWhereItsMarkSits()
        {
            var avatar = NewAvatar();
            var decal = avatar.Texture("Decal", 1024, (x, y) => x >= 256 && x < 276 && y >= 512 && y < 522 ? new Color32(255, 0, 0, 255) : new Color32(), i => i.textureCompression = UnityEditor.TextureImporterCompression.Uncompressed);
            avatar.Plain("Panel", avatar.Panel("Panel", Vector3.up), avatar.Root.transform, avatar.Material("Decal", decal));
            var card = Card(avatar, "emptytexture|");
            StringAssert.Contains("content 20x10 of RGBA(255,0,0,255)", card.Detail);
            StringAssert.Contains("place 0.2598, 0.5049, scale 0.0195, 0.0098", card.Detail);
        }

        // Alpha 0 everywhere, but a shader reads its colours.
        [TestCase(true)]
        [TestCase(false)] // Clear and empty, but the import drops the alpha.
        public void ATextureItsAlphaDoesNotHideIsNotCalledEmpty(bool mask)
        {
            var avatar = NewAvatar();
            var texture = avatar.Texture("Mask", 1024, (x, y) => mask ? new Color32((byte)x, (byte)y, 0, 0) : new Color32(), i =>
            {
                i.textureCompression = UnityEditor.TextureImporterCompression.Uncompressed;
                if (!mask) i.alphaSource = UnityEditor.TextureImporterAlphaSource.None;
            });
            avatar.Plain("Panel", avatar.Panel("Panel", Vector3.up), avatar.Root.transform, avatar.Material("Mask", texture));
            Assert.IsNull(Card(avatar, "emptytexture|"));
        }

        // By default a PhysBone leaves the bones of another one below it to that one.
        [TestCase(true)]
        [TestCase(false)]
        public void APhysBoneCountsOnlyTheTransformsItMoves(bool leavesOthers)
        {
            var avatar = NewAvatar();
            Transform tail = avatar.Bone("Tail", avatar.Hips, Vector3.zero), tip = avatar.Bone("Tip", tail, Vector3.zero);
            for (int i = 0; i < 200; i++) { avatar.Bone("A" + i, tail, Vector3.zero); avatar.Bone("B" + i, tip, Vector3.zero); }
            foreach (var bone in new[] { tail, tip }) bone.gameObject.AddComponent<VRC.SDK3.Dynamics.PhysBone.Components.VRCPhysBone>().ignoreOtherPhysBones = leavesOthers;
            Assert.AreEqual(!leavesOthers, Card(avatar, "limit|") != null);
        }

        [TestCase(VRC.Dynamics.VRCPhysBoneBase.AdvancedBool.False, false)]
        [TestCase(VRC.Dynamics.VRCPhysBoneBase.AdvancedBool.True, true)]
        [TestCase(VRC.Dynamics.VRCPhysBoneBase.AdvancedBool.Other, true)]
        public void APlaneThatCollidesGloballyIsReported(VRC.Dynamics.VRCPhysBoneBase.AdvancedBool global, bool reported)
        {
            var avatar = NewAvatar();
            var plane = avatar.Hips.gameObject.AddComponent<VRC.SDK3.Dynamics.PhysBone.Components.VRCPhysBoneCollider>();
            plane.shapeType = VRC.Dynamics.VRCPhysBoneColliderBase.ShapeType.Plane;
            plane.globalCollision = global;
            Assert.AreEqual(reported, Card(avatar, "planeglobal|") != null);
        }

        // lilToon's own defaults light the overlay as fully as the surface, so nothing darkens.
        [TestCase(4, 10, null)]
        [TestCase(4, 1, "set Alpha Boost back to 10")]
        [TestCase(0, 10, "set Light Blending to Add")]
        public void AnOverlayIsReportedOnlyWhereLightIsLost(int underBlend, float boost, string advice)
        {
            var avatar = NewAvatar();
            var picture = avatar.Picture("Face");
            Material under = avatar.Material("Face", picture, shader: "lilToon"), over = avatar.Material("Blush", picture, shader: "Hidden/lilToonTransparent");
            under.SetFloat("_BlendOpFA", underBlend);
            over.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            over.SetFloat("_AlphaBoostFA", boost);
            avatar.Plain("Face", avatar.Join("Face", avatar.Panel("A", Vector3.up), avatar.Panel("B", Vector3.up)), avatar.Root.transform, under, over);
            var card = Card(avatar, "maxblend|");
            if (advice == null) Assert.IsNull(card); else StringAssert.Contains(advice, card.Fix);
        }

        // Such a control has its own parameters; the one it sets on opening is an extra.
        [TestCase(VRCExpressionsMenu.Control.ControlType.RadialPuppet, Severity.WorthChecking)]
        [TestCase(VRCExpressionsMenu.Control.ControlType.Toggle, Severity.Broken)]
        public void AControlThatStillWorksIsNotCalledDead(VRCExpressionsMenu.Control.ControlType type, Severity severity)
        {
            var avatar = NewAvatar();
            avatar.Parameter("Size", AnimatorControllerParameterType.Float);
            var control = avatar.Descriptor.expressionsMenu.controls.Single();
            control.type = type;
            control.parameter = new VRCExpressionsMenu.Control.Parameter { name = "Opened" };
            Assert.AreEqual(severity, Card(avatar, "menu|Opened").Severity);
        }

        // What the cap leaves alone is no reason to turn it on.
        [Test]
        public void TheSizeCapCardNamesOnlyTexturesTheCapTouches()
        {
            var avatar = NewAvatar();
            Material Big(string name) => avatar.Material(name, avatar.Picture(name, 2048));
            MeshRenderer Panel(Material material) => avatar.Plain(material.name, avatar.Panel(material.name, Vector3.up), avatar.Root.transform, material);
            Material skin = Big("Skin"), cape = Big("Cape"), dust = Big("Dust"), dress = Big("Dress"), red = Big("Red");
            Panel(skin);
            avatar.Settings.exclude = new System.Collections.Generic.List<Transform> { Panel(cape).transform };
            Panel(dust);
            avatar.Bone("Trail", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<TrailRenderer>().sharedMaterial = dust;
            var clip = avatar.Clip("Red");
            UnityEditor.AnimationUtility.SetObjectReferenceCurve(clip, UnityEditor.EditorCurveBinding.PPtrCurve(avatar.PathOf(Panel(dress).transform), typeof(MeshRenderer), "m_Materials.Array.data[0]"),
                new[] { new UnityEditor.ObjectReferenceKeyframe { value = red } });
            avatar.Layer("Red").stateMachine.AddState("Red").motion = clip;
            Panel(red);

            var card = Card(avatar, "texcap|");

            CollectionAssert.AreEquivalent(new[] { skin.mainTexture.name + "|2048", dress.mainTexture.name + "|2048" }, card.Identity.Split('\n'));
            StringAssert.DoesNotContain("most of", card.Detail);
        }

        // The SDK looks at every kind of renderer.
        [Test]
        public void ATrailsTextureWithoutStreamingIsNamed()
        {
            var avatar = NewAvatar();
            avatar.Bone("Trail", avatar.Root.transform, Vector3.zero).gameObject.AddComponent<TrailRenderer>().sharedMaterial = avatar.Material("Trail", avatar.Picture("Trail", settings: i => i.streamingMipmaps = false));
            StringAssert.Contains("Trail_", Card(avatar, "mipstream|").Detail);
        }

        // Unity renames a second one in its own window; a text merge or a tool can leave two.
        [Test]
        public void AParameterNamedTwiceDoesNotStopTheCheck()
        {
            var avatar = NewAvatar();
            avatar.Parameter("Hat");
            avatar.Fx.parameters = avatar.Fx.parameters.Concat(avatar.Fx.parameters).ToArray();
            Assert.AreEqual(2, avatar.Fx.parameters.Count(p => p.name == "Hat"), "Unity kept only one, so this proves nothing.");
            Assert.DoesNotThrow(() => AvatarAnalyzer.Check(avatar.Root));
        }

        // The SDK lets a parameter take fewer bits and changes its sign (since 3.11).
        private static void Expressions(TestAvatar avatar, params (string Name, VRCExpressionParameters.ValueType Type, int Bits, bool Flipped)[] entries)
        {
            avatar.Descriptor.expressionParameters.parameters = entries.Select(e => new VRCExpressionParameters.Parameter { name = e.Name, valueType = e.Type, networkSynced = true }).ToArray();
            using (var serialized = new UnityEditor.SerializedObject(avatar.Descriptor.expressionParameters))
            {
                var list = serialized.FindProperty("parameters");
                Assume.That(entries.Length == 0 || list.GetArrayElementAtIndex(0).FindPropertyRelative("bitWidth") != null, "Needs an SDK in which a parameter has a size.");
                for (int i = 0; i < entries.Length; i++)
                {
                    list.GetArrayElementAtIndex(i).FindPropertyRelative("bitWidth").intValue = entries[i].Bits;
                    list.GetArrayElementAtIndex(i).FindPropertyRelative("flippedRepresentation").boolValue = entries[i].Flipped;
                }
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        [Test]
        public void SyncedBitsAreCountedAsTheSdkCountsThem()
        {
            var avatar = NewAvatar();
            Expressions(avatar, ("Small", VRCExpressionParameters.ValueType.Int, 3, false), ("Half", VRCExpressionParameters.ValueType.Float, 4, false), ("On", VRCExpressionParameters.ValueType.Bool, 1, false),
                ("Old", VRCExpressionParameters.ValueType.Int, 0, false), ("", VRCExpressionParameters.ValueType.Int, 8, false)); // An entry without a name counts too.
            AvatarAnalyzer.Run(avatar.Root, false, out _, out int bits);
            Assert.AreEqual(avatar.Descriptor.expressionParameters.CalcTotalCost(), bits);
        }

        [TestCase(4, false)] // 200 bits.
        [TestCase(8, true)] // 400.
        public void OnlyParametersOverTheLimitGetTheCard(int bits, bool over)
        {
            var avatar = NewAvatar();
            Expressions(avatar, Enumerable.Range(0, 50).Select(i => ("P" + i, VRCExpressionParameters.ValueType.Int, bits, false)).ToArray());
            Assert.AreEqual(over, Card(avatar, "budget") != null);
        }

        [TestCase(VRCExpressionParameters.ValueType.Int, 8, true, -5, null)]
        [TestCase(VRCExpressionParameters.ValueType.Int, 8, false, -5, "= -5)")]
        [TestCase(VRCExpressionParameters.ValueType.Int, 2, false, 5, "= 5, which holds 0 to 3)")]
        [TestCase(VRCExpressionParameters.ValueType.Int, 4, true, 8, "= 8, which holds -8 to 7)")]
        [TestCase(VRCExpressionParameters.ValueType.Float, 8, false, -1, null)]
        [TestCase(VRCExpressionParameters.ValueType.Float, 8, true, -1, "= -1, which holds 0 to 1)")]
        public void AMenuValueIsHeldAgainstItsParametersOwnRange(VRCExpressionParameters.ValueType type, int bits, bool flipped, float value, string says)
        {
            var avatar = NewAvatar();
            Expressions(avatar, ("Level", type, bits, flipped));
            avatar.Descriptor.expressionsMenu.controls.Add(new VRCExpressionsMenu.Control { name = "Set", type = VRCExpressionsMenu.Control.ControlType.Toggle, value = value, parameter = new VRCExpressionsMenu.Control.Parameter { name = "Level" } });
            var card = Card(avatar, "menuvalue");
            if (says == null) Assert.IsNull(card?.Detail);
            else StringAssert.Contains(says, card.Detail);
        }

        // A lower layer starts with the hat off. The higher one's start cannot be told, so neither can the hat's.
        [TestCase("tree")]
        [TestCase("machine")]
        [TestCase("other")] // It has no say about the hat.
        public void AHigherLayerThatCannotBeReadLeavesTheStartOpen(string start)
        {
            var avatar = NewAvatar();
            var hat = avatar.Bone("Hat", avatar.Root.transform, Vector3.zero).gameObject;
            var scarf = avatar.Bone("Scarf", avatar.Root.transform, Vector3.zero).gameObject;
            AnimationClip Set(string name, float on, GameObject what) => avatar.Clip(name, (what.transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(on)));
            avatar.Toggle("Old", Set("Off", 0, hat), Set("On", 1, hat));
            avatar.Parameter("Size", AnimatorControllerParameterType.Float, 1);
            var shown = start == "other" ? scarf : hat;
            var tree = new UnityEditor.Animations.BlendTree { name = "Size", blendParameter = "Size", useAutomaticThresholds = false };
            UnityEditor.AssetDatabase.AddObjectToAsset(tree, avatar.Fx);
            tree.children = new[] { new UnityEditor.Animations.ChildMotion { motion = Set("Small", 0, shown), threshold = 0, timeScale = 1 }, new UnityEditor.Animations.ChildMotion { motion = Set("Large", 1, shown), threshold = 1, timeScale = 1 } };
            var machine = avatar.Layer("Size").stateMachine;
            if (start == "machine")
            {
                var inner = machine.AddStateMachine("Inner");
                inner.AddState("Size").motion = tree;
                machine.AddEntryTransition(inner);
            }
            else machine.AddState("Size").motion = tree;
            Assert.AreEqual(start == "other", Card(avatar, "start|") != null);
        }
    }
}
