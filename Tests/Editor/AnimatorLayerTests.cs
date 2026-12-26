using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using VRC.SDK3.Avatars.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Folding, freezing and removing layers: the avatar must move the same, frame for frame.
    internal sealed class AnimatorLayerTests : AvatarTests
    {
        private const string Merged = "Arclight merged layers";

        // MMD Support keeps the first three FX layers as they are, and few of these avatars have more: off, except where it is the point.
        private TestAvatar Avatar()
        {
            var avatar = NewAvatar();
            avatar.Settings.keepMmdShapes = false;
            return avatar;
        }

        private static string[] Layers(Built built) => built.Fx.layers.Select(l => l.name).ToArray();

        private static MeshRenderer Panel(TestAvatar avatar, string name, float x) =>
            avatar.Plain(name, avatar.Panel(name, new Vector3(x, 1, 0), .15f), avatar.Root.transform, avatar.Material(name, avatar.Picture(name)));

        private static AnimationClip Shown(TestAvatar avatar, string name, Component target, float value) =>
            avatar.Clip(name, (target.transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(value)));

        // Two toggles that always fold: a test's layer has one to join, and there is a fold even where it does not.
        private static void Company(TestAvatar avatar)
        {
            foreach (var (name, x) in new[] { ("Hat", -.4f), ("Bag", .4f) })
            {
                var part = Panel(avatar, name, x);
                part.gameObject.SetActive(false);
                avatar.Toggle(name, Shown(avatar, name + " off", part, 0), Shown(avatar, name + " on", part, 1), writeDefaults: true);
            }
        }

        private static SkinnedMeshRenderer Face(TestAvatar avatar, string name, string shape)
        {
            var mesh = avatar.Panel(name, new Vector3(0, 1.3f, 0));
            TestAvatar.AddShape(mesh, shape, new Vector3(0, .1f, 0));
            return avatar.Skinned(name, mesh, avatar.Head, avatar.Material(name, avatar.Picture(name)));
        }

        private static AnimationClip Shape(TestAvatar avatar, string name, SkinnedMeshRenderer face, string shape, float weight) =>
            avatar.Clip(name, (face.transform, typeof(SkinnedMeshRenderer), "blendShape." + shape, TestAvatar.Still(weight)));

        // With MMD Support one toggle stays for the values a dance world leaves behind, also with Write Defaults off everywhere.
        [TestCase(false)]
        [TestCase(true)]
        public void OnlyMixedWriteDefaultsAreCalledMixed(bool mixed)
        {
            var avatar = Avatar();
            avatar.Settings.keepMmdShapes = true;
            for (int i = 0; i < 6; i++)
            {
                var part = Panel(avatar, "Part " + i, i * .2f - .5f);
                avatar.Toggle("T" + i, Shown(avatar, "T" + i + " off", part, 0), Shown(avatar, "T" + i + " on", part, 1), writeDefaults: mixed && i == 0);
            }
            string report = Build(avatar).Report;
            StringAssert.Contains("it keeps other toggles as they were last set", report);
            Assert.AreEqual(mixed, report.Contains("mixes Write Defaults on and off"), report);
        }

        // An off state without a clip writes nothing, so the face of the layer below shows.
        [Test]
        public void AnEmptyOffStateLetsALowerLayerShow()
        {
            var avatar = Avatar();
            var face = Face(avatar, "Face", "Blush");
            avatar.Toggle("Smile", Shape(avatar, "Smile off", face, "Blush", 0), Shape(avatar, "Smile on", face, "Blush", 100), writeDefaults: true);
            avatar.Toggle("Shy", null, Shape(avatar, "Shy on", face, "Blush", 50), writeDefaults: true);
            Company(avatar);
            avatar.States.Add(("both", new Dictionary<string, float> { ["Smile"] = 1, ["Shy"] = 1 }));
            var layers = Layers(Same(avatar));
            CollectionAssert.Contains(layers, Merged);
            CollectionAssert.DoesNotContain(layers, "Hat");
        }

        [Test]
        public void AnEmptyOffStateWithNothingBelowFolds()
        {
            var avatar = Avatar();
            var face = Face(avatar, "Face", "Blush");
            avatar.Toggle("Shy", null, Shape(avatar, "Shy on", face, "Blush", 50), writeDefaults: true);
            Company(avatar);
            CollectionAssert.AreEqual(new[] { "Base Layer", Merged }, Layers(Same(avatar)));
        }

        private static void Part(TestAvatar avatar, string name, float x, bool writeDefaults)
        {
            var part = Panel(avatar, name, x);
            part.gameObject.SetActive(false);
            avatar.Toggle(name, Shown(avatar, name + " off", part, 0), Shown(avatar, name + " on", part, 1), writeDefaults: writeDefaults);
        }

        // Unity gives nothing its default back while any layer without Write Defaults plays: the face stays as the toggle left it.
        [TestCase("nothing", false)]
        [TestCase("an empty clip", false)]
        [TestCase("nothing", true)]
        public void AToggleKeepsItsLastValueBesideLayersWithoutWriteDefaults(string off, bool moves)
        {
            var avatar = Avatar();
            var face = Face(avatar, "Face", "Blush");
            var on = moves ? avatar.Clip("Shy on", (face.transform, typeof(SkinnedMeshRenderer), "blendShape.Blush", AnimationCurve.Linear(0, 0, .05f, 50))) : Shape(avatar, "Shy on", face, "Blush", 50);
            avatar.Toggle("Shy", off == "nothing" ? null : avatar.Clip("Shy off"), on, writeDefaults: true);
            foreach (var (name, x) in new[] { ("Cap", -.6f), ("Scarf", -.2f), ("Belt", .6f) }) Part(avatar, name, x, false);
            avatar.States.Add(("shy off", new Dictionary<string, float> { ["Shy"] = 0 }));
            var layers = Layers(Same(avatar));
            CollectionAssert.Contains(layers, "Shy");
            CollectionAssert.Contains(layers, Merged);
            Assert.AreEqual(4, layers.Length, string.Join(", ", layers)); // The base, the toggle, one that holds the values and the rest.
        }

        // A layer that does not fold holds the values, or nothing leaves anything out: all toggles fold.
        [TestCase(true)]
        [TestCase(false)]
        public void LayersWithoutWriteDefaultsFoldWhereNothingNeedsThem(bool held)
        {
            var avatar = Avatar();
            if (held)
            {
                var face = Face(avatar, "Face", "Blush");
                avatar.Toggle("Shy", null, Shape(avatar, "Shy on", face, "Blush", 50), writeDefaults: true);
                var kite = Panel(avatar, "Kite", 0).transform;
                avatar.Toggle("Kite", avatar.Clip("Down", (kite, typeof(Transform), "m_LocalPosition.y", TestAvatar.Still(0))), avatar.Clip("Flies", (kite, typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0, 0, 1, -.2f)))); // Down: higher up it lies in the plane of the face, where chance decides which shows.
                avatar.States.Add(("shy off", new Dictionary<string, float> { ["Shy"] = 0 }));
            }
            Company(avatar);
            foreach (var (name, x) in new[] { ("Cap", -.6f), ("Belt", .6f) }) Part(avatar, name, x, false);
            CollectionAssert.AreEquivalent(held ? new[] { "Base Layer", "Shy", "Kite", Merged } : new[] { "Base Layer", Merged }, Layers(Same(avatar)));
        }

        // A tree without Write Defaults holds nothing where it plays no clip: no stand-in for the layers that do.
        [TestCase("clips", 0)]
        [TestCase("no children", 1)]
        [TestCase("empty children", 1)]
        [TestCase("direct at 0", 1)]
        public void ATreeThatPlaysNothingHoldsNoValues(string plays, int kept)
        {
            var avatar = Avatar();
            avatar.Toggle("Shy", null, Shape(avatar, "Shy on", Face(avatar, "Face", "Blush"), "Blush", 50), writeDefaults: true);
            avatar.States.Add(("shy off", new Dictionary<string, float> { ["Shy"] = 0 }));
            var kite = Panel(avatar, "Kite", 0).transform;
            avatar.Parameter("Height", AnimatorControllerParameterType.Float);
            var tree = avatar.Asset(new BlendTree { blendType = plays == "direct at 0" ? BlendTreeType.Direct : BlendTreeType.Simple1D, blendParameter = "Height", useAutomaticThresholds = false }, "Tree");
            if (plays != "no children")
                tree.children = new[] { 0, 1 }.Select(y => new ChildMotion
                {
                    motion = plays == "empty children" ? null : avatar.Clip("Kite " + y, (kite, typeof(Transform), "m_LocalPosition.y", TestAvatar.Still(.1f * y))),
                    threshold = y, timeScale = 1, directBlendParameter = "Height",
                }).ToArray();
            var state = avatar.Layer("Kite").stateMachine.AddState("Kite");
            state.motion = tree; state.writeDefaultValues = false;
            foreach (var (name, x) in new[] { ("Cap", -.6f), ("Scarf", -.2f), ("Belt", .6f) }) Part(avatar, name, x, false);
            var layers = Layers(Same(avatar));
            CollectionAssert.IsSubsetOf(new[] { "Shy", "Kite", Merged }, layers);
            Assert.AreEqual(4 + kept, layers.Length, string.Join(", ", layers));
        }

        // A layer at part weight mixes with what the layers below leave, which is its own last value once one of them holds values: its look depends
        // on their order, so all stay. A Layer Control can leave a layer at such a weight too, or pass through it. One that turns a layer off at once
        // leaves its last value on the avatar, wherever the holding layer stands.
        [TestCase(.5f, null, 0, 3)]
        [TestCase(1, .5f, 0, 3)]
        [TestCase(1, 0f, .2f, 3)]
        [TestCase(0, 1f, .2f, 3)]
        [TestCase(1, 0f, 0, 1)]
        [TestCase(1, 1f, .2f, 0)]
        [TestCase(1, null, 0, 0)]
        [TestCase(1, .5f, 0, 0, "Action")] // The layer with this number in another playable.
        [TestCase(1, 0f, 0, 0, "Action")]
        public void LayersBelowOneThatChangesWeightKeepHoldingValues(float weight, float? goal, float fade, int kept, string playable = "FX")
        {
            var avatar = Avatar();
            var face = Face(avatar, "Face", "Blush");
            foreach (var (name, x) in new[] { ("Cap", -.6f), ("Scarf", -.2f), ("Belt", .6f) }) Part(avatar, name, x, false);
            var half = avatar.Layer("Half", weight).stateMachine.AddState("Half");
            half.motion = avatar.Clip("Half", (face.transform, typeof(SkinnedMeshRenderer), "blendShape.Blush", AnimationCurve.Linear(0, 100, 1, 99)));
            half.writeDefaultValues = true;
            if (goal != null) Control(avatar.Fx.layers[0].stateMachine.AddState("Control"), playable, 4, goal.Value, fade);
            var built = Same(avatar);
            var layers = Layers(built);
            foreach (bool slowly in new[] { false, true })
                if (goal != null && playable == "FX" && slowly == fade > 0) Assert.AreEqual(Turned(avatar.Root, avatar.Fx, weight, goal.Value, slowly), Turned(built.Root, built.Fx, weight, goal.Value, slowly), .01f);
            Assert.AreEqual(kept == 3 ? 5 : 3 + kept, layers.Length, string.Join(", ", layers));
        }

        // An additive layer adds to its own last value once a layer below holds values, whatever its weight.
        [TestCase(.5f, 3)]
        [TestCase(1, 3)]
        [TestCase(0, 0)]
        public void LayersBelowAnAdditiveOneKeepHoldingValues(float weight, int kept)
        {
            var avatar = Avatar();
            var face = Face(avatar, "Face", "Blush");
            foreach (var (name, x) in new[] { ("Cap", -.6f), ("Scarf", -.2f), ("Belt", .6f) }) Part(avatar, name, x, false);
            avatar.Layer("Half", weight).stateMachine.AddState("Half").motion = avatar.Clip("Half", (face.transform, typeof(SkinnedMeshRenderer), "blendShape.Blush", AnimationCurve.Linear(0, 0, 1, 50)));
            var all = avatar.Fx.layers;
            all[4].blendingMode = AnimatorLayerBlendingMode.Additive;
            avatar.Fx.layers = all;
            var layers = Layers(Same(avatar));
            Assert.AreEqual(kept == 3 ? 5 : 3, layers.Length, string.Join(", ", layers));
        }

        // A dance world switches the first layers off as a control does; none of them can then hold the values.
        [TestCase(true, 5)]
        [TestCase(false, 2)]
        public void ALayerADanceWorldSwitchesOffKeepsItsLastValue(bool mmd, int count)
        {
            var avatar = Avatar();
            avatar.Settings.keepMmdShapes = mmd;
            var face = Face(avatar, "Face", "Blush");
            avatar.Toggle("Shy", Shape(avatar, "Shy off", face, "Blush", 40), Shape(avatar, "Shy on", face, "Blush", 80));
            Part(avatar, "Hat", .2f, true);
            foreach (var (name, x) in new[] { ("Cap", -.6f), ("Scarf", -.2f), ("Belt", .6f) }) Part(avatar, name, x, false);
            var built = Same(avatar);
            if (mmd) Assert.AreEqual(Turned(avatar.Root, avatar.Fx, 1, 0, false, "Shy"), Turned(built.Root, built.Fx, 1, 0, false, "Shy"), .01f);
            Assert.AreEqual(count, Layers(built).Length, string.Join(", ", Layers(built)));
        }

        // A layer's number is only its own playable's.
        [TestCase("FX", 0)]
        [TestCase("Action", 1)]
        public void AControlOfAnotherPlayableDoesNotKeepAToggleApart(string playable, int folded)
        {
            var avatar = Avatar();
            Company(avatar);
            Part(avatar, "Cap", 0, true);
            Control(avatar.Fx.layers[0].stateMachine.AddState("Control"), playable, 3, 0, 0);
            var layers = Layers(Same(avatar));
            Assert.AreEqual(3 - folded, layers.Length, string.Join(", ", layers));
            Assert.AreEqual(folded == 0, layers.Contains("Cap"));
        }

        private static void Control(AnimatorState state, string playable, int layer, float goal, float fade)
        {
            var control = state.AddStateMachineBehaviour<VRCAnimatorLayerControl>();
            control.playable = (VRC.SDKBase.VRC_AnimatorLayerControl.BlendableLayer)System.Enum.Parse(typeof(VRC.SDKBase.VRC_AnimatorLayerControl.BlendableLayer), playable);
            control.layer = layer; control.goalWeight = goal; control.blendDuration = fade;
        }

        // Shape of "Face" after the layer's weight went to the goal, as VRChat sets it.
        private static float Turned(GameObject root, RuntimeAnimatorController fx, float from, float to, bool slowly, string name = "Half")
        {
            root.SetActive(true);
            var graph = PlayableGraph.Create("Turned");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            try
            {
                var playable = AnimatorControllerPlayable.Create(graph, fx);
                AnimationPlayableOutput.Create(graph, "Avatar", root.GetComponent<Animator>()).SetSourcePlayable(playable);
                graph.Play();
                graph.Evaluate(.1f);
                int layer = Enumerable.Range(0, playable.GetLayerCount()).Single(i => playable.GetLayerName(i) == name);
                for (int i = slowly ? 1 : 5; i <= (slowly && to > from ? 3 : 5); i++) { playable.SetLayerWeight(layer, Mathf.Lerp(from, to, i / 5f)); graph.Evaluate(0); }
                return root.transform.Find("Face").GetComponent<SkinnedMeshRenderer>().GetBlendShapeWeight(0);
            }
            finally { graph.Destroy(); }
        }

        // Sliders in a Direct tree always write their values when nothing can change its weight: nothing needs holding.
        [TestCase(false)]
        [TestCase(true)]
        public void ASliderStackNeedsNothingHeldWhileItsWeightIsFixed(bool changes)
        {
            var avatar = Avatar();
            var face = Face(avatar, "Face", "Blush");
            if (changes) avatar.Parameter("Weight", AnimatorControllerParameterType.Float, 1);
            avatar.SliderStack("Weight", ("Blush", Shape(avatar, "Pale", face, "Blush", 0), Shape(avatar, "Red", face, "Blush", 50)));
            foreach (var (name, x) in new[] { ("Cap", -.6f), ("Scarf", -.2f), ("Belt", .6f) }) Part(avatar, name, x, false);
            var layers = Layers(Same(avatar));
            Assert.AreEqual(changes ? 3 : 2, layers.Length, string.Join(", ", layers));
        }

        // A layer for a deleted object can be the one that holds the values.
        [Test]
        public void ALayerThatAnimatesNothingStaysWhereItHoldsValues()
        {
            var avatar = Avatar();
            var face = Face(avatar, "Face", "Blush");
            avatar.Toggle("Shy", null, Shape(avatar, "Shy on", face, "Blush", 50), writeDefaults: true);
            var state = avatar.Layer("Deleted").stateMachine.AddState("Deleted");
            state.motion = Ghost(avatar, "Ghost"); state.writeDefaultValues = false;
            avatar.States.Add(("shy off", new Dictionary<string, float> { ["Shy"] = 0 }));
            CollectionAssert.AreEqual(new[] { "Base Layer", "Shy", "Deleted" }, Layers(Same(avatar)));
        }

        // A dance plays below the avatar's own animation, as another playable layer does.
        [Test]
        public void ADanceMovesTheFaceWhileAToggleIsOff()
        {
            var avatar = Avatar();
            avatar.Settings.keepMmdShapes = true;
            var face = Face(avatar, "Body", "Blush");
            foreach (string kept in new[] { "One", "Two" }) avatar.Layer(kept);
            avatar.Toggle("Shy", null, Shape(avatar, "Shy on", face, "Blush", 50), writeDefaults: true);
            Company(avatar);
            var dance = Shape(avatar, "Dance", face, "Blush", 80);
            var built = Same(avatar);
            CollectionAssert.Contains(Layers(built), Merged);
            Assert.AreEqual(80, Below(dance, built.Root, built.Fx), .01f);
        }

        // First shape of "Body" while a playable below FX plays this.
        private static float Below(AnimationClip clip, GameObject root, RuntimeAnimatorController fx)
        {
            root.SetActive(true);
            var graph = PlayableGraph.Create("Below");
            try
            {
                var mixer = AnimationLayerMixerPlayable.Create(graph, 2);
                graph.Connect(AnimationClipPlayable.Create(graph, clip), 0, mixer, 0);
                graph.Connect(AnimatorControllerPlayable.Create(graph, fx), 0, mixer, 1);
                mixer.SetInputWeight(0, 1); mixer.SetInputWeight(1, 1);
                AnimationPlayableOutput.Create(graph, "Avatar", root.GetComponent<Animator>()).SetSourcePlayable(mixer);
                graph.Play();
                graph.Evaluate(.1f);
                return root.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().GetBlendShapeWeight(0);
            }
            finally { graph.Destroy(); }
        }

        // A layer without Write Defaults also covers what playables below its controller animate. The other one stands above or below it.
        [TestCase("FX", "Gesture", 1)]
        [TestCase("Gesture", "Base", 1)]
        [TestCase("Action", "Gesture", 1)]
        [TestCase("Base", "Gesture", 0)]
        [TestCase("FX", "Action", 0, false)] // Animates only an object that is not there, as locomotion does to pass the time.
        public void AFaceOfALowerPlayableStaysCovered(string at, string other, int kept, bool there = true)
        {
            var avatar = Avatar();
            var blush = Shape(avatar, "Blush", Face(avatar, "Body", "Blush"), "Blush", 80);
            foreach (var (name, x) in new[] { ("Cap", -.6f), ("Scarf", 0), ("Belt", .6f) }) Part(avatar, name, x, false);
            void Play(string playable, AnimatorController controller)
            {
                var playables = avatar.Descriptor.baseAnimationLayers;
                int i = System.Array.FindIndex(playables, l => l.type.ToString() == playable);
                playables[i].animatorController = controller; playables[i].isDefault = false;
                avatar.Descriptor.baseAnimationLayers = playables;
            }
            RuntimeAnimatorController At(GameObject root) => root.GetComponent<VRCAvatarDescriptor>().baseAnimationLayers.Single(l => l.type.ToString() == at).animatorController;
            var below = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Other.controller");
            below.layers[0].stateMachine.AddState("Blush").motion = there ? blush : Ghost(avatar, "_ignored");
            Play(other, below);
            if (at != "FX") // The same toggles once more.
            {
                AssetDatabase.SaveAssets();
                AssetDatabase.CopyAsset(AssetDatabase.GetAssetPath(avatar.Fx), Folder + "/Copy.controller");
                Play(at, AssetDatabase.LoadAssetAtPath<AnimatorController>(Folder + "/Copy.controller"));
            }
            var original = Object.Instantiate(avatar.Root);
            var built = Same(avatar);
            var controller = At(built.Root);
            if (kept > 0) Assert.AreEqual(Below(blush, original, At(original)), Below(blush, built.Root, controller), .01f);
            Assert.AreEqual(2 + kept, ((AnimatorController)controller).layers.Length);
        }

        // Whole-number tests, as in many outfit menus: one state for the value, one for any other.
        [Test]
        public void ANotEqualToggleFolds()
        {
            var avatar = Avatar();
            avatar.Parameter("Outfit", AnimatorControllerParameterType.Int);
            void Switch(string name, float x, int value, AnimationCurve on)
            {
                var part = Panel(avatar, name, x).transform;
                var layer = avatar.Layer(name);
                AnimatorState State(string state, AnimationCurve curve)
                {
                    var s = layer.stateMachine.AddState(state);
                    s.motion = avatar.Clip(name + " " + state, (part, typeof(Transform), "m_LocalPosition.y", curve)); s.writeDefaultValues = false;
                    return s;
                }
                AnimatorState off = State("Off", TestAvatar.Still(0)), up = State("On", on);
                void Go(AnimatorState from, AnimatorState to, AnimatorConditionMode mode)
                {
                    var t = from.AddTransition(to); t.hasExitTime = false; t.duration = 0; t.AddCondition(mode, value, "Outfit");
                }
                Go(off, up, AnimatorConditionMode.Equals);
                Go(up, off, AnimatorConditionMode.NotEqual);
            }
            Switch("Cap", -.2f, 1, TestAvatar.Still(.2f));
            Switch("Scarf", 0, 2, TestAvatar.Still(.2f));
            // Moves, so it stays a state machine and its own test must follow the parameter's new type.
            Switch("Balloon", .2f, 2, AnimationCurve.Linear(0, 0, 1, .2f));
            // Same, and on for all but two values.
            var kite = Panel(avatar, "Kite", .4f).transform;
            var flying = avatar.Layer("Kite").stateMachine;
            AnimatorState down = flying.AddState("Down"), flies = flying.AddState("Flies");
            down.motion = avatar.Clip("Down", (kite, typeof(Transform), "m_LocalPosition.y", TestAvatar.Still(0)));
            flies.motion = avatar.Clip("Flies", (kite, typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0, 0, 1, .2f)));
            down.writeDefaultValues = flies.writeDefaultValues = false;
            var fly = down.AddTransition(flies); fly.hasExitTime = false; fly.duration = 0;
            foreach (int value in new[] { 1, 3 })
            {
                fly.AddCondition(AnimatorConditionMode.NotEqual, value, "Outfit");
                var land = flies.AddTransition(down); land.hasExitTime = false; land.duration = 0; land.AddCondition(AnimatorConditionMode.Equals, value, "Outfit");
            }
            foreach (int value in new[] { 1, 2, 3, 0, 255, 2, 1 }) avatar.States.Add(("outfit " + value, new Dictionary<string, float> { ["Outfit"] = value }));
            CollectionAssert.AreEquivalent(new[] { "Base Layer", Merged, "Balloon", "Kite" }, Layers(Same(avatar)));
        }

        // An avatar mask filters bones and muscles only.
        [Test]
        public void AMaskThatFiltersNothingDoesNotKeepAToggleApart()
        {
            var avatar = Avatar();
            Company(avatar);
            var bone = Panel(avatar, "Tail", 0).transform;
            avatar.Toggle("Tail", avatar.Clip("Tail down", (bone, typeof(Transform), "m_LocalPosition.y", TestAvatar.Still(0))), avatar.Clip("Tail up", (bone, typeof(Transform), "m_LocalPosition.y", TestAvatar.Still(.2f))));
            var mask = avatar.Asset(new AvatarMask(), "Mask");
            var paths = new[] { "", "Hat", "Tail" };
            mask.transformCount = paths.Length;
            for (int i = 0; i < paths.Length; i++) { mask.SetTransformPath(i, paths[i]); mask.SetTransformActive(i, i == 0); }
            var layers = avatar.Fx.layers;
            foreach (var layer in layers.Where(l => l.name == "Hat" || l.name == "Tail")) layer.avatarMask = mask;
            avatar.Fx.layers = layers;
            CollectionAssert.AreEqual(new[] { "Base Layer", Merged, "Tail" }, Layers(Same(avatar)));
        }

        private static AnimationClip Fist => AssetDatabase.LoadAssetAtPath<AnimationClip>("Packages/com.vrchat.avatars/Samples/AV3 Demo Assets/Animation/ProxyAnim/proxy_hands_fist.anim");

        private static AnimatorControllerLayer Hand(TestAvatar avatar, string name, params Motion[] motions)
        {
            if (avatar.Fx.parameters.All(p => p.name != "GestureLeft")) avatar.Parameter("GestureLeft", AnimatorControllerParameterType.Int, expression: false);
            var layer = avatar.Layer(name);
            for (int i = 0; i < motions.Length; i++)
            {
                var state = layer.stateMachine.AddState("Gesture " + i);
                state.motion = motions[i];
                var t = layer.stateMachine.AddAnyStateTransition(state);
                t.hasExitTime = false; t.duration = .1f; t.canTransitionToSelf = false; t.AddCondition(AnimatorConditionMode.Equals, i, "GestureLeft");
            }
            return layer;
        }

        private static AnimationClip Ghost(TestAvatar avatar, string name)
        {
            var clip = new AnimationClip();
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Deleted prop", typeof(GameObject), "m_IsActive"), TestAvatar.Still(1));
            return avatar.Asset(clip, name);
        }

        // VRChat plays its own hand poses for these clips, which look empty to a build tool.
        [Test]
        public void ALayerThatPosesTheHandsStays()
        {
            var avatar = Avatar();
            Assert.IsTrue(Fist, "The SDK's proxy clip is not where this test looks for it.");
            Hand(avatar, "Left Hand", Fist, Ghost(avatar, "Ghost"));
            Hand(avatar, "Nothing", Ghost(avatar, "Ghost 1"), Ghost(avatar, "Ghost 2"));
            CollectionAssert.AreEqual(new[] { "Base Layer", "Left Hand" }, Layers(Build(avatar)));
        }

        [Test]
        public void AFingerPoseStaysBelowTheHandPosesAboveIt()
        {
            var avatar = Avatar();
            AnimationClip Finger(string name, string muscle)
            {
                var clip = new AnimationClip();
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Animator), muscle), TestAvatar.Still(.5f));
                return avatar.Asset(clip, name);
            }
            avatar.Layer("Index").stateMachine.AddState("Index").motion = Finger("Index", "LeftHand.Index.Spread");
            Hand(avatar, "Left Hand", Fist, Fist);
            avatar.Layer("Thumb").stateMachine.AddState("Thumb").motion = Finger("Thumb", "RightHand.Thumb.Spread");
            Company(avatar);
            CollectionAssert.AreEqual(new[] { "Base Layer", "Index", "Left Hand", Merged }, Layers(Build(avatar)));
        }

        // Held at the start of a three second clip, a state leaves after three seconds, not sooner.
        [TestCase(true)]
        [TestCase(false)]
        public void AHeldStateLeavesWhenItDid(bool anyState)
        {
            var avatar = Avatar();
            avatar.Parameter("Nobody", AnimatorControllerParameterType.Float, expression: false);
            var part = Panel(avatar, "Clock", 0).transform;
            var layer = avatar.Slider("Nobody", (part, typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0, 0, 3, .2f)));
            avatar.States.Clear();
            for (int i = 0; i < 3; i++) avatar.States.Add(("after " + 2 * (i + 1) + " seconds", new Dictionary<string, float>()));
            var held = layer.stateMachine.states.Single().state;
            var next = layer.stateMachine.AddState("Next");
            next.motion = avatar.Clip("Next", (part, typeof(Transform), "m_LocalPosition.y", TestAvatar.Still(.3f)));
            next.writeDefaultValues = false;
            var leave = anyState ? layer.stateMachine.AddAnyStateTransition(next) : held.AddTransition(next);
            leave.hasExitTime = true; leave.exitTime = 1; leave.duration = 0; leave.canTransitionToSelf = false;
            Same(avatar);
        }

        // The synced layer plays its own clip in the copied layer's state, held by the same value.
        [Test]
        public void ASyncedLayerIsHeldWithItsSource()
        {
            var avatar = Avatar();
            avatar.Parameter("Nobody", AnimatorControllerParameterType.Float, expression: false);
            Transform one = Panel(avatar, "One", -.2f).transform, two = Panel(avatar, "Two", .2f).transform;
            AnimationClip Rise(string name, Transform target) => avatar.Clip(name, (target, typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0, 0, 1, .2f)));
            var source = avatar.Slider("Nobody", (one, typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0, 0, 1, .2f)));
            avatar.States.RemoveRange(1, avatar.States.Count - 1);
            avatar.Layer("Copy");
            var layers = avatar.Fx.layers;
            layers[2].syncedLayerIndex = 1;
            layers[2].SetOverrideMotion(source.stateMachine.states.Single().state, Rise("Rise two", two));
            avatar.Fx.layers = layers;
            Same(avatar);
        }

        [Test]
        public void TheReportCountsWhatItMerged()
        {
            var avatar = Avatar();
            Company(avatar);
            var part = Panel(avatar, "Cap", 0);
            avatar.Layer("Cap").stateMachine.AddState("Cap").motion = avatar.Clip("Cap", (part.transform, typeof(Transform), "m_LocalPosition.y", TestAvatar.Still(.1f)));
            avatar.Layer("Cap size").stateMachine.AddState("Cap size").motion = avatar.Clip("Cap size", (part.transform, typeof(Transform), "m_LocalScale.y", TestAvatar.Still(.9f)));
            var built = Same(avatar);
            built.Says("Converted 2 toggle state machines");
            built.Says("Merged 4 animator layers into one.");
            built.Says("Merged 2 single-clip layers into one clip.");
        }

        // The SDK's own walking animator reads Upright; only this declaration of it is idle.
        [Test]
        public void AParameterAnotherAnimatorReadsIsNotCalledUnread()
        {
            var avatar = Avatar();
            Panel(avatar, "Cap", 0);
            avatar.Parameter("Upright", AnimatorControllerParameterType.Float, expression: false);
            avatar.Parameter("Nobody", AnimatorControllerParameterType.Float, expression: false);
            var built = Same(avatar);
            CollectionAssert.IsEmpty(built.Fx.parameters.Select(p => p.name));
            string line = built.Report.Split('\n').Single(l => l.Contains("that nothing reads: "));
            StringAssert.Contains("Nobody", line);
            StringAssert.DoesNotContain("Upright", line);
            string names = line.Substring(line.IndexOf("reads: ") + 7).Split('.')[0];
            StringAssert.Contains("Removed " + names.Split(',').Length + " animator parameter", line);
            built.Says("of VRChat's own parameters from animators that do not read them.");
        }

        // Unity writes the first material's stored value to every slot, whatever weight and Write Defaults are.
        [TestCase("_Color.r", false)]
        [TestCase("_Color.r", true)]
        [TestCase("_MainTex_ST.x", false)]
        public void AWeightlessLayerThatRecoloursASecondSlotStays(string property, bool writeDefaults)
        {
            var avatar = Avatar();
            Company(avatar);
            var body = avatar.Plain("Body", avatar.Join("Body", avatar.Panel("Left", new Vector3(-.3f, 1, .2f)), avatar.Panel("Right", new Vector3(.3f, 1, .2f))), avatar.Root.transform,
                avatar.Material("First", avatar.Picture("First"), Color.red), avatar.Material("Second", avatar.Picture("Second"), new Color(.2f, .6f, 1)));
            body.sharedMaterials[1].mainTextureScale = new Vector2(2, 1);
            Weightless(avatar, "Tint", writeDefaults, (body.transform, typeof(MeshRenderer), "material." + property, TestAvatar.Still(.1f)));

            CollectionAssert.Contains(Layers(Same(avatar)), "Tint");
        }

        // On one material too: Unity writes 0 to parts of a colour nothing animates, and an HDR or Gamma property held by an animation shows another
        // value than the same one stored in the material.
        [TestCase("Standard", "_Color", "rgba", false)]
        [TestCase("Standard", "_Color", "r", false)]
        [TestCase("Standard", "_Metallic", "", false)]
        [TestCase("Standard", "_Metallic", "", true)]
        [TestCase("lilToon", "_EmissionColor", "rgba", false)]
        [TestCase("lilToon", "_EmissionColor", "rgba", true)]
        public void AWeightlessLayerOnOneMaterialStays(string shader, string property, string parts, bool writeDefaults)
        {
            var avatar = Avatar();
            Company(avatar);
            Weightless(avatar, "Tint", writeDefaults, Painted(avatar, "Body", shader, property, parts, .9f));
            CollectionAssert.Contains(Layers(Same(avatar)), "Tint");
        }

        // Folded or not, the animator holds the property, so it looks the same.
        [TestCase("Standard", "_Metallic", "")]
        [TestCase("lilToon", "_EmissionColor", "rgba")]
        public void AToggleOfAPropertyUnityShowsDifferentlyFolds(string shader, string property, string parts)
        {
            var avatar = Avatar();
            Company(avatar);
            var off = Painted(avatar, "Body", shader, property, parts, .5f);
            avatar.Toggle("Tint", avatar.Clip("Tint off", off), avatar.Clip("Tint on", off.Select(c => (c.Item1, c.Item2, c.Item3, TestAvatar.Still(.9f))).ToArray()));
            CollectionAssert.AreEqual(new[] { "Base Layer", Merged }, Layers(Same(avatar)));
        }

        private static (Transform, System.Type, string, AnimationCurve)[] Painted(TestAvatar avatar, string name, string shader, string property, string parts, float value)
        {
            var material = avatar.Material(name, avatar.Picture(name), new Color(.2f, .6f, 1), shader);
            if (parts == "") material.SetFloat(property, .5f); else material.SetColor(property, new Color(.5f, .2f, .3f, 1));
            if (property == "_EmissionColor") material.SetFloat("_UseEmission", 1);
            EditorUtility.SetDirty(material);
            var body = avatar.Plain(name, avatar.Panel(name, new Vector3(0, 1, .2f)), avatar.Root.transform, material);
            return (parts == "" ? new[] { "" } : parts.Select(c => "." + c)).Select(c => (body.transform, typeof(MeshRenderer), "material." + property + c, TestAvatar.Still(value))).ToArray();
        }

        [Test]
        public void AWeightlessLayerThatOnlyShowsObjectsGoes()
        {
            var avatar = Avatar();
            Company(avatar);
            var hat = Panel(avatar, "Third", 0);
            Weightless(avatar, "Hide", false, (hat.transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(0)), (hat.transform, typeof(MeshRenderer), "m_Enabled", TestAvatar.Still(0)));

            CollectionAssert.DoesNotContain(Layers(Same(avatar)), "Hide");
        }

        private static void Weightless(TestAvatar avatar, string name, bool writeDefaults, params (Transform, System.Type, string, AnimationCurve)[] curves)
        {
            var state = avatar.Layer(name, 0).stateMachine.AddState(name);
            state.motion = avatar.Clip(name, curves); state.writeDefaultValues = writeDefaults;
        }

        // While VRChat's own Additive layer plays and nothing in Gesture or FX holds values, Unity shows a shape no layer writes at twice its
        // starting value; writing or baking that value would halve it. From the shape's last frame on both look the same.
        [TestCase(40, true, true)]
        [TestCase(100, true, false)]
        [TestCase(40, false, false)]
        [TestCase(40, null, false)] // VRChat's own Gesture.
        public void AShapeVRChatShowsDoubledKeepsItsSize(float rest, bool? gestureWriteDefaults, bool stays)
        {
            var avatar = Avatar();
            SkinnedMeshRenderer face = Face(avatar, "Face", "Blush"), body = Face(avatar, "Body", "Slim");
            face.SetBlendShapeWeight(0, rest); body.SetBlendShapeWeight(0, rest);
            face.sortingOrder = 1; // Unlike the body, so that they stay two.
            avatar.Toggle("Blush", null, Shape(avatar, "Blush on", face, "Blush", rest / 2), writeDefaults: true);
            avatar.Toggle("Slim", null, Shape(avatar, "Slim on", body, "Slim", rest), writeDefaults: true);
            Company(avatar);
            if (gestureWriteDefaults is bool on) Gesture(avatar, on);
            var built = Build(avatar);
            CollectionAssert.Contains(Layers(built), Merged);
            Assert.AreEqual($"layer {stays}, shape {stays}", $"layer {Layers(built).Contains("Blush")}, shape {built.Meshes.Any(m => m.GetBlendShapeIndex("Slim") >= 0)}");
            const string why = "because VRChat shows a blend shape it animates at twice its starting value, and merging would change that";
            if (stays) built.Says(why); else built.DoesNotSay(why);
        }

        private void Gesture(TestAvatar avatar, bool writeDefaults)
        {
            var gesture = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Gesture.controller");
            var fist = gesture.layers[0].stateMachine.AddState("Fist");
            fist.motion = avatar.Clip("Fist", (avatar.Root.transform, typeof(Animator), "LeftHand.Index.1 Stretched", TestAvatar.Still(.3f)));
            fist.writeDefaultValues = writeDefaults;
            Dances.Wear(avatar, VRCAvatarDescriptor.AnimLayerType.Gesture, gesture);
        }

        // Doubled, a shape stops at its last frame; of two shapes in a fixed ratio only one may reach it.
        [TestCase(20, 40, 1)]
        [TestCase(50, 100, 2)]
        [TestCase(100, 50, 2)]
        public void ShapesAtARatioBecomeOneWhileDoublingKeepsIt(float first, float second, int left)
        {
            var avatar = Avatar();
            var body = Face(avatar, "Body", "Arm");
            TestAvatar.AddShape(body.sharedMesh, "Chest", new Vector3(.1f, 0, 0));
            body.SetBlendShapeWeight(0, first); body.SetBlendShapeWeight(1, second);
            AnimationClip Fit(string name, float share) => avatar.Clip(name, new[] { ("Arm", first), ("Chest", second) }
                .Select(s => (body.transform, typeof(SkinnedMeshRenderer), "blendShape." + s.Item1, TestAvatar.Still(s.Item2 * share))).ToArray());
            avatar.Toggle("Coat", null, Fit("Coat", 0), writeDefaults: true);
            avatar.Toggle("Dress", null, Fit("Dress", .5f), writeDefaults: true);
            Gesture(avatar, true);
            var built = Build(avatar);
            Assert.AreEqual(left, built.Meshes.Sum(m => m.blendShapeCount));
            if (left == 2) StringAssert.Contains("VRChat shows a blend shape it animates at twice its starting value", built.Report.Split('\n').Single(l => l.Contains("animated like another")));
        }

        // --- After d4rk ---

        private AnimatorController Late(string name, params (string Layer, float Weight, Motion Motion)[] layers)
        {
            var controller = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/" + name + ".controller");
            foreach (var (layer, weight, motion) in layers)
            {
                controller.AddLayer(layer);
                var all = controller.layers;
                all[all.Length - 1].defaultWeight = weight;
                controller.layers = all;
                var state = controller.layers.Last().stateMachine.AddState(layer);
                state.motion = motion; state.writeDefaultValues = false;
            }
            return controller;
        }

        // An animated parameter belongs to its curve, whatever the layer's weight: the menu cannot set it.
        [Test]
        public void AWeightlessLayerThatHoldsAParameterStays()
        {
            BuildOwnership.Begin();
            var avatar = Avatar();
            var hold = new AnimationClip();
            AnimationUtility.SetEditorCurve(hold, EditorCurveBinding.FloatCurve("", typeof(Animator), "Held"), TestAvatar.Still(1));
            avatar.Asset(hold, "Hold");
            var tree = new BlendTree { name = "Tree", blendParameter = "Held", children = new[] { new ChildMotion { motion = hold, timeScale = 1 } } };
            var controller = Late("Late", ("Hold", 0, hold), ("Hold in a tree", 0, tree), ("Nothing", 0, Ghost(avatar, "Ghost")));
            AssetDatabase.AddObjectToAsset(tree, controller);
            controller.AddParameter("Held", AnimatorControllerParameterType.Float);

            var animator = avatar.Root.GetComponent<Animator>();
            animator.runtimeAnimatorController = controller;
            Assert.IsTrue(animator.IsParameterControlledByCurve("Held"), "Unity frees the parameter at weight 0, so this proves nothing.");

            Assert.AreEqual(1, AnimatorLayerMerger.RemoveInertWeightZeroCommitted(new[] { controller }));
            CollectionAssert.AreEqual(new[] { "Base Layer", "Hold", "Hold in a tree" }, controller.layers.Select(l => l.name));
        }

        // A weight-0 layer writes its stored value to what it binds.
        [Test]
        public void AWeightlessLayerThatRecoloursStaysAfterTheBuild()
        {
            BuildOwnership.Begin();
            var avatar = Avatar();
            var hat = Panel(avatar, "Hat", 0);
            var tint = avatar.Clip("Tint", (hat.transform, typeof(MeshRenderer), "material._Color.r", TestAvatar.Still(1)));
            var controller = Late("Late", ("Tint", 0, tint), ("Show", 0, Shown(avatar, "Show", hat, 1)));

            Assert.AreEqual(1, AnimatorLayerMerger.RemoveInertWeightZeroCommitted(new[] { controller }));
            CollectionAssert.AreEqual(new[] { "Base Layer", "Tint" }, controller.layers.Select(l => l.name));
        }

        // A synced layer keeps its behaviours apart from the states it copies.
        [Test]
        public void ALayerControlOnASyncedLayerIsSeen()
        {
            BuildOwnership.Begin();
            var avatar = Avatar();
            var raised = Late("Raised", ("Raised", 0, Ghost(avatar, "Ghost")));
            var raising = Late("Raising", ("Source", 1, null), ("Copy", 1, null));
            var control = ScriptableObject.CreateInstance<VRCAnimatorLayerControl>();
            AssetDatabase.AddObjectToAsset(control, raising);
            control.layer = 1; control.goalWeight = 1;
            var layers = raising.layers;
            layers[2].syncedLayerIndex = 1;
            layers[2].SetOverrideBehaviours(layers[1].stateMachine.states.Single().state, new StateMachineBehaviour[] { control });
            raising.layers = layers;
            Assert.AreEqual(0, AnimatorLayerMerger.RemoveInertWeightZeroCommitted(new[] { raised }, new[] { raised, raising }));
        }
    }
}
