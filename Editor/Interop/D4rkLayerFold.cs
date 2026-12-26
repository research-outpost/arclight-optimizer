using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // d4rk Avatar Optimizer adds the toggles it merges as one more layer on top of FX: a single Write Defaults state playing a Direct blend tree. It
    // runs after Arclight's layer fold. When a lower layer already plays such a tree, d4rk's children join it and its layer goes.
    // Exact under the fold's rules:
    // - both layers: weight 1, Override blending, no IK pass, no avatar mask (the lower may have one when d4rk's tree animates no Transform or
    //   humanoid value, the only curves a mask filters), no synced layer, not named by a VRC Animator Layer Control (its weight would then cover both
    //   trees);
    // - each plays one Write Defaults state without transitions or behaviours: a Direct tree that does not normalize, whose clips all hold one value
    //   (with moving clips, Unity plays a larger Direct tree at a different speed); constant material swaps are allowed, as the trees never bind the
    //   same property;
    // - the trees never animate the same property (Transform position, rotation and scale count as one value each), and no layer between animates one
    //   of d4rk's, so every property keeps its highest writer;
    // - d4rk's layer is the top one, so removing it renumbers nothing; both trees are build copies (never source assets).
    // A Direct tree that does not normalize adds its children's weighted values, so d4rk's children (each with its own weight parameter) add the same
    // in the lower tree.
    internal static class D4rkLayerFold
    {
        internal const string LayerPrefix = "d4rkAvatarOptimizer";

        // Name of the layer d4rk's tree joined, or null. isOwned: is a build copy. firstFree: lowest layer it may join (AnimatorLayerMerger.MmdLayers
        // with MMD Support on, else 1).
        internal static string Run(AnimatorController controller, IEnumerable<RuntimeAnimatorController> all, Func<Object, bool> isOwned, int firstFree = 1)
        {
            var layers = controller.layers;
            int top = layers.Length - 1;
            if (top < 2 || !layers[top].name.StartsWith(LayerPrefix, StringComparison.Ordinal)) return null;
            if (layers.Any(l => l.syncedLayerIndex >= 0)) return null;
            var controlled = Controls(all);
            if (controlled == null || controlled.Contains(top)) return null;
            var source = Tree(layers[top], masked: false);
            if (source == null || !isOwned(controller)) return null;
            var properties = Bindings(source);
            // A mask filters only Transform and humanoid curves, so a masked layer can take d4rk's tree when it has none.
            bool maskable = properties.All(p => p.type != typeof(Transform) && p.type != typeof(Animator));
            for (int i = top - 1; i >= firstFree; i--)
            {
                var target = Tree(layers[i], masked: maskable);
                if (target != null && !controlled.Contains(i) && isOwned(target) && !Bindings(target).Overlaps(properties))
                {
                    target.children = target.children.Concat(source.children).ToArray();
                    EditorUtility.SetDirty(target);
                    controller.layers = layers.Take(top).ToArray();
                    EditorUtility.SetDirty(controller);
                    return layers[i].name;
                }
                // A layer between that animates one of d4rk's properties would end up above it.
                var between = layers[i].stateMachine ? Clips(layers[i].stateMachine).SelectMany(Bindings) : Enumerable.Empty<EditorCurveBinding>();
                if (between.Any(properties.Contains)) return null;
            }
            return null;
        }

        // From any playable, conservatively; null if one cannot be read.
        private static HashSet<int> Controls(IEnumerable<RuntimeAnimatorController> all)
        {
            var named = new HashSet<int>();
            foreach (var controller in all.OfType<AnimatorController>())
                foreach (var layer in controller.layers)
                    // A synced layer has its own behaviours per state of the layer it copies.
                    foreach (var behaviour in ControllerWalk.Machines(layer.stateMachine).SelectMany(m => m.behaviours.Concat(m.states.SelectMany(s => s.state.behaviours)))
                        .Concat(layer.syncedLayerIndex >= 0 && layer.syncedLayerIndex < controller.layers.Length
                            ? ControllerWalk.Machines(controller.layers[layer.syncedLayerIndex].stateMachine).SelectMany(m => m.states).SelectMany(s => layer.GetOverrideBehaviours(s.state) ?? new StateMachineBehaviour[0])
                            : Enumerable.Empty<StateMachineBehaviour>()))
                    {
                        if (!behaviour || behaviour.GetType().Name != "VRCAnimatorLayerControl") continue;
                        using (var serialized = new SerializedObject(behaviour))
                        {
                            var index = serialized.FindProperty("layer");
                            if (index == null) return null;
                            named.Add(index.intValue);
                        }
                    }
            return named;
        }

        // Null when the layer does not qualify (see above). masked: the layer may have an avatar mask.
        private static BlendTree Tree(AnimatorControllerLayer layer, bool masked)
        {
            var machine = layer.stateMachine;
            if (!machine || layer.defaultWeight != 1 || layer.blendingMode != AnimatorLayerBlendingMode.Override || layer.avatarMask && !masked || layer.iKPass) return null;
            if (machine.states.Length != 1 || machine.stateMachines.Length != 0 || machine.behaviours.Length != 0 || machine.anyStateTransitions.Length != 0 ||
                machine.entryTransitions.Length != 0) return null;
            var state = machine.states[0].state;
            if (!state || machine.defaultState != state || !state.writeDefaultValues || state.behaviours.Length != 0 || state.transitions.Length != 0 ||
                state.timeParameterActive || state.mirror || state.mirrorParameterActive || state.speed != 1 || state.speedParameterActive) return null;
            if (!(state.motion is BlendTree tree) || tree.blendType != BlendTreeType.Direct || Normalizes(tree)) return null;
            if (ControllerWalk.Trees(tree).Any(t => t.blendType == BlendTreeType.Direct && Normalizes(t)) || ControllerWalk.Clips(tree).Any(c => !Constant(c))) return null;
            return tree;
        }

        private static bool Normalizes(BlendTree tree)
        {
            using (var serialized = new SerializedObject(tree)) return serialized.FindProperty("m_NormalizedBlendValues")?.boolValue ?? true;
        }

        private static IEnumerable<AnimationClip> Clips(AnimatorStateMachine machine) =>
            ControllerWalk.Machines(machine).SelectMany(m => m.states).SelectMany(s => ControllerWalk.Clips(s.state.motion));

        // Object curves (material swaps) are allowed: the trees never bind the same property, so the child that sets an object value stays the same.
        private static bool Constant(AnimationClip clip)
        {
            if (!clip) return false;
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                if (keys == null || keys.Length == 0 || keys.Any(k => k.value != keys[0].value)) return false;
            }
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                if (!CurveFacts.HoldsOneValue(AnimationUtility.GetEditorCurve(clip, binding)?.keys)) return false;
            }
            return true;
        }

        private static HashSet<EditorCurveBinding> Bindings(BlendTree tree) => new HashSet<EditorCurveBinding>(ControllerWalk.Clips(tree).SelectMany(Bindings));

        private static IEnumerable<EditorCurveBinding> Bindings(AnimationClip clip) => clip
            ? AnimationUtility.GetCurveBindings(clip).Select(AnimatorLayerMerger.Whole).Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip))
            : Enumerable.Empty<EditorCurveBinding>();
    }
}
