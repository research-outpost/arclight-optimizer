using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using NUnit.Framework;
using ResearchOutpost.AvatarTextureOptimizer.Editor;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using VRC.SDK3.Avatars.Components;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    // Measured against Unity itself: the same avatar with Write Defaults on in every state, played frame by frame, gives back all that a state leaves
    // out. Both choices have to move like it, except what is kept on purpose.
    internal sealed class WriteDefaultsTests : AvatarTests
    {
        private const float Step = 1 / 30f;

        // alone: only this option changes the animator, so every value can be read where it was.
        private TestAvatar Avatar(bool alone = true)
        {
            var avatar = NewAvatar();
            if (alone) avatar.Settings.optimizeMeshes = avatar.Settings.optimizeAudio = avatar.Settings.optimizeTextures = avatar.Settings.optimizeAnimations = false;
            avatar.Settings.keepMmdShapes = false;
            return avatar;
        }

        // Each beside the last, so none hides another.
        private static MeshRenderer Panel(TestAvatar avatar, string name)
        {
            var panel = avatar.Plain(name, avatar.Panel(name, new Vector3(-.8f + .2f * avatar.Root.GetComponentsInChildren<Renderer>(true).Length, 1, 0), .15f), avatar.Root.transform, avatar.Material(name, avatar.Picture(name)));
            return panel;
        }

        // One value to watch: a panel's height.
        private static AnimationClip Height(TestAvatar avatar, string name, Component target, float value, float? from = null, float seconds = 1) =>
            avatar.Clip(name, (target.transform, typeof(Transform), "m_LocalPosition.y", from == null ? TestAvatar.Still(value) : AnimationCurve.Linear(0, from.Value, seconds, value)));

        // Always plays with Write Defaults off, as in most avatars that mix the two.
        private static void Holder(TestAvatar avatar, string name = "Holder")
        {
            var part = Panel(avatar, name);
            avatar.Toggle(name, Height(avatar, name + " off", part, 0), Height(avatar, name + " on", part, .3f));
        }

        // Same with Write Defaults on; leaves its value out when off.
        private static void Other(TestAvatar avatar) => avatar.Toggle("Other", null, Height(avatar, "Other on", Panel(avatar, "Other"), .3f), writeDefaults: true);

        private static AnimatorStateTransition Go(AnimatorStateTransition t, string parameter, AnimatorConditionMode mode, float duration, float threshold = 0)
        {
            t.hasExitTime = false; t.hasFixedDuration = true; t.duration = duration; t.AddCondition(mode, threshold, parameter); return t;
        }

        private static AnimatorState State(AnimatorControllerLayer layer, string name, Motion motion, bool writeDefaults)
        {
            var state = layer.stateMachine.AddState(name); state.motion = motion; state.writeDefaultValues = writeDefaults; return state;
        }

        // ---- Playing ----

        private sealed class Film
        {
            public readonly List<string> Names = new List<string>();
            public readonly List<object[]> Frames = new List<object[]>();
        }

        // script: what happens at a frame.
        private static Film Play(GameObject root, RuntimeAnimatorController fx, AnimatorController watch, int frames, Action<int, Animator> script)
        {
            var film = new Film();
            var copy = Object.Instantiate(root);
            try
            {
                copy.SetActive(true);
                var animator = copy.GetComponent<Animator>();
                animator.runtimeAnimatorController = fx;
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                animator.Rebind();
                var bindings = watch.animationClips.Distinct().SelectMany(c => AnimationUtility.GetCurveBindings(c).Concat(AnimationUtility.GetObjectReferenceCurveBindings(c))).Distinct()
                    .OrderBy(b => b.path + b.propertyName, StringComparer.Ordinal).ToList();
                film.Names.AddRange(bindings.Select(b => b.path + "." + b.propertyName));
                for (int frame = 0; frame < frames; frame++)
                {
                    script(frame, animator);
                    animator.Update(Step);
                    film.Frames.Add(bindings.Select(b => Read(copy, animator, b)).ToArray());
                }
            }
            finally { Object.DestroyImmediate(copy); }
            return film;
        }

        private static object Read(GameObject root, Animator animator, EditorCurveBinding b)
        {
            if (b.isPPtrCurve) return AnimationUtility.GetObjectReferenceValue(root, b, out var held) && held ? held.name : "nothing";
            if (b.type == typeof(Animator)) return animator.GetFloat(b.propertyName);
            if (b.propertyName.StartsWith("material._Color."))
            {
                var block = new MaterialPropertyBlock();
                var renderer = root.transform.Find(b.path).GetComponent<Renderer>();
                renderer.GetPropertyBlock(block);
                return (block.HasProperty("_Color") ? block.GetColor("_Color") : renderer.sharedMaterial.GetColor("_Color"))["rgba".IndexOf(b.propertyName.Last())];
            }
            if (b.propertyName.StartsWith("localEuler")) return Quaternion.Angle(Quaternion.identity, root.transform.Find(b.path).localRotation);
            Assert.IsTrue(AnimationUtility.GetFloatValue(root, b, out float value), b.propertyName);
            return value;
        }

        // First frame at which a value differs; null when none does.
        private static string Difference(Film a, Film b)
        {
            CollectionAssert.AreEqual(a.Names, b.Names);
            for (int frame = 0; frame < a.Frames.Count; frame++)
                for (int i = 0; i < a.Names.Count; i++)
                    if ((a.Frames[frame][i] is float x ? Mathf.Abs(x - (float)b.Frames[frame][i]) > 1e-3f : !Equals(a.Frames[frame][i], b.Frames[frame][i])))
                        return a.Names[i] + " at frame " + frame + ": " + a.Frames[frame][i] + " and " + b.Frames[frame][i];
            return null;
        }

        private static IEnumerable<AnimatorState> States(AnimatorController fx) => fx.layers.SelectMany(l => ControllerWalk.States(l.stateMachine)).Select(s => s.Item2);

        // Write Defaults on everywhere, as an asset outside the avatar's own.
        private AnimatorController AllOn(TestAvatar avatar)
        {
            AssetDatabase.SaveAssets();
            string folder = Folder + "/Cache", path = folder + "/AllOn" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".controller";
            if (!AssetDatabase.IsValidFolder(folder)) AssetDatabase.CreateFolder(Folder, "Cache");
            AssetDatabase.CopyAsset(AssetDatabase.GetAssetPath(avatar.Fx), path);
            var copy = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
            foreach (var state in States(copy)) state.writeDefaultValues = true;
            return copy;
        }

        private Built Evened(TestAvatar avatar, WriteDefaults choice)
        {
            avatar.Settings.writeDefaults = choice;
            var built = Build(avatar);
            Assert.IsNull(ChangedSources(), "The build changed a source asset.");
            return built;
        }

        // Must move like Unity's own Write Defaults on; the authored one must not, where broken says so.
        private Built MovesLikeAllOn(TestAvatar avatar, WriteDefaults choice, int frames, Action<int, Animator> script, bool broken = true)
        {
            var ideal = Play(avatar.Root, AllOn(avatar), avatar.Fx, frames, script);
            var authored = Play(avatar.Root, avatar.Fx, avatar.Fx, frames, script);
            var built = Evened(avatar, choice);
            var evened = Play(built.Root, built.Fx, avatar.Fx, frames, script);
            Assert.IsNull(Difference(ideal, evened), "Not like Write Defaults on.");
            if (broken) Assert.IsNotNull(Difference(ideal, authored), "The avatar of this test needs no fixing.");
            return built;
        }

        private static readonly WriteDefaults[] Choices = { WriteDefaults.AllOn, WriteDefaults.AllOff };

        // As VRChat does: folding a toggle into a blend tree makes its parameter a float, which SetBool does not reach.
        private static void Set(Animator animator, string name, bool on)
        {
            if (animator.parameters.Single(p => p.name == name).type == AnimatorControllerParameterType.Float) animator.SetFloat(name, on ? 1 : 0);
            else animator.SetBool(name, on);
        }

        // Each name on for 10 frames, off for 10, twice.
        private static Action<int, Animator> Press(params string[] names) => (frame, animator) =>
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (frame % (20 * names.Length) == 20 * i + 1) Set(animator, names[i], true);
                if (frame % (20 * names.Length) == 20 * i + 11) Set(animator, names[i], false);
            }
        };

        // ---- Toggles ----

        // One toggle per kind of value, each leaving it out when off, half of them with Write Defaults on.
        private void Wardrobe(TestAvatar avatar, bool? all = null)
        {
            Panel(avatar, "Hat").gameObject.SetActive(false);
            Transform At(string name) => avatar.Root.transform.Find(name);
            void Toggle(string name, bool on, params (Transform, Type, string, AnimationCurve)[] curves) => avatar.Toggle(name, null, avatar.Clip(name + " on", curves), writeDefaults: all ?? on);
            Toggle("Hat", true, (At("Hat"), typeof(GameObject), "m_IsActive", TestAvatar.Still(1)));
            Panel(avatar, "Cap").enabled = false;
            Toggle("Cap", false, (At("Cap"), typeof(MeshRenderer), "m_Enabled", TestAvatar.Still(1)));
            var mesh = avatar.Panel("Face", new Vector3(0, 1.3f, 0));
            TestAvatar.AddShape(mesh, "Blush", new Vector3(0, .1f, 0));
            var face = avatar.Skinned("Face", mesh, avatar.Head, avatar.Material("Face", avatar.Picture("Face")));
            face.SetBlendShapeWeight(0, 20);
            Toggle("Blush", false, (face.transform, typeof(SkinnedMeshRenderer), "blendShape.Blush", TestAvatar.Still(80)));
            var paint = Panel(avatar, "Paint");
            Toggle("Paint", true, "rgba".Select(c => (paint.transform, typeof(MeshRenderer), "material._Color." + c, TestAvatar.Still(c == 'g' ? .1f : 1))).ToArray());
            var arm = Panel(avatar, "Arm").transform;
            arm.localEulerAngles = new Vector3(0, 30, 0);
            Toggle("Arm", true, "xyz".Select(c => (arm, typeof(Transform), "localEulerAnglesRaw." + c, TestAvatar.Still(c == 'y' ? 70 : 0))).ToArray());
            var skin = Panel(avatar, "Skin");
            var clip = avatar.Clip("Skin on");
            AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("Skin", typeof(MeshRenderer), "m_Materials.Array.data[0]"),
                new[] { new ObjectReferenceKeyframe { time = 0, value = avatar.Material("Tan", avatar.Picture("Tan")) } });
            avatar.Toggle("Skin", null, clip, writeDefaults: all ?? false);
        }

        private static readonly string[] Worn = { "Hat", "Cap", "Blush", "Paint", "Arm", "Skin" };

        [TestCaseSource(nameof(Choices))]
        public void ToggleThatLeavesItsValueOutGoesBack(WriteDefaults choice)
        {
            var avatar = Avatar();
            Wardrobe(avatar);
            Holder(avatar);
            var film = Play(avatar.Root, AllOn(avatar), avatar.Fx, 300, Press(Worn));
            foreach (int i in Enumerable.Range(0, film.Names.Count).Where(i => !film.Names[i].StartsWith("Holder") && !film.Names[i].EndsWith("._Color.r") && !film.Names[i].EndsWith(".a") && !film.Names[i].EndsWith(".b")))
                Assert.Greater(film.Frames.Select(f => f[i]).Distinct().Count(), 1, film.Names[i] + " never changes, so this test would not see it stick.");
            var built = MovesLikeAllOn(avatar, choice, 300, Press(Worn));
            Assert.IsTrue(States(built.Fx).All(s => s.writeDefaultValues == (choice == WriteDefaults.AllOn)));
            built.Says("Turned Write Defaults " + (choice == WriteDefaults.AllOn ? "on" : "off") + " for ");
            Assert.AreEqual(choice == WriteDefaults.AllOff, States(built.Fx).Any(s => s.name == "Starting values"), "Unity gives the values back itself with All On.");
        }

        // The whole build with every other pass, seen from the outside.
        [TestCaseSource(nameof(Choices))]
        public void AnEvenedAvatarLooksLikeOneMadeEven(WriteDefaults choice)
        {
            var avatar = Avatar(alone: false);
            Wardrobe(avatar, all: true);
            Holder(avatar);
            var layers = avatar.Fx.layers;
            foreach (var state in States(avatar.Fx)) state.writeDefaultValues = true;
            var even = Build(avatar, arclight: false);
            var expected = even.Observe();
            Object.DestroyImmediate(even.Root);
            foreach (var layer in layers.Where((l, i) => i % 2 == 0)) foreach (var (_, state) in ControllerWalk.States(layer.stateMachine)) state.writeDefaultValues = false;
            AssetDatabase.SaveAssets();
            avatar.Settings.writeDefaults = choice;
            var built = Build(avatar);
            Assert.IsNull(expected.DifferenceTo(built.Observe(), 2e-6f, 6, 6, 184, null));
        }

        // ---- Weights ----

        [Test]
        public void ALayerAtAnyWeightMixesWithTheStartingValue([ValueSource(nameof(Choices))] WriteDefaults choice, [Values(0, .4f, 1)] float weight, [Values(false, true)] bool changes, [Values(false, true)] bool on)
        {
            var avatar = Avatar();
            var kite = Panel(avatar, "Kite");
            kite.transform.localPosition = new Vector3(0, .1f, 0);
            avatar.Parameter("Kite");
            var layer = avatar.Layer("Kite", weight);
            State(layer, "Flies", Height(avatar, "Flies", kite, .5f), on);
            State(layer, "Idle", null, on);
            Go(layer.stateMachine.states[0].state.AddTransition(layer.stateMachine.states[1].state), "Kite", AnimatorConditionMode.If, 0);
            Go(layer.stateMachine.states[1].state.AddTransition(layer.stateMachine.states[0].state), "Kite", AnimatorConditionMode.IfNot, 0);
            Holder(avatar);
            Other(avatar);
            var press = Press("Kite", "Holder");
            if (changes)
            {
                var control = layer.stateMachine.states[0].state.AddStateMachineBehaviour<VRCAnimatorLayerControl>();
                control.playable = VRC.SDKBase.VRC_AnimatorLayerControl.BlendableLayer.FX; control.layer = 1; control.goalWeight = 1;
            }
            MovesLikeAllOn(avatar, choice, 160, (frame, animator) =>
            {
                press(frame, animator);
                if (changes) animator.SetLayerWeight(animator.GetLayerIndex("Kite"), Mathf.PingPong(frame * .07f, 1));
            }, broken: false);
        }

        // A Layer Control turns the layer off, at once or slowly. Its last value stayed while another layer held it; now it goes back, also after
        // folding, which keeps a layer that holds values for just that case (AnimatorLayerMerger).
        [Test]
        public void WhatALayerLeavesWhenItIsTurnedOffGoesBack([ValueSource(nameof(Choices))] WriteDefaults choice, [Values(false, true)] bool on, [Values(0, .3f)] float fade)
        {
            var avatar = Avatar();
            avatar.Settings.optimizeMeshes = true;
            var kite = Panel(avatar, "Kite");
            State(avatar.Layer("Kite"), "Flies", Height(avatar, "Flies", kite, .5f, .4f), on);
            var control = State(avatar.Layer("Control"), "Turns it off", null, true).AddStateMachineBehaviour<VRCAnimatorLayerControl>();
            control.playable = VRC.SDKBase.VRC_AnimatorLayerControl.BlendableLayer.FX; control.layer = 1; control.goalWeight = 0; control.blendDuration = fade;
            foreach (string name in new[] { "Hat", "Bag", "Cap" }) Holder(avatar, name);
            Other(avatar);
            var press = Press("Hat", "Other", "Cap");
            var built = MovesLikeAllOn(avatar, choice, 100, (frame, animator) =>
            {
                press(frame, animator);
                if (frame >= 20) animator.SetLayerWeight(animator.GetLayerIndex("Kite"), fade == 0 ? 0 : Mathf.Clamp01(1 - (frame - 19) * Step / fade));
            });
            if (choice == WriteDefaults.AllOn) Assert.Less(built.Fx.layers.Length, avatar.Fx.layers.Length, "Nothing folded, so this test proves less than it says.");
        }

        // ---- Transitions ----

        // Any State and Exit, each blending, and an exit time counting the length of a state without a clip. lowest: in the layer that takes the
        // starting values.
        [Test]
        public void BlendingTransitionsStayTheSame([ValueSource(nameof(Choices))] WriteDefaults choice, [Values(false, true)] bool on, [Values(false, true)] bool lowest)
        {
            var avatar = Avatar();
            var kite = Panel(avatar, "Kite");
            var tail = Panel(avatar, "Tail");
            avatar.Parameter("Up"); avatar.Parameter("Out");
            var layer = lowest ? avatar.Fx.layers[0] : avatar.Layer("Kite");
            foreach (var old in layer.stateMachine.states) layer.stateMachine.RemoveState(old.state);
            // Unity does not blend out of a clipless state in the lowest layer; with the starting values it has a clip.
            var idle = State(layer, "Idle", lowest ? avatar.Clip("Idle") : null, on);
            var wait = State(layer, "Wait", lowest ? avatar.Clip("Wait") : null, on);
            var flies = State(layer, "Flies", Height(avatar, "Flies", kite, .6f, 0), on);
            var hangs = State(layer, "Hangs", Height(avatar, "Hangs", tail, .4f), on);
            layer.stateMachine.defaultState = idle;
            var any = Go(layer.stateMachine.AddAnyStateTransition(flies), "Up", AnimatorConditionMode.If, .3f);
            any.canTransitionToSelf = false;
            Go(flies.AddTransition(hangs), "Up", AnimatorConditionMode.IfNot, .25f);
            Go(hangs.AddExitTransition(), "Out", AnimatorConditionMode.If, .2f);
            var after = idle.AddTransition(wait); after.hasExitTime = true; after.exitTime = .8f; after.duration = .5f; after.hasFixedDuration = false;
            var back = wait.AddTransition(hangs); back.hasExitTime = true; back.exitTime = 1; back.duration = .1f; back.hasFixedDuration = true;
            Other(avatar);
            Holder(avatar);
            var press = Press("Up", "Out", "Other", "Holder");
            MovesLikeAllOn(avatar, choice, 400, (frame, animator) => { if (frame >= 100) press(frame - 100, animator); });
        }

        // The one known difference: a blend out of a clipless state in the lowest layer. It ends the same.
        [Test]
        public void TheLowestLayerBlendsOutOfAStateWithoutAClip()
        {
            var avatar = Avatar();
            var kite = Panel(avatar, "Kite");
            avatar.Parameter("Up");
            var layer = avatar.Fx.layers[0];
            foreach (var old in layer.stateMachine.states) layer.stateMachine.RemoveState(old.state);
            var idle = State(layer, "Idle", null, true);
            var flies = State(layer, "Flies", Height(avatar, "Flies", kite, .5f), true);
            layer.stateMachine.defaultState = idle;
            Go(idle.AddTransition(flies), "Up", AnimatorConditionMode.If, .2f);
            Go(flies.AddTransition(idle), "Up", AnimatorConditionMode.IfNot, .2f);
            Holder(avatar);
            Action<int, Animator> script = (frame, animator) => animator.SetBool("Up", frame / 20 % 2 == 1);
            var ideal = Play(avatar.Root, AllOn(avatar), avatar.Fx, 120, script);
            var built = Evened(avatar, WriteDefaults.AllOff);
            var evened = Play(built.Root, built.Fx, avatar.Fx, 120, script);
            int i = ideal.Names.FindIndex(n => n.StartsWith("Kite"));
            var differ = Enumerable.Range(0, 120).Where(f => Mathf.Abs((float)ideal.Frames[f][i] - (float)evened.Frames[f][i]) > 1e-3f).ToList();
            Assert.IsTrue(differ.All(f => f >= 20 && f % 20 < 7), string.Join(", ", differ));
        }

        // ---- Blend trees ----

        private static BlendTree Tree(TestAvatar avatar, string name, BlendTreeType type, string parameter, params (Motion Motion, float At)[] children)
        {
            var tree = avatar.Asset(new BlendTree { blendType = type, blendParameter = parameter, useAutomaticThresholds = false }, name);
            tree.children = children.Select(c => new ChildMotion { motion = c.Motion, threshold = c.At, timeScale = 1, directBlendParameter = parameter }).ToArray();
            return tree;
        }

        [Test]
        public void BlendTreesStayTheSame([ValueSource(nameof(Choices))] WriteDefaults choice, [Values("slider", "one side leaves it out", "direct")] string kind, [Values(false, true)] bool on)
        {
            var avatar = Avatar();
            var kite = Panel(avatar, "Kite"); var tail = Panel(avatar, "Tail");
            tail.transform.localPosition = new Vector3(0, .05f, 0);
            avatar.Parameter("Wind", AnimatorControllerParameterType.Float);
            avatar.Parameter("Kite");
            var up = Height(avatar, "Up", kite, .5f);
            var tree = kind == "direct" ? Tree(avatar, "Tree", BlendTreeType.Direct, "Wind", (up, 0), (Height(avatar, "Tail up", tail, .3f), 0)) :
                Tree(avatar, "Tree", BlendTreeType.Simple1D, "Wind", (kind == "slider" ? Height(avatar, "Down", kite, .1f) : Height(avatar, "Tail up", tail, .3f), 0), (up, 1));
            var layer = avatar.Layer("Kite");
            State(layer, "Idle", null, on || kind == "direct"); State(layer, "Blows", tree, on || kind == "direct");
            var states = layer.stateMachine.states.Select(s => s.state).ToArray();
            Go(states[0].AddTransition(states[1]), "Kite", AnimatorConditionMode.If, .2f);
            Go(states[1].AddTransition(states[0]), "Kite", AnimatorConditionMode.IfNot, .2f);
            Other(avatar);
            Holder(avatar);
            var press = Press("Kite", "Other", "Holder");
            var built = MovesLikeAllOn(avatar, choice, 240, (frame, animator) => { press(frame, animator); animator.SetFloat("Wind", Mathf.PingPong(frame * .083f, 1)); }, broken: false);
            if (kind == "direct") Assert.IsTrue(States(built.Fx).Where(s => s.name == "Blows").All(s => s.writeDefaultValues), "A Direct tree adds up without Write Defaults.");
        }

        // ---- One value, two layers ----

        [Test]
        public void ALowerLayerShowsWhereTheUpperLeavesOut([ValueSource(nameof(Choices))] WriteDefaults choice, [Values(false, true)] bool lower, [Values(false, true)] bool upper, [Values(0, .2f)] float blend)
        {
            var avatar = Avatar();
            var kite = Panel(avatar, "Kite");
            foreach (var (name, height, on) in new[] { ("Low", .2f, lower), ("High", .5f, upper) })
            {
                var layer = avatar.Toggle(name, null, Height(avatar, name + " on", kite, height), writeDefaults: on);
                foreach (var t in layer.stateMachine.states.SelectMany(s => s.state.transitions)) t.duration = blend;
            }
            Holder(avatar);
            Other(avatar);
            MovesLikeAllOn(avatar, choice, 240, (frame, animator) =>
            {
                animator.SetBool("Low", frame / 25 % 2 == 1); animator.SetBool("High", frame / 40 % 2 == 1); animator.SetBool("Holder", frame / 90 % 2 == 1);
            });
        }

        [TestCaseSource(nameof(Choices))]
        public void AnAdditiveLayerDoesNotPileUp(WriteDefaults choice)
        {
            var avatar = Avatar();
            var kite = Panel(avatar, "Kite");
            avatar.Toggle("Low", null, Height(avatar, "Low on", kite, .2f), writeDefaults: true);
            avatar.Toggle("Add", null, Height(avatar, "Add on", kite, .4f, 0, .5f), writeDefaults: true);
            var layers = avatar.Fx.layers; layers[layers.Length - 1].blendingMode = AnimatorLayerBlendingMode.Additive; avatar.Fx.layers = layers;
            Holder(avatar);
            var built = MovesLikeAllOn(avatar, choice, 240, Press("Low", "Add", "Holder"));
            Assert.IsTrue(ControllerWalk.States(built.Fx.layers.Single(l => l.name == "Add").stateMachine).All(s => s.Item2.writeDefaultValues));
        }

        // With Write Defaults off, a Direct tree and an additive layer add to their own last value every frame. All On ends that.
        [TestCase(false)]
        [TestCase(true)]
        public void WhatPilesUpWithWriteDefaultsOffStopsWithAllOn(bool additive)
        {
            var avatar = Avatar();
            avatar.Parameter("Wind", AnimatorControllerParameterType.Float, .5f);
            var up = Height(avatar, "Up", Panel(avatar, "Kite"), .4f, additive ? 0 : (float?)null, .5f);
            Holder(avatar);
            State(avatar.Layer("Piles"), "Piles", additive ? (Motion)up : Tree(avatar, "Tree", BlendTreeType.Direct, "Wind", (up, 0)), false);
            var layers = avatar.Fx.layers; if (additive) layers[2].blendingMode = AnimatorLayerBlendingMode.Additive; avatar.Fx.layers = layers;
            Other(avatar);
            var built = MovesLikeAllOn(avatar, WriteDefaults.AllOn, 60, Press("Other"));
            Assert.IsTrue(States(built.Fx).All(s => s.writeDefaultValues));
        }

        // Nothing held a value here, and now every layer does, also those below the additive one. It adds to its own last value every frame unless
        // the starting value is written below it, impossible where another animator moves the same thing.
        [TestCase(false)]
        [TestCase(true)]
        public void AllOffPutsNoHeldValueBelowAnAdditiveLayer(bool shared)
        {
            var avatar = Avatar();
            Other(avatar);
            var kite = Panel(avatar, "Kite");
            State(avatar.Layer("Add"), "Add", Height(avatar, "Add", kite, .4f, 0, .5f), true);
            var layers = avatar.Fx.layers; layers[layers.Length - 1].blendingMode = AnimatorLayerBlendingMode.Additive; avatar.Fx.layers = layers;
            if (shared) Gesture(avatar, Height(avatar, "Up", kite, .3f));
            var built = MovesLikeAllOn(avatar, WriteDefaults.AllOff, 120, Press("Other"), broken: false);
            Assert.AreEqual(shared, States(built.Fx).All(s => s.writeDefaultValues));
            if (shared) built.Says("another animator of this avatar moves it too");
        }

        // ---- What used to stay ----

        // A rest between the buttons keeps what was pressed last, whether or not one of them is the starting value.
        [Test]
        public void ButtonsGoBackAndAreNamed([ValueSource(nameof(Choices))] WriteDefaults choice, [Values(false, true)] bool emptyClip, [Values(0, .2f)] float dark)
        {
            var avatar = Avatar();
            var lamp = Panel(avatar, "Lamp");
            avatar.Parameter("Lit"); avatar.Parameter("Dark");
            var layer = avatar.Layer("Lamp");
            var rest = State(layer, "Rest", emptyClip ? avatar.Clip("Rest") : null, false);
            foreach (var (name, height) in new[] { ("Lit", .5f), ("Dark", dark) })
            {
                var state = State(layer, name, Height(avatar, name, lamp, height), false);
                Go(rest.AddTransition(state), name, AnimatorConditionMode.If, 0);
                Go(state.AddTransition(rest), name, AnimatorConditionMode.IfNot, 0);
            }
            Other(avatar);
            Holder(avatar);
            var built = MovesLikeAllOn(avatar, choice, 320, Press("Lit", "Other", "Dark", "Holder"));
            built.Says("Try the toggles of this layer: Lamp.");
        }

        // One state per hand gesture, of which only the first sets everything.
        [TestCaseSource(nameof(Choices))]
        public void GesturesThatStickGoBack(WriteDefaults choice)
        {
            var avatar = Avatar();
            var smile = Panel(avatar, "Smile"); var angry = Panel(avatar, "Angry");
            avatar.Parameter("Hand", AnimatorControllerParameterType.Int);
            var layer = avatar.Layer("Hand");
            var idle = avatar.Clip("Idle", new[] { smile, angry }.Select(p => (p.transform, typeof(Transform), "m_LocalPosition.y", TestAvatar.Still(0))).ToArray());
            var states = new[] { State(layer, "Idle", idle, false), State(layer, "Fist", Height(avatar, "Fist", smile, .5f), false), State(layer, "Point", Height(avatar, "Point", angry, .5f), false) };
            for (int i = 0; i < 3; i++) Go(layer.stateMachine.AddAnyStateTransition(states[i]), "Hand", AnimatorConditionMode.Equals, 0, i).canTransitionToSelf = false;
            Other(avatar);
            MovesLikeAllOn(avatar, choice, 60, (frame, animator) => animator.SetInteger("Hand", new[] { 0, 1, 2, 0, 2, 1 }[frame / 10])).Says("this layer: Hand.");
        }

        [Test]
        public void TheReportCountsTheLayersItDoesNotName()
        {
            var avatar = Avatar();
            for (int i = 1; i <= 14; i++) avatar.Toggle("Hat " + i, null, Height(avatar, "Hat on " + i, Panel(avatar, "Hat " + i), .3f), writeDefaults: false);
            Evened(avatar, WriteDefaults.AllOn).Says("Hat 11, Hat 12 and 2 more.");
        }

        // A toggle that only sets, and a preset that only sets back.
        [TestCaseSource(nameof(Choices))]
        public void AToggleAndAPresetThatStickGoBack(WriteDefaults choice)
        {
            var avatar = Avatar();
            var hat = Panel(avatar, "Hat");
            avatar.Toggle("Hat", null, Height(avatar, "Hat on", hat, .5f));
            avatar.Toggle("Strip", null, Height(avatar, "Strip on", hat, 0));
            Holder(avatar); Other(avatar);
            var built = MovesLikeAllOn(avatar, choice, 80, Press("Hat", "Strip"));
            Assert.IsTrue(States(built.Fx).All(s => s.writeDefaultValues == (choice == WriteDefaults.AllOn)));
            built.Says("these layers: Hat, Strip.");
        }

        // Nothing is mixed, but everything that leaves its value out sticks.
        [TestCaseSource(nameof(Choices))]
        public void AnAvatarWithWriteDefaultsOffEverywhereGoesBackToo(WriteDefaults choice)
        {
            var avatar = Avatar();
            Wardrobe(avatar, all: false);
            Holder(avatar);
            foreach (var state in States(avatar.Fx)) state.writeDefaultValues = false;
            MovesLikeAllOn(avatar, choice, 300, Press(Worn));
        }

        // ---- Animator parameters ----

        // A clip can animate a parameter of the animator, and a layer then reads it. Where a state leaves it out, it is a memory: All Off
        // keeps it, and All On would lose it. kind: "Memory" does, "Smooth" writes it all the time, and so does "Sum", whose Direct tree
        // does not add a parameter up from frame to frame.
        [Test]
        public void AParameterThatRemembersIsNotLost([ValueSource(nameof(Choices))] WriteDefaults choice, [Values("Smooth", "Memory", "Sum")] string kind)
        {
            var avatar = Avatar();
            var animator = avatar.Root.GetComponent<Animator>().transform;
            var kite = Panel(avatar, "Kite");
            avatar.Parameter("Wind", AnimatorControllerParameterType.Float);
            avatar.Parameter(kind, AnimatorControllerParameterType.Float, .3f, expression: false);
            avatar.Parameter("Store");
            AnimationClip Sets(float value) => avatar.Clip(kind + " " + value, (animator, typeof(Animator), kind, TestAvatar.Still(value)));
            BlendTree Between(string name, string by) => Tree(avatar, name, BlendTreeType.Simple1D, by, (Sets(0), 0), (Sets(1), 1));
            var layer = avatar.Layer(kind + " layer");
            if (kind == "Smooth")
            {
                avatar.Parameter("Rate", AnimatorControllerParameterType.Float, .8f, expression: false);
                State(layer, "Smoothing", Tree(avatar, "Smoothing", BlendTreeType.Simple1D, "Rate", (Between("New", "Wind"), 0), (Between("Old", "Smooth"), 1)), false);
            }
            else if (kind == "Sum")
            {
                avatar.Parameter("One", AnimatorControllerParameterType.Float, 1, expression: false);
                State(layer, "Sums", Tree(avatar, "Sums", BlendTreeType.Direct, "One", (Sets(.4f), 0), (Sets(.2f), 0)), false);
            }
            else
            {
                var rest = State(layer, "Rest", avatar.Clip("Rest"), false);
                var stores = State(layer, "Stores", Sets(.7f), false);
                Go(rest.AddTransition(stores), "Store", AnimatorConditionMode.If, 0);
                Go(stores.AddTransition(rest), "Store", AnimatorConditionMode.IfNot, 0);
            }
            State(avatar.Layer("Kite"), "Kite", Tree(avatar, "Height", BlendTreeType.Simple1D, kind, (Height(avatar, "Down", kite, 0), 0), (Height(avatar, "Up", kite, .5f), 1)), true);
            Other(avatar);
            var press = Press("Store", "Other");
            Action<int, Animator> script = (frame, a) => { press(frame, a); a.SetFloat("Wind", frame / 50 % 2); };
            var authored = Play(avatar.Root, avatar.Fx, avatar.Fx, 160, script);
            var built = Evened(avatar, choice);
            var evened = Play(built.Root, built.Fx, avatar.Fx, 160, script);
            foreach (string name in new[] { "." + kind, "Kite.m_LocalPosition.y" })
            {
                int i = authored.Names.IndexOf(name);
                if (kind != "Sum") Assert.Greater(authored.Frames.Select(f => f[i]).Distinct().Count(), 1, name + " never changes.");
                CollectionAssert.AreEqual(authored.Frames.Select(f => (float)f[i]), evened.Frames.Select(f => (float)f[i]), Comparer<float>.Create((x, y) => Mathf.Abs(x - y) < 1e-3f ? 0 : x.CompareTo(y)), name);
            }
            bool refused = choice == WriteDefaults.AllOn && kind == "Memory";
            if (refused) built.Says("The Write Defaults option changed nothing. The FX layer " + kind + " layer needs Write Defaults off to remember the animator parameter " + kind + ".");
            var other = ControllerWalk.States(built.Fx.layers.Single(l => l.name == "Other").stateMachine).Select(s => s.Item2.writeDefaultValues).ToList();
            Assert.IsTrue(other.All(o => o == (choice == WriteDefaults.AllOn)));
            if (refused) CollectionAssert.AreEqual(States(avatar.Fx).Select(s => s.writeDefaultValues), States(built.Fx).Select(s => s.writeDefaultValues));
        }

        // Always sets the parameter, but a Layer Control turns it off, and the value stays while another layer holds.
        [Test]
        public void AParameterOfALayerThatIsTurnedOffIsNotLost([ValueSource(nameof(Choices))] WriteDefaults choice)
        {
            var avatar = Avatar();
            var animator = avatar.Root.GetComponent<Animator>().transform;
            avatar.Parameter("Memory", AnimatorControllerParameterType.Float, expression: false);
            State(avatar.Layer("Stores"), "Stores", avatar.Clip("Stores", (animator, typeof(Animator), "Memory", TestAvatar.Still(.7f))), false);
            var control = State(avatar.Layer("Control"), "Turns it off", null, true).AddStateMachineBehaviour<VRCAnimatorLayerControl>();
            control.playable = VRC.SDKBase.VRC_AnimatorLayerControl.BlendableLayer.FX; control.layer = 1; control.goalWeight = 0;
            var kite = Panel(avatar, "Kite");
            State(avatar.Layer("Kite"), "Kite", Tree(avatar, "Height", BlendTreeType.Simple1D, "Memory", (Height(avatar, "Down", kite, 0), 0), (Height(avatar, "Up", kite, .5f), 1)), true);
            Holder(avatar); Other(avatar);
            var press = Press("Holder", "Other");
            Action<int, Animator> script = (frame, a) => { press(frame, a); if (frame == 20) a.SetLayerWeight(1, 0); };
            var authored = Play(avatar.Root, avatar.Fx, avatar.Fx, 60, script);
            Assert.AreEqual(.35f, (float)authored.Frames[59][authored.Names.IndexOf("Kite.m_LocalPosition.y")], .001f, "The value does not stay on this avatar.");
            if (choice == WriteDefaults.AllOn) { Refuses(avatar, choice, "The FX layer Stores needs Write Defaults off to remember the animator parameter Memory."); return; }
            var built = Evened(avatar, choice);
            var evened = Play(built.Root, built.Fx, avatar.Fx, 60, script);
            foreach (string name in new[] { ".Memory", "Kite.m_LocalPosition.y" }) Assert.AreEqual((float)authored.Frames[59][authored.Names.IndexOf(name)], (float)evened.Frames[59][evened.Names.IndexOf(name)], .001f, name);
            Assert.IsTrue(States(built.Fx).All(s => !s.writeDefaultValues));
            Assert.IsFalse(ControllerWalk.States(built.Fx.layers[0].stateMachine).SelectMany(s => AnimationUtility.GetCurveBindings((AnimationClip)s.Item2.motion)).Any(b => b.propertyName == "Memory"), "The lowest layer writes what is remembered.");
        }

        // Only a control that lowers the weight, from the layer's own or what another control raised it to, leaves the parameter behind.
        [TestCase(1, false, 1)]
        [TestCase(0, false, 1)]
        [TestCase(1, true, 1, .5f)]
        [TestCase(0, true, 1, 0)]
        public void AControlThatNeverLowersALayerIsNoReason(float weight, bool refuses, params float[] goals)
        {
            var avatar = Avatar();
            var animator = avatar.Root.GetComponent<Animator>().transform;
            avatar.Parameter("Memory", AnimatorControllerParameterType.Float, expression: false);
            State(avatar.Layer("Stores", weight), "Stores", avatar.Clip("Stores", (animator, typeof(Animator), "Memory", TestAvatar.Still(.7f))), false);
            var state = State(avatar.Layer("Control"), "Sets the weight", null, true);
            foreach (float goal in goals)
            {
                var control = state.AddStateMachineBehaviour<VRCAnimatorLayerControl>();
                control.playable = VRC.SDKBase.VRC_AnimatorLayerControl.BlendableLayer.FX; control.layer = 1; control.goalWeight = goal;
            }
            var kite = Panel(avatar, "Kite");
            State(avatar.Layer("Kite"), "Kite", Tree(avatar, "Height", BlendTreeType.Simple1D, "Memory", (Height(avatar, "Down", kite, 0), 0), (Height(avatar, "Up", kite, .5f), 1)), true);
            if (refuses) Refuses(avatar, WriteDefaults.AllOn, "The FX layer Stores needs Write Defaults off to remember the animator parameter Memory.");
            else Assert.IsTrue(States(Evened(avatar, WriteDefaults.AllOn).Fx).All(s => s.writeDefaultValues));
        }

        // Another layer leaves the remembered parameter out with Write Defaults on: it goes back there, impossible with All Off.
        [Test]
        public void AllOffStaysAwayWhereAParameterIsRememberedAndGivenBack()
        {
            var avatar = Avatar();
            var animator = avatar.Root.GetComponent<Animator>().transform;
            avatar.Parameter("Memory", AnimatorControllerParameterType.Float, expression: false);
            AnimationClip Sets(float value) => avatar.Clip("Memory " + value, (animator, typeof(Animator), "Memory", TestAvatar.Still(value)));
            avatar.Toggle("Stores", null, Sets(.7f), writeDefaults: false);
            avatar.Toggle("Shows", null, Sets(.2f), writeDefaults: true);
            var kite = Panel(avatar, "Kite");
            State(avatar.Layer("Kite"), "Kite", Tree(avatar, "Height", BlendTreeType.Simple1D, "Memory", (Height(avatar, "Down", kite, 0), 0), (Height(avatar, "Up", kite, .5f), 1)), true);
            Refuses(avatar, WriteDefaults.AllOff, "Memory would stay as it was last set, because another layer remembers it");
        }

        private void Refuses(TestAvatar avatar, WriteDefaults choice, string why)
        {
            string without = Content(Evened(avatar, WriteDefaults.LeaveAsIs).Fx);
            var built = Evened(avatar, choice);
            Assert.AreEqual(without, Content(built.Fx));
            built.Says("The Write Defaults option changed nothing. ");
            built.Says(why);
        }

        // Fingers that FX moves, because its first layer's mask lets them through. In a state that leaves one out they would take the default pose.
        [Test]
        public void FingersThatFxMovesAreLeftAlone([ValueSource(nameof(Choices))] WriteDefaults choice, [Values(false, true)] bool lets, [Values(false, true)] bool leaves)
        {
            var avatar = Avatar();
            avatar.Humanoid();
            var animator = avatar.Root.GetComponent<Animator>().transform;
            AnimationClip Bends(string name, params string[] fingers) => avatar.Clip(name, fingers.Select(f => (animator, typeof(Animator), f, TestAvatar.Still(.5f))).ToArray());
            avatar.Toggle("Point", leaves ? Bends("Rest", "LeftHand.Index.1 Stretched") : Bends("Rest", "LeftHand.Index.1 Stretched", "LeftHand.Thumb.1 Stretched"), Bends("Point", "LeftHand.Index.1 Stretched", "LeftHand.Thumb.1 Stretched"), writeDefaults: choice == WriteDefaults.AllOff);
            foreach (bool on in new[] { true, false }) // No positions, which a mask can filter too.
            {
                var part = Panel(avatar, "Part " + on); part.gameObject.SetActive(false);
                avatar.Toggle("Part " + on, null, avatar.Clip("Part " + on, (part.transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(1))), writeDefaults: on);
            }
            var mask = new AvatarMask();
            for (var part = AvatarMaskBodyPart.Root; part < AvatarMaskBodyPart.LastBodyPart; part++) mask.SetHumanoidBodyPartActive(part, lets && part == AvatarMaskBodyPart.LeftFingers);
            var layers = avatar.Fx.layers; layers[0].avatarMask = avatar.Asset(mask, "Mask"); avatar.Fx.layers = layers;
            if (lets && leaves) { Refuses(avatar, choice, "The FX layer Point animates the body"); return; }
            Assert.IsTrue(States(Evened(avatar, choice).Fx).All(s => s.writeDefaultValues == (choice == WriteDefaults.AllOn)));
        }

        private static AvatarMask Everything(TestAvatar avatar)
        {
            var mask = avatar.Asset(new AvatarMask(), "Everything");
            var layers = avatar.Fx.layers; layers[0].avatarMask = mask; avatar.Fx.layers = layers;
            return mask;
        }

        // Body position and hand and foot goals are poses too, not parameters that are gone.
        [Test]
        public void RootAndGoalCurvesArePoses([Values("RootT.x", "RootQ.x", "LeftFootT.y", "LeftHandQ.x")] string curve)
        {
            var avatar = Avatar();
            avatar.Humanoid();
            avatar.Toggle("Pose", avatar.Clip("Rest"), avatar.Clip("Pose", (avatar.Root.transform, typeof(Animator), curve, TestAvatar.Still(.3f))), writeDefaults: false);
            Holder(avatar);
            Everything(avatar);
            Refuses(avatar, WriteDefaults.AllOn, "The FX layer Pose animates the body");
        }

        // Unity holds no pose for another layer, so one whose layer already has the chosen setting is not at stake, nor is a curve of a parameter
        // that is gone. "covered": a clipless state in a layer above, with Write Defaults off, shows the default pose instead, which ends either way.
        // But a clipless state holds its own layer's pose while Write Defaults is off, and All Off gives it a clip.
        [TestCase("set already", WriteDefaults.AllOn, true)]
        [TestCase("set already", WriteDefaults.AllOff, true)]
        [TestCase("gone", WriteDefaults.AllOn, true)]
        [TestCase("gone", WriteDefaults.AllOff, true)]
        [TestCase("covered", WriteDefaults.AllOn, true)]
        [TestCase("no clip", WriteDefaults.AllOff, false)]
        public void APoseThatIsNotAtStakeDoesNotStopIt(string what, WriteDefaults choice, bool runs)
        {
            var avatar = Avatar();
            avatar.Humanoid();
            bool on = choice == WriteDefaults.AllOn, other = what == "gone" ? !on : on;
            avatar.Toggle("Nod", what == "no clip" ? null : avatar.Clip("Rest"), avatar.Clip("Nod", (avatar.Root.transform, typeof(Animator), what == "gone" ? "GoneParameter" : "Head Nod Down-Up", TestAvatar.Still(.8f))), writeDefaults: other);
            var part = Panel(avatar, "Part"); part.gameObject.SetActive(false); // No position, which a mask can filter too.
            avatar.Toggle("Part", what == "covered" ? null : avatar.Clip("Part rest"), avatar.Clip("Part", (part.transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(1))), writeDefaults: !on);
            Holder(avatar);
            Everything(avatar);
            if (!runs) { Refuses(avatar, choice, "The FX layer Nod animates the body"); return; }
            var before = Nodded(avatar.Root, avatar.Fx);
            if (what == "set already") Assert.Greater(Quaternion.Angle(before.During, before.After), 10, "The head does not turn.");
            var built = Evened(avatar, choice);
            Assert.IsTrue(States(built.Fx).All(s => s.writeDefaultValues == on));
            var after = Nodded(built.Root, built.Fx);
            if (what == "covered") { Assert.Less(Quaternion.Angle(before.During, before.After), .1f); Assert.Greater(Quaternion.Angle(after.During, after.After), 10); }
            else Assert.Less(Quaternion.Angle(before.During, after.During), .1f);
            Assert.Less(Quaternion.Angle(before.After, after.After), .1f);
        }

        // The head's rotation while Nod is on, and after.
        private static (Quaternion During, Quaternion After) Nodded(GameObject root, RuntimeAnimatorController fx)
        {
            var copy = Object.Instantiate(root);
            try
            {
                copy.SetActive(true);
                var animator = copy.GetComponent<Animator>();
                animator.runtimeAnimatorController = fx; animator.cullingMode = AnimatorCullingMode.AlwaysAnimate; animator.Rebind();
                var head = animator.GetBoneTransform(HumanBodyBones.Head);
                Quaternion Now(bool on) { animator.SetBool("Nod", on); for (int frame = 0; frame < 10; frame++) animator.Update(Step); return head.localRotation; }
                return (Now(true), Now(false));
            }
            finally { Object.DestroyImmediate(copy); }
        }

        // Stuck before and after: a starting value would cover what the other animator does. The report says so.
        [Test]
        public void AllOffNamesWhatStillStays()
        {
            var avatar = Avatar();
            var kite = Panel(avatar, "Kite");
            avatar.Toggle("Kite", null, Height(avatar, "Kite on", kite, .5f), writeDefaults: false);
            Other(avatar);
            Gesture(avatar, Height(avatar, "Up", kite, .3f));
            Evened(avatar, WriteDefaults.AllOff).Says("some values still stay as they were last set: position of Kite (another animator of this avatar moves it too).");
        }

        // The other smoothing: a Direct tree sums the shares, and leaves the parameter out while its weight is 0.
        [Test]
        public void AParameterADirectTreeSumsStays()
        {
            var avatar = Avatar();
            var animator = avatar.Root.GetComponent<Animator>().transform;
            avatar.Parameter("Wind", AnimatorControllerParameterType.Float);
            avatar.Parameter("Sum", AnimatorControllerParameterType.Float, .2f, expression: false);
            var one = avatar.Clip("Sum 1", (animator, typeof(Animator), "Sum", TestAvatar.Still(1)));
            State(avatar.Layer("Sum"), "Sum", Tree(avatar, "Sum tree", BlendTreeType.Direct, "Wind", (one, 0)), true);
            var kite = Panel(avatar, "Kite");
            State(avatar.Layer("Kite"), "Kite", Tree(avatar, "Height", BlendTreeType.Simple1D, "Sum", (Height(avatar, "Down", kite, 0), 0), (Height(avatar, "Up", kite, .5f), 1)), true);
            Other(avatar);
            Holder(avatar);
            var press = Press("Other", "Holder");
            MovesLikeAllOn(avatar, WriteDefaults.AllOff, 120, (frame, a) => { press(frame, a); a.SetFloat("Wind", Mathf.PingPong(frame * .083f, 1)); });
        }

        // A synced layer with its own motions shares the other's setting. With All Off it would go on writing what the toggle left, whatever stands
        // below.
        [TestCaseSource(nameof(Choices))]
        public void ASyncedLayerFollows(WriteDefaults choice)
        {
            var avatar = Avatar();
            Other(avatar);
            Holder(avatar);
            var twin = avatar.Layer("Twin");
            var layers = avatar.Fx.layers;
            layers[layers.Length - 1].syncedLayerIndex = 1;
            layers[layers.Length - 1].SetOverrideMotion(layers[1].stateMachine.states.Single(s => s.state.name == "On").state, Height(avatar, "Twin on", Panel(avatar, "Twin"), .2f));
            avatar.Fx.layers = layers;
            if (choice == WriteDefaults.AllOn) MovesLikeAllOn(avatar, choice, 120, Press("Other", "Holder"));
            else Refuses(avatar, choice, "has a synced layer");
        }

        // ---- Nothing to do ----

        private static string Content(AnimatorController fx) => string.Join("\n", AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GetAssetPath(fx)).Length + "", string.Join("\n",
            fx.layers.Select(l => l.name + " " + l.defaultWeight + "\n" + string.Join("\n", ControllerWalk.States(l.stateMachine).Select(s => s.Item2.name + " " + s.Item2.writeDefaultValues + " " + s.Item2.speed + " " +
                (s.Item2.motion is AnimationClip clip ? clip.name + string.Join(",", AnimationUtility.GetCurveBindings(clip).Select(b => b.path + b.propertyName + string.Join(";", AnimationUtility.GetEditorCurve(clip, b).keys.Select(k => k.time + ":" + k.value)))) : "none"))))));

        [TestCase(WriteDefaults.AllOn, true, false)]
        [TestCase(WriteDefaults.AllOn, null, true)]
        [TestCase(WriteDefaults.AllOff, null, true)]
        public void NothingChanges(WriteDefaults choice, bool? all, bool vrcfury)
        {
            var avatar = Avatar();
            Wardrobe(avatar, all);
            if (all == null) Holder(avatar);
            foreach (var state in States(avatar.Fx).Where(s => all != null)) state.writeDefaultValues = all.Value;
            if (vrcfury) avatar.Root.AddComponent(AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("VF.Model.VRCFury")).First(t => t != null));
            var marker = vrcfury ? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("VF.Model.VRCFuryTest")).FirstOrDefault(t => t != null) : null;
            if (marker != null) avatar.Root.AddComponent(marker); // It has built the avatar.
            string without = Content(Evened(avatar, WriteDefaults.LeaveAsIs).Fx);
            if (all == null) StringAssert.Contains(" True ", without);
            if (all == null) StringAssert.Contains(" False ", without);
            var built = Evened(avatar, choice);
            Assert.AreEqual(without, Content(built.Fx));
            built.Says("The Write Defaults option changed nothing. " + (vrcfury ? "VRCFury is on this avatar" : "Every state that can have it"));
        }

        // Its values are all written, so there is nothing to give back.
        [Test]
        public void AllOffChangesNothingWhereNothingIsLeftOut()
        {
            var avatar = Avatar();
            Holder(avatar);
            foreach (var state in States(avatar.Fx)) state.writeDefaultValues = false;
            Refuses(avatar, WriteDefaults.AllOff, "Every state that can have it off already does.");
        }

        // VRCFury's component is there but does not build this avatar, as when switched off for uploads.
        [TestCaseSource(nameof(Choices))]
        public void TheOptionRunsWhereVrcfuryDoesNot(WriteDefaults choice)
        {
            var avatar = Avatar();
            Holder(avatar); Other(avatar);
            avatar.Head.gameObject.AddComponent<ParameterWriterTests.VRCFuryStandIn>();
            Assert.IsTrue(States(Evened(avatar, choice).Fx).All(s => s.writeDefaultValues == (choice == WriteDefaults.AllOn)));
        }

        // The lowest layer cannot take the values, and nothing that went back may stick.
        [Test]
        public void AllOffStaysAwayWhereAValueWouldStick()
        {
            var avatar = Avatar();
            avatar.Parameter("Wind", AnimatorControllerParameterType.Float);
            var lowest = avatar.Fx.layers[0].stateMachine;
            foreach (var old in lowest.states) lowest.RemoveState(old.state);
            var tree = lowest.AddState("Tree"); tree.writeDefaultValues = true;
            tree.motion = Tree(avatar, "Tree", BlendTreeType.Direct, "Wind", (Height(avatar, "Up", Panel(avatar, "Kite"), .5f), 0));
            avatar.Toggle("Hat", null, Height(avatar, "Hat on", Panel(avatar, "Hat"), .3f), writeDefaults: true);
            Holder(avatar);
            Refuses(avatar, WriteDefaults.AllOff, "belong in the lowest FX layer");
        }

        [TestCase("additive", "that one is additive")]
        [TestCase("masked", "that one has an avatar mask")]
        [TestCase("no machine", "that one has no states")]
        [TestCase("proxy", "that one plays one of VRChat's own animations")]
        [TestCase("unknown start", "because Arclight could not read its starting value")]
        public void AllOffSaysWhyItStaysAway(string what, string why)
        {
            var avatar = Avatar();
            Holder(avatar); Other(avatar);
            if (what == "unknown start") // Two objects with one path.
            {
                foreach (int i in new[] { 0, 1 }) Panel(avatar, "Twin " + i).name = "Twin";
                var twin = avatar.Root.transform.Find("Twin");
                avatar.Toggle("Turn", null, avatar.Clip("Turn", "xyz".Select(c => (twin, typeof(Transform), "localEulerAnglesRaw." + c, TestAvatar.Still(40))).ToArray()), writeDefaults: true);
            }
            if (what == "masked") Everything(avatar);
            var layers = avatar.Fx.layers;
            if (what == "additive") layers[0].blendingMode = AnimatorLayerBlendingMode.Additive;
            if (what == "no machine") layers[0].stateMachine = null;
            if (what == "proxy") State(layers[0], "Fist", AssetDatabase.LoadAssetAtPath<AnimationClip>("Packages/com.vrchat.avatars/Samples/AV3 Demo Assets/Animation/ProxyAnim/proxy_hands_fist.anim"), true);
            avatar.Fx.layers = layers;
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = what == "no machine"; // Unity complains about it.
            Refuses(avatar, WriteDefaults.AllOff, why);
        }

        [Test]
        public void AnAvatarWithoutAnFxAnimatorIsSaidToHaveNone()
        {
            var avatar = Avatar();
            avatar.Descriptor.baseAnimationLayers = avatar.Descriptor.baseAnimationLayers.Where(l => l.type != VRCAvatarDescriptor.AnimLayerType.FX).ToArray();
            UnityEngine.TestTools.LogAssert.ignoreFailingMessages = true; // Modular Avatar expects one.
            Evened(avatar, WriteDefaults.AllOn).Says("The Write Defaults option changed nothing. This avatar has no FX animator.");
        }

        private void Gesture(TestAvatar avatar, AnimationClip plays)
        {
            var gesture = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Gesture.controller");
            gesture.layers[0].stateMachine.AddState("Up").motion = plays;
            var playables = avatar.Descriptor.baseAnimationLayers;
            int at = Array.FindIndex(playables, l => l.type == VRCAvatarDescriptor.AnimLayerType.Gesture);
            playables[at].animatorController = gesture; playables[at].isDefault = false;
            avatar.Descriptor.baseAnimationLayers = playables;
        }

        // Gesture moves the kite where FX leaves it out; a starting value in FX would cover that.
        [TestCaseSource(nameof(Choices))]
        public void WhatAnotherAnimatorMovesIsNotCovered(WriteDefaults choice)
        {
            var avatar = Avatar();
            var kite = Panel(avatar, "Kite");
            avatar.Toggle("Kite", null, Height(avatar, "Kite on", kite, .5f), writeDefaults: true);
            Holder(avatar);
            Gesture(avatar, Height(avatar, "Up", kite, .3f));
            var built = Evened(avatar, choice);
            Assert.IsFalse(States(built.Fx).Any(s => s.name == "Starting values"));
            Assert.AreEqual(choice == WriteDefaults.AllOn, States(built.Fx).All(s => s.writeDefaultValues));
            if (choice == WriteDefaults.AllOff) built.Says("another animator of this avatar moves it too");
        }

        // ---- Doubled blend shapes ----

        private static SkinnedMeshRenderer Face(TestAvatar avatar, string name, string shape, float weight)
        {
            var mesh = avatar.Panel(name, new Vector3(0, 1.3f, 0));
            TestAvatar.AddShape(mesh, shape, new Vector3(0, .1f, 0));
            var face = avatar.Skinned(name, mesh, avatar.Head, avatar.Material(name, avatar.Picture(name)));
            face.SetBlendShapeWeight(0, weight);
            return face;
        }

        private static AnimationClip Shape(TestAvatar avatar, string name, Component face, string shape, float weight) =>
            avatar.Clip(name, (face.transform, typeof(SkinnedMeshRenderer), "blendShape." + shape, TestAvatar.Still(weight)));

        // While a toggle is off, on and off again, with FX above VRChat's own Additive animator.
        private static string OnAdditive(GameObject root, RuntimeAnimatorController fx, string shape, string toggle)
        {
            var copy = Object.Instantiate(root);
            var graph = PlayableGraph.Create("On Additive");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            try
            {
                copy.SetActive(true);
                var animator = copy.GetComponent<Animator>();
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                var idle = AssetDatabase.LoadAssetAtPath<AnimatorController>("Packages/com.vrchat.avatars/Samples/AV3 Demo Assets/Animation/Controllers/vrc_AvatarV3IdleLayer.controller");
                Assert.IsNotNull(idle);
                var mixer = AnimationLayerMixerPlayable.Create(graph, 2);
                var top = AnimatorControllerPlayable.Create(graph, fx);
                graph.Connect(AnimatorControllerPlayable.Create(graph, idle), 0, mixer, 0);
                graph.Connect(top, 0, mixer, 1);
                mixer.SetInputWeight(0, 1); mixer.SetInputWeight(1, 1);
                mixer.SetLayerAdditive(0, true);
                AnimationPlayableOutput.Create(graph, "Avatar", animator).SetSourcePlayable(mixer);
                graph.Play();
                var skin = copy.GetComponentsInChildren<SkinnedMeshRenderer>(true).Single(r => r.sharedMesh.GetBlendShapeIndex(shape) >= 0);
                bool number = Enumerable.Range(0, top.GetParameterCount()).Select(top.GetParameter).Single(p => p.name == toggle).type == AnimatorControllerParameterType.Float;
                return string.Join(" ", new[] { false, true, false }.Select(on =>
                {
                    if (number) top.SetFloat(toggle, on ? 1 : 0); else top.SetBool(toggle, on);
                    for (int i = 0; i < 3; i++) graph.Evaluate(Step);
                    return Mathf.RoundToInt(skin.GetBlendShapeWeight(skin.sharedMesh.GetBlendShapeIndex(shape)));
                }));
            }
            finally { graph.Destroy(); Object.DestroyImmediate(copy); }
        }

        // With nothing held in Gesture or FX, Unity shows a shape no layer writes at twice its starting value. All On writes that value, and what
        // runs after leaves it there.
        [Test]
        public void AllOnDoesNotDoubleAShape()
        {
            var avatar = Avatar(alone: false);
            var face = Face(avatar, "Face", "Blush", 40);
            avatar.Toggle("Blush", null, Shape(avatar, "Blush on", face, "Blush", 60));
            Holder(avatar);
            Gesture(avatar, Height(avatar, "Up", Panel(avatar, "Kite"), .3f));
            Assert.AreEqual("80 60 80", OnAdditive(avatar.Root, AllOn(avatar), "Blush", "Blush"), "The avatar of this test needs no fixing.");
            var built = Evened(avatar, WriteDefaults.AllOn);
            Assert.AreEqual("40 60 40", OnAdditive(built.Root, built.Fx, "Blush", "Blush"));
            Assert.IsTrue(States(built.Fx).All(s => s.writeDefaultValues));
            built.Says("The lowest layer now holds the starting value of 1 animated property.");
        }

        [TestCase("dance", "but then the face may not move in MMD dance worlds")]
        [TestCase("gesture", "but another animator of this avatar moves it too")]
        [TestCase("synced", "that one is copied by a synced layer")]
        public void AllOnSaysWhyItStaysAwayFromADoubledShape(string what, string why)
        {
            var avatar = Avatar();
            avatar.Settings.keepMmdShapes = what == "dance";
            var body = Face(avatar, "Body", "まばたき", 40);
            avatar.Toggle("Wink", null, Shape(avatar, "Wink", body, "まばたき", 60));
            Holder(avatar);
            Gesture(avatar, what == "gesture" ? Shape(avatar, "Up", body, "まばたき", 20) : Height(avatar, "Up", Panel(avatar, "Kite"), .3f));
            if (what == "synced")
            {
                State(avatar.Fx.layers[0], "Idle", null, false);
                avatar.Layer("Twin");
                var layers = avatar.Fx.layers; layers[layers.Length - 1].syncedLayerIndex = 0; avatar.Fx.layers = layers;
            }
            Refuses(avatar, WriteDefaults.AllOn, why);
        }

        // ---- Dance worlds ----

        // A dance plays below FX. Any Write Defaults off state in FX covers it, so All On lets the face move again. buttons: another layer has a
        // clipless rest, which held the whole animator.
        [TestCase(false)]
        [TestCase(true)]
        public void ADanceReachesTheFaceWithAllOn(bool buttons)
        {
            var avatar = Avatar();
            avatar.Settings.keepMmdShapes = true;
            var mesh = avatar.Panel("Body", new Vector3(0, 1.3f, 0));
            TestAvatar.AddShape(mesh, "まばたき", new Vector3(0, .1f, 0));
            var body = avatar.Skinned("Body", mesh, avatar.Head, avatar.Material("Body", avatar.Picture("Body")));
            AnimationClip Shape(string name, float value) => avatar.Clip(name, (body.transform, typeof(SkinnedMeshRenderer), "blendShape.まばたき", TestAvatar.Still(value)));
            avatar.Toggle("Wink", null, Shape("Wink", 60), writeDefaults: buttons);
            Holder(avatar);
            if (buttons)
            {
                var lamp = Panel(avatar, "Lamp");
                avatar.Toggle("Lamp", null, Height(avatar, "Lamp on", lamp, .5f), writeDefaults: false);
            }
            var dance = Shape("Dance", 80);
            Assert.AreEqual(0, Below(dance, avatar.Root, avatar.Fx), .01f, "The avatar of this test needs no fixing.");
            var built = Evened(avatar, WriteDefaults.AllOn);
            Assert.AreEqual(80, Below(dance, built.Root, built.Fx), .01f);
            var press = Press("Wink", "Holder");
            Assert.IsNull(Difference(Play(avatar.Root, AllOn(avatar), avatar.Fx, 80, press), Play(built.Root, built.Fx, avatar.Fx, 80, press)), "The face toggle sticks.");
            CollectionAssert.AreEqual(avatar.Fx.layers.Select(l => l.name), built.Fx.layers.Select(l => l.name));
            var off = Evened(avatar, WriteDefaults.AllOff);
            off.Says("it may not move in MMD dance worlds");
            CollectionAssert.AreEqual(avatar.Fx.layers.Select(l => l.name), off.Fx.layers.Select(l => l.name));
        }

        private static float Below(AnimationClip clip, GameObject root, RuntimeAnimatorController fx)
        {
            var copy = Object.Instantiate(root);
            var graph = PlayableGraph.Create("Below");
            try
            {
                copy.SetActive(true);
                var mixer = AnimationLayerMixerPlayable.Create(graph, 2);
                graph.Connect(AnimationClipPlayable.Create(graph, clip), 0, mixer, 0);
                graph.Connect(AnimatorControllerPlayable.Create(graph, fx), 0, mixer, 1);
                mixer.SetInputWeight(0, 1); mixer.SetInputWeight(1, 1);
                AnimationPlayableOutput.Create(graph, "Avatar", copy.GetComponent<Animator>()).SetSourcePlayable(mixer);
                graph.Play();
                graph.Evaluate(.1f);
                return copy.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().GetBlendShapeWeight(0);
            }
            finally { graph.Destroy(); Object.DestroyImmediate(copy); }
        }

        // Left there from recording clips. VRChat never plays it.
        [Test]
        public void FxOnTheRootAnimatorIsNoSecondAnimator([Values(WriteDefaults.LeaveAsIs, WriteDefaults.AllOff)] WriteDefaults choice)
        {
            var avatar = NewAvatar();
            avatar.Settings.keepMmdShapes = false;
            avatar.Settings.writeDefaults = choice;
            for (int i = 0; i < 4; i++)
            {
                var hat = Panel(avatar, "Hat" + i).gameObject;
                hat.SetActive(false);
                avatar.Toggle("Hat" + i, null, avatar.Clip("Hat" + i + " on", (hat.transform, typeof(GameObject), "m_IsActive", TestAvatar.Still(1))), writeDefaults: choice == WriteDefaults.LeaveAsIs || i > 0);
            }
            string Result()
            {
                var built = Build(avatar);
                return built.Fx.layers.Length + " layers, Write Defaults " + string.Join(" ", States(built.Fx).Select(s => s.writeDefaultValues)) + "\n" +
                    string.Join("\n", built.Report.Split('\n').Where(l => l.Contains("Write Defaults") || l.Contains("animator layer") || l.Contains("starting value")));
            }
            string alone = Result();
            StringAssert.Contains(choice == WriteDefaults.AllOff ? "Turned Write Defaults off" : "Merged", alone);
            avatar.Root.GetComponent<Animator>().runtimeAnimatorController = avatar.Fx;
            Assert.AreEqual(alone, Result());
        }

        [TestCaseSource(nameof(Choices))]
        public void OtherPlayablesStay(WriteDefaults choice)
        {
            var avatar = Avatar();
            Wardrobe(avatar);
            Holder(avatar);
            var gesture = AnimatorController.CreateAnimatorControllerAtPath(Folder + "/Gesture.controller");
            foreach (bool on in new[] { true, false }) gesture.layers[0].stateMachine.AddState("Hand " + on).writeDefaultValues = on;
            var playables = avatar.Descriptor.baseAnimationLayers;
            int at = Array.FindIndex(playables, l => l.type == VRCAvatarDescriptor.AnimLayerType.Gesture);
            playables[at].animatorController = gesture; playables[at].isDefault = false;
            avatar.Descriptor.baseAnimationLayers = playables;
            var built = Evened(avatar, choice);
            var hands = (AnimatorController)built.Root.GetComponent<VRCAvatarDescriptor>().baseAnimationLayers[at].animatorController;
            CollectionAssert.AreEqual(new[] { true, false }, States(hands).Select(s => s.writeDefaultValues));
        }
    }
}
