using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using VRC.SDK3.Avatars.Components;

namespace ResearchOutpost.AvatarTextureOptimizer.Tests
{
    internal static class Dances
    {
        internal static readonly string[] Limbs = { "LeftFoot", "RightFoot", "LeftHand", "RightHand" };

        // Two seconds of made-up whole-body dancing, with goals that do not match it: whoever reads one shows it.
        internal static AnimationClip Dance(TestAvatar avatar, string name, int seed = 1, bool body = true, bool goals = true, int keysPerSecond = 15)
        {
            var clip = new AnimationClip { frameRate = 60 };
            var random = new System.Random(seed);
            AnimationCurve Wave(float middle, float reach)
            {
                float start = (float)random.NextDouble() * 6;
                var curve = new AnimationCurve(Enumerable.Range(0, 2 * keysPerSecond + 1).Select(i => new Keyframe(i / (float)keysPerSecond, middle + reach * Mathf.Sin(start + i * Mathf.PI / keysPerSecond))).ToArray());
                for (int i = 0; i < curve.length; i++) curve.SmoothTangents(i, 0);
                return curve;
            }
            void Set(string property, AnimationCurve curve) => AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Animator), property), curve);
            if (body)
            {
                foreach (string muscle in HumanTrait.MuscleName.Take(55)) Set(muscle, Wave(0, .4f));
                foreach (string part in new[] { "RootT.x", "RootT.y", "RootT.z", "RootQ.x", "RootQ.y", "RootQ.z", "RootQ.w" }) Set(part, part.EndsWith("y") || part.EndsWith("w") ? Wave(1, .05f) : Wave(0, .05f));
            }
            if (goals)
                foreach (string limb in Limbs)
                    foreach (string part in new[] { "T.x", "T.y", "T.z", "Q.x", "Q.y", "Q.z", "Q.w" }) Set(limb + part, Wave(part == "Q.w" ? 1 : 0, .2f));
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            settings.loopTime = true;
            AnimationUtility.SetAnimationClipSettings(clip, settings);
            return avatar.Asset(clip, name);
        }

        internal static AnimatorController Controller(TestAvatar avatar, string name, params Motion[] motions)
        {
            var controller = AnimatorController.CreateAnimatorControllerAtPath(avatar.Folder + "/" + name + ".controller");
            foreach (var motion in motions) controller.layers[0].stateMachine.AddState(controller.layers[0].stateMachine.states.Length + " " + motion.name).motion = motion;
            return controller;
        }

        internal static void Wear(TestAvatar avatar, VRCAvatarDescriptor.AnimLayerType type, RuntimeAnimatorController controller)
        {
            int at = Array.FindIndex(avatar.Descriptor.baseAnimationLayers, l => l.type == type);
            avatar.Descriptor.baseAnimationLayers[at].isDefault = false;
            avatar.Descriptor.baseAnimationLayers[at].animatorController = controller;
        }

        // Every object's place, 60 times a second, in every state of the avatar's own controllers, together and mixed half and half, as VRChat does
        // while fading between them.
        internal static List<(Vector3 At, Quaternion Turned)[]> Moves(TestAvatar avatar)
        {
            var seen = new List<(Vector3, Quaternion)[]>();
            var worn = avatar.Descriptor.baseAnimationLayers.Where(l => !l.isDefault && l.animatorController).Select(l => l.animatorController).ToList();
            int States(RuntimeAnimatorController c) => c is AnimatorController a ? Math.Max(1, a.layers.Max(l => l.stateMachine ? l.stateMachine.states.Length : 0)) : 1;
            for (int state = 0; state < worn.Max(States); state++)
            {
                var copy = UnityEngine.Object.Instantiate(avatar.Root);
                foreach (var script in copy.GetComponentsInChildren<MonoBehaviour>(true).Reverse()) UnityEngine.Object.DestroyImmediate(script);
                var animator = copy.GetComponent<Animator>();
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                var graph = PlayableGraph.Create("Moves");
                graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
                var mixer = AnimationLayerMixerPlayable.Create(graph, worn.Count);
                for (int i = 0; i < worn.Count; i++)
                {
                    var playable = AnimatorControllerPlayable.Create(graph, worn[i]);
                    graph.Connect(playable, 0, mixer, i);
                    mixer.SetInputWeight(i, i == 0 ? 1 : .5f);
                    if (worn[i] is AnimatorController controller)
                        for (int layer = 0; layer < controller.layers.Length; layer++)
                        {
                            var states = controller.layers[layer].stateMachine.states;
                            if (states.Length > 0) playable.Play(states[Math.Min(state, states.Length - 1)].state.nameHash, layer, 0);
                        }
                }
                AnimationPlayableOutput.Create(graph, "Moves", animator).SetSourcePlayable(mixer);
                graph.Play();
                graph.Evaluate(0);
                for (int frame = 0; frame < 150; frame++)
                {
                    graph.Evaluate(1 / 60f);
                    seen.Add(copy.GetComponentsInChildren<Transform>(true).Select(t => (t.position, t.rotation)).ToArray());
                }
                graph.Destroy();
                UnityEngine.Object.DestroyImmediate(copy);
            }
            return seen;
        }

        // In metres and degrees. Quaternion.Angle calls everything under 0.16 degrees zero.
        internal static (float Metres, double Degrees) Apart(List<(Vector3 At, Quaternion Turned)[]> a, List<(Vector3 At, Quaternion Turned)[]> b)
        {
            Assert.AreEqual(a.Count, b.Count);
            float metres = 0; double degrees = 0;
            for (int i = 0; i < a.Count; i++)
                for (int j = 0; j < a[i].Length; j++)
                {
                    metres = Mathf.Max(metres, Vector3.Distance(a[i][j].At, b[i][j].At));
                    degrees = Math.Max(degrees, Angle(a[i][j].Turned, b[i][j].Turned));
                }
            return (metres, degrees);
        }

        internal static double Angle(Quaternion a, Quaternion b)
        {
            double Length(float sign) => Math.Sqrt(Enumerable.Range(0, 4).Sum(i => Math.Pow((double)a[i] - sign * b[i], 2)));
            return 4 * Math.Asin(Math.Min(1, Math.Min(Length(1), Length(-1)) / 2)) * 180 / Math.PI;
        }
    }
}
