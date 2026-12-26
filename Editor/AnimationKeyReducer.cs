using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Removes keyframes that change nothing about playback, in build-owned clips only:
    // - a float key inside a flat run: it, the kept key before and the key after hold the same value with zero or stepped tangents (none weighted;
    //   stepped holds the value until the next key), so the merged segment is the same constant;
    // - an object-reference key repeating the previous kept key's object (keys hold until the next one).
    // First and last keys stay: clip length, looping and normalized time unchanged. Rotation curves skipped: Unity rebuilds quaternions from their
    // components at shared key times. A rewritten float curve is sampled densely against the original and restored on any difference. Clips that do
    // not play their curves as drawn keep every float key (see PlaysAsDrawn).
    internal static class AnimationKeyReducer
    {
        private const int SamplesPerSegment = 32;

        internal static int Reduce(IEnumerable<AnimationClip> clips)
        {
            int removed = 0;
            foreach (var clip in clips.Where(c => c && !c.legacy).Distinct())
            {
                foreach (var binding in PlaysAsDrawn(clip) ? AnimationUtility.GetCurveBindings(clip) : Array.Empty<EditorCurveBinding>())
                {
                    if (IsRotation(binding.propertyName) || binding.type == typeof(Animator) && IsAnimatorQuaternion(binding.propertyName)) continue;
                    var original = AnimationUtility.GetEditorCurve(clip, binding);
                    if (original == null || original.length < 3) continue;
                    var reduced = ReduceFloat(original.keys);
                    if (reduced.Length == original.length) continue;
                    var curve = new AnimationCurve(reduced) { preWrapMode = original.preWrapMode, postWrapMode = original.postWrapMode };
                    AnimationUtility.SetEditorCurve(clip, binding, curve);
                    if (SamePlayback(original, AnimationUtility.GetEditorCurve(clip, binding))) removed += original.length - reduced.Length;
                    else AnimationUtility.SetEditorCurve(clip, binding, original);
                }
                foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                {
                    var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                    if (keys == null || keys.Length < 3) continue;
                    var kept = new List<ObjectReferenceKeyframe> { keys[0] };
                    for (int i = 1; i < keys.Length - 1; i++)
                        if (keys[i].value != kept[kept.Count - 1].value) kept.Add(keys[i]);
                    kept.Add(keys[keys.Length - 1]);
                    if (kept.Count == keys.Length) continue;
                    AnimationUtility.SetObjectReferenceCurve(clip, binding, kept.ToArray());
                    removed += keys.Length - kept.Count;
                }
            }
            return removed;
        }

        // Without "high quality" curves Unity stores some curves as one value per frame, joined by straight lines. Which ones depends on key count,
        // so fewer keys can play differently between frames.
        internal static bool PlaysAsDrawn(AnimationClip clip)
        {
            using (var data = new SerializedObject(clip)) return data.FindProperty("m_UseHighQualityCurve").boolValue;
        }

        private static bool IsRotation(string property) => property != null &&
            (property.StartsWith("m_LocalRotation", StringComparison.Ordinal) || property.StartsWith("localEulerAngles", StringComparison.Ordinal) ||
             property.StartsWith("m_LocalEulerAngles", StringComparison.Ordinal));

        // Root, motion and IK goal rotations (RootQ.x, MotionQ.w, LeftHandQ.y, ...): Unity rebuilds the quaternion from all four components at shared
        // times, as for Transform rotations.
        private static bool IsAnimatorQuaternion(string property) => property != null && property.Length > 3 &&
            property[property.Length - 3] == 'Q' && property[property.Length - 2] == '.' && "xyzw".IndexOf(property[property.Length - 1]) >= 0;

        internal static Keyframe[] ReduceFloat(Keyframe[] keys)
        {
            var kept = new List<Keyframe> { keys[0] };
            for (int i = 1; i < keys.Length - 1; i++)
            {
                var previous = kept[kept.Count - 1];
                var key = keys[i];
                var next = keys[i + 1];
                bool flat = key.value == previous.value && key.value == next.value &&
                    CurveFacts.Flat(previous.outTangent) && CurveFacts.Flat(key.inTangent) && CurveFacts.Flat(key.outTangent) && CurveFacts.Flat(next.inTangent) &&
                    previous.weightedMode == WeightedMode.None && key.weightedMode == WeightedMode.None && next.weightedMode == WeightedMode.None;
                if (!flat) kept.Add(key);
            }
            kept.Add(keys[keys.Length - 1]);
            return kept.ToArray();
        }

        // Removes curves that drive nothing on the finished avatar (Unity skips them): the path names no object, the object has no component of their
        // type and gets none in game, or the renderer's mesh lacks the blend shape and no animation anywhere on the avatar swaps that mesh
        // (meshSwapped: any controller, other Animators, legacy clips). Animator parameter curves always stay. Paths start from root, so clips
        // another Animator also plays are left alone. Clip length is kept: a dead longest curve stays. Returns the number removed.
        internal static int RemoveDead(IEnumerable<AnimationClip> clips, Transform root, ISet<AnimationClip> elsewhere, ISet<Transform> meshSwapped)
        {
            var list = clips.Where(c => c && !c.legacy && !elsewhere.Contains(c)).Distinct().ToList();
            // One path walk per distinct path: clips repeat paths heavily, and root is fixed here.
            var paths = new PathCache();
            // What Unity can animate, asked once per (object, type). A property outside it does nothing at runtime, however alive object and type
            // are.
            var animatableByTarget = new System.Collections.Generic.Dictionary<(int, Type), HashSet<string>>();
            bool Animatable(Component component, EditorCurveBinding b)
            {
                string property = b.propertyName ?? "";
                // Virtual bindings: handled above (blend shape) or by the renderer's own property set.
                if (property.StartsWith("material.", StringComparison.Ordinal) || property.StartsWith("blendShape.", StringComparison.Ordinal) ||
                    SlotCurve.Is(property) || property == "m_Mesh") return true;
                var key = (component.gameObject.GetInstanceID(), b.type);
                if (!animatableByTarget.TryGetValue(key, out var names))
                {
                    try
                    {
                        names = new HashSet<string>(AnimationUtility.GetAnimatableBindings(component.gameObject, root.gameObject)
                            .Where(x => x.type == b.type).Select(x => x.propertyName), StringComparer.Ordinal);
                    }
                    catch (Exception) { return true; } // Cannot prove it dead: keep.
                    animatableByTarget[key] = names;
                }
                return names.Count == 0 || names.Contains(property);
            }
            bool Dead(EditorCurveBinding b)
            {
                if (b.type == typeof(Animator)) return false;
                var targets = paths.Resolve(root, b.path);
                if (targets.Count == 0) return true;
                if (b.type == typeof(GameObject) || b.type == typeof(Transform)) return false;
                if (!typeof(Component).IsAssignableFrom(b.type)) return true; // Type gone or not a component: binds nothing.
                var components = targets.Select(t => t.GetComponent(b.type)).Where(c => c).ToList();
                if (components.Count == 0) return !targets.Any(t => AvatarAnalysis.Drives(t, b.type));
                string property = b.propertyName ?? "";
                if (property.StartsWith("blendShape.", StringComparison.Ordinal) && !targets.Any(meshSwapped.Contains))
                {
                    string shape = property.Substring("blendShape.".Length);
                    return components.All(c => c is SkinnedMeshRenderer s && s.sharedMesh && s.sharedMesh.GetBlendShapeIndex(shape) < 0);
                }
                // A property the type cannot animate (a renamed serialized field) is dead data Unity skips.
                return targets.Count == 1 && !Animatable(components[0], b);
            }
            int removed = 0;
            foreach (var clip in list)
            {
                var floats = AnimationUtility.GetCurveBindings(clip).Select(b => (Binding: b, End: AnimationUtility.GetEditorCurve(clip, b)?.keys.LastOrDefault().time ?? 0, Dead: Dead(b))).ToList();
                var objects = AnimationUtility.GetObjectReferenceCurveBindings(clip).Select(b => (Binding: b, End: AnimationUtility.GetObjectReferenceCurve(clip, b)?.LastOrDefault().time ?? 0, Dead: Dead(b))).ToList();
                var all = floats.Select(f => (f.Binding, f.End, f.Dead, Float: true)).Concat(objects.Select(o => (o.Binding, o.End, o.Dead, Float: false))).ToList();
                var dead = all.Where(c => c.Dead).ToList();
                if (dead.Count == 0) continue;
                float end = all.Max(c => c.End);
                // Keeps the clip's length: if no live curve reaches its end, the longest dead one stays.
                if (!all.Any(c => !c.Dead && c.End >= end)) dead.Remove(dead.OrderByDescending(c => c.End).First());
                float length = clip.length;
                var saved = dead.Select(c => (c.Binding, c.Float, Curve: c.Float ? AnimationUtility.GetEditorCurve(clip, c.Binding) : null,
                    Keys: c.Float ? null : AnimationUtility.GetObjectReferenceCurve(clip, c.Binding))).ToList();
                foreach (var c in dead)
                    if (c.Float) AnimationUtility.SetEditorCurve(clip, c.Binding, null);
                    else AnimationUtility.SetObjectReferenceCurve(clip, c.Binding, null);
                if (clip.length != length)
                {
                    // Start times can differ too: put everything back rather than change timing.
                    foreach (var s in saved)
                        if (s.Float) AnimationUtility.SetEditorCurve(clip, s.Binding, s.Curve);
                        else AnimationUtility.SetObjectReferenceCurve(clip, s.Binding, s.Keys);
                    continue;
                }
                removed += dead.Count;
            }
            return removed;
        }

        // Removes AnimationEvents from build-owned clips when no component has the named method. Avatars cannot run user scripts, but an SDK or
        // plugin component could expose one: a match keeps that clip's events (fail closed).
        internal static int RemoveEvents(IEnumerable<AnimationClip> clips, GameObject root)
        {
            if (!root) return 0;
            var components = root.GetComponentsInChildren<Component>(true)
                .Where(c => c && !(c is Transform)).ToArray();
            bool Receives(AnimationEvent e)
            {
                if (string.IsNullOrEmpty(e.functionName)) return false;
                foreach (var component in components)
                    if (component.GetType().GetMember(e.functionName, MemberTypes.Method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Length > 0) // Overloads too.
                        return true;
                return false;
            }
            int removed = 0;
            foreach (var clip in clips.Where(c => c && !c.legacy).Distinct())
            {
                var events = AnimationUtility.GetAnimationEvents(clip);
                if (events == null || events.Length == 0 || events.Any(Receives)) continue;
                AnimationUtility.SetAnimationEvents(clip, Array.Empty<AnimationEvent>());
                removed += events.Length;
            }
            return removed;
        }

        // Exact at every key and at evenly spaced points inside every original segment.
        private static bool SamePlayback(AnimationCurve original, AnimationCurve reduced)
        {
            if (reduced == null) return false;
            var keys = original.keys;
            for (int i = 0; i < keys.Length; i++)
            {
                if (original.Evaluate(keys[i].time) != reduced.Evaluate(keys[i].time)) return false;
                if (i == keys.Length - 1) break;
                float start = keys[i].time, length = keys[i + 1].time - start;
                for (int s = 1; s < SamplesPerSegment; s++)
                {
                    float t = start + length * s / SamplesPerSegment;
                    if (original.Evaluate(t) != reduced.Evaluate(t)) return false;
                }
            }
            return true;
        }
    }
}
