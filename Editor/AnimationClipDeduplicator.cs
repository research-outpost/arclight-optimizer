using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Points every controller reference to a clip at one clip with identical data, so the bundle carries one copy. Exact: the Animator only reads
    // clip data, clip identity has no behaviour in a state or blend tree.
    // - Runs on committed controllers after the other optimizers: d4rkAvatarOptimizer rewrites clips and can make different ones identical.
    // - Pass only controllers generated for this build, never source assets.
    // - Left alone: VRChat proxy, legacy, humanoid/root-motion, additive-reference-pose clips.
    // - Synced layers: the source layer's states keep their motions; the synced layer's override table is deduplicated in the table itself (entry
    //   stays on the same state).
    // - BlendTree children are rewritten only in build-owned trees: an otherwise unmodified controller can still reference the creator's original
    //   .blendtree assets.
    // - Clips also held outside the controllers keep that reference: only forgoes a saving.
    internal static class AnimationClipDeduplicator
    {
        private static readonly FieldInfo[] SettingsFields =
            typeof(AnimationClipSettings).GetFields(BindingFlags.Public | BindingFlags.Instance)
                .OrderBy(field => field.Name, StringComparer.Ordinal).ToArray();

        private static readonly HashSet<string> MuscleNames = new HashSet<string>(HumanTrait.MuscleName, StringComparer.Ordinal);

        // Returns the number of distinct clips merged away (a duplicate rewired at several sites counts once).
        internal static int MergeCommitted(IEnumerable<AnimatorController> controllers, Func<Motion, bool> isSpecialMotion,
            Func<UnityEngine.Object, bool> isBuildOwned)
        {
            var played = controllers.Where(c => c).Distinct().SelectMany(c => ControllerWalk.Motions(c).Select(m => (Controller: c, m.Layer, m.State, m.Motion, m.Override))).ToList();
            var states = played.Where(p => !p.Override).ToList();
            // Synced layers' table entries. Their states belong to the source layer and keep their own motions.
            var overrides = played.Where(p => p.Override).ToList();
            var syncedSourceStates = new HashSet<AnimatorState>(overrides.Select(o => o.State));
            var trees = played.SelectMany(p => ControllerWalk.Trees(p.Motion)).Distinct().ToList();
            var clips = states.Concat(overrides).Select(p => p.Motion).Concat(trees.SelectMany(tree => tree.children.Select(c => c.motion))).OfType<AnimationClip>().Distinct().ToArray();

            var replace = Duplicates.Of(clips, clip => Signature(clip, isSpecialMotion));
            if (replace.Count == 0) return 0;

            Motion Map(Motion motion) => motion is AnimationClip clip && replace.TryGetValue(clip, out var keeper) ? keeper : motion;
            // Distinct clips, not rewrites: one duplicate rewired at five states saves one clip, and a write suppressed by a synced-source state or
            // unowned blend tree must not count.
            var mergedClips = new HashSet<AnimationClip>();
            foreach (var state in states.Select(p => p.State))
            {
                if (syncedSourceStates.Contains(state)) continue;
                var mapped = Map(state.motion);
                if (mapped == state.motion) continue;
                if (state.motion is AnimationClip source) mergedClips.Add(source);
                state.motion = mapped;
            }
            // The same state keeps its entry, naming the kept clip. Build ownership is the caller's contract, checked again because assigning layers
            // rewrites the controller.
            foreach (var group in overrides.GroupBy(o => o.Controller))
            {
                if (!isBuildOwned(group.Key)) continue;
                var layers = group.Key.layers;
                bool changed = false;
                foreach (var entry in group)
                {
                    var current = layers[entry.Layer].GetOverrideMotion(entry.State);
                    var mapped = Map(current);
                    if (mapped == current) continue;
                    if (current is AnimationClip source) mergedClips.Add(source);
                    layers[entry.Layer].SetOverrideMotion(entry.State, mapped);
                    changed = true;
                }
                if (changed) group.Key.layers = layers;
            }
            foreach (var tree in trees)
            {
                if (!isBuildOwned(tree)) continue; // NDMF keeps unmodified motions by reference: never write to an original .blendtree asset.
                var children = tree.children;
                bool changed = false;
                for (int i = 0; i < children.Length; i++)
                {
                    var mapped = Map(children[i].motion);
                    if (mapped == children[i].motion) continue;
                    if (children[i].motion is AnimationClip source) mergedClips.Add(source);
                    children[i].motion = mapped;
                    changed = true;
                }
                if (changed) tree.children = children;
            }
            return mergedClips.Count;
        }

        internal static IEnumerable<AnimationClip> AllClips(AnimatorController controller)
        {
            var played = ControllerWalk.Motions(controller).ToLookup(m => m.Override, m => m.Motion);
            IEnumerable<Motion> InTrees(Motion motion) => ControllerWalk.Trees(motion).SelectMany(tree => tree.children.Select(c => c.motion));
            return played[false].Concat(played[false].SelectMany(InTrees)).Concat(played[true].SelectMany(m => InTrees(m).Prepend(m))).OfType<AnimationClip>().Distinct();
        }

        // Every value the clip carries except its name; null when not eligible.
        internal static byte[] Signature(AnimationClip clip, Func<Motion, bool> isSpecialMotion)
        {
            if (!clip || clip.legacy || clip.isHumanMotion || clip.hasMotionCurves || clip.hasRootCurves ||
                isSpecialMotion(clip)) return null;
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            if (settings.additiveReferencePoseClip != null) return null;
            var floatBindings = AnimationUtility.GetCurveBindings(clip);
            // Animator-typed bindings are humanoid muscle and root-motion curves, but also animated parameters (AAP).
            if (floatBindings.Any(binding => binding.type == typeof(Animator) && IsHumanoidProperty(binding.propertyName))) return null;

            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(clip.frameRate); writer.Write((int)clip.wrapMode);
                writer.Write(new SerializedObject(clip).FindProperty("m_UseHighQualityCurve").boolValue);
                var bounds = clip.localBounds;
                writer.Write(bounds.center.x); writer.Write(bounds.center.y); writer.Write(bounds.center.z);
                writer.Write(bounds.extents.x); writer.Write(bounds.extents.y); writer.Write(bounds.extents.z);
                foreach (var field in SettingsFields)
                {
                    object value = field.GetValue(settings);
                    if (value is UnityEngine.Object) continue; // additiveReferencePoseClip, checked above.
                    writer.Write(field.Name);
                    writer.Write(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "");
                }

                var events = AnimationUtility.GetAnimationEvents(clip);
                writer.Write(events.Length);
                foreach (var e in events)
                {
                    writer.Write(e.time); writer.Write(e.functionName ?? ""); writer.Write(e.stringParameter ?? "");
                    writer.Write(e.floatParameter); writer.Write(e.intParameter); writer.Write((int)e.messageOptions);
                    writer.Write(e.objectReferenceParameter ? e.objectReferenceParameter.GetInstanceID() : 0);
                }

                foreach (var binding in Sorted(floatBindings))
                {
                    var curve = AnimationUtility.GetEditorCurve(clip, binding);
                    if (curve == null) continue;
                    Write(writer, binding);
                    writer.Write((int)curve.preWrapMode); writer.Write((int)curve.postWrapMode);
                    var keys = curve.keys;
                    writer.Write(keys.Length);
                    for (int i = 0; i < keys.Length; i++)
                    {
                        var key = keys[i];
                        writer.Write(key.time); writer.Write(key.value);
                        writer.Write(key.inTangent); writer.Write(key.outTangent);
                        writer.Write(key.inWeight); writer.Write(key.outWeight); writer.Write((int)key.weightedMode);
                        writer.Write((int)AnimationUtility.GetKeyLeftTangentMode(curve, i));
                        writer.Write((int)AnimationUtility.GetKeyRightTangentMode(curve, i));
                        writer.Write(AnimationUtility.GetKeyBroken(curve, i));
                    }
                }
                writer.Write("|object curves|");
                foreach (var binding in Sorted(AnimationUtility.GetObjectReferenceCurveBindings(clip)))
                {
                    var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                    if (keys == null) continue;
                    Write(writer, binding);
                    writer.Write(keys.Length);
                    foreach (var key in keys)
                    {
                        writer.Write(key.time);
                        // Same object, not merely an equal one. Instance IDs are stable for the build.
                        writer.Write(key.value ? key.value.GetInstanceID() : 0);
                    }
                }
                writer.Flush();
                return stream.ToArray();
            }
        }

        // Muscle curves, and root/motion/IK-goal transforms such as "RootT.x" or "LeftFootQ.w".
        private static bool IsHumanoidProperty(string property)
        {
            if (string.IsNullOrEmpty(property)) return false;
            if (MuscleNames.Contains(property)) return true;
            int dot = property.IndexOf('.');
            string head = dot < 0 ? property : property.Substring(0, dot);
            return head == "RootT" || head == "RootQ" || head == "MotionT" || head == "MotionQ" ||
                   ((head.StartsWith("Left", StringComparison.Ordinal) || head.StartsWith("Right", StringComparison.Ordinal)) &&
                    (head.EndsWith("T", StringComparison.Ordinal) || head.EndsWith("Q", StringComparison.Ordinal)) &&
                    (head.IndexOf("Foot", StringComparison.Ordinal) > 0 || head.IndexOf("Hand", StringComparison.Ordinal) > 0));
        }

        private static IEnumerable<EditorCurveBinding> Sorted(IEnumerable<EditorCurveBinding> bindings) =>
            bindings.OrderBy(b => b.path, StringComparer.Ordinal).ThenBy(b => b.type?.AssemblyQualifiedName, StringComparer.Ordinal)
                .ThenBy(b => b.propertyName, StringComparer.Ordinal);

        private static void Write(BinaryWriter writer, EditorCurveBinding binding)
        {
            writer.Write(binding.path ?? ""); writer.Write(binding.type?.AssemblyQualifiedName ?? "");
            writer.Write(binding.propertyName ?? ""); writer.Write(binding.isPPtrCurve); writer.Write(binding.isDiscreteCurve);
        }
    }

    internal static class ControllerWalk
    {
        internal static IEnumerable<AnimatorStateMachine> Machines(AnimatorStateMachine machine)
        {
            if (!machine) yield break;
            yield return machine;
            foreach (var child in machine.stateMachines)
                foreach (var sub in Machines(child.stateMachine)) yield return sub;
        }

        internal static IEnumerable<(AnimatorStateMachine, AnimatorState)> States(AnimatorStateMachine machine) =>
            Machines(machine).SelectMany(sm => sm.states.Where(s => s.state).Select(s => (sm, s.state)));

        // What each layer's states play, layer by layer. A synced layer plays its source's states with the motion its own table gives each (Override;
        // null where the table has none).
        internal static IEnumerable<(int Layer, AnimatorState State, Motion Motion, bool Override)> Motions(AnimatorController controller)
        {
            var layers = controller.layers;
            for (int i = 0; i < layers.Length; i++)
            {
                foreach (var (_, state) in States(layers[i].stateMachine)) yield return (i, state, state.motion, false);
                if (layers[i].syncedLayerIndex >= 0 && layers[i].syncedLayerIndex < layers.Length)
                    foreach (var (_, state) in States(layers[layers[i].syncedLayerIndex].stateMachine)) yield return (i, state, layers[i].GetOverrideMotion(state), true);
            }
        }

        // The motion, when it is a tree, and every tree below it, each once.
        internal static List<BlendTree> Trees(Motion motion)
        {
            var trees = new List<BlendTree>();
            var seen = new HashSet<Motion>();
            void Add(Motion m)
            {
                if (!(m is BlendTree tree) || !seen.Add(tree)) return;
                trees.Add(tree);
                foreach (var child in tree.children) Add(child.motion);
            }
            Add(motion);
            return trees;
        }

        internal static IEnumerable<AnimationClip> Clips(Motion motion) =>
            motion is AnimationClip clip ? new[] { clip } : Trees(motion).SelectMany(tree => tree.children.Select(c => c.motion)).OfType<AnimationClip>();
    }
}
