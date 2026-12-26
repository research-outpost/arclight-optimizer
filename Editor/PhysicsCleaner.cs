using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // Small PhysBone and contact cleanups with no effect on what anyone sees or any animator reads:
    // - A contact receiver without a parameter, that nothing references and that writes no materials, has nowhere to put what it detects: it goes.
    //   Senders stay: other avatars read them.
    // - So does one whose parameter nothing on the avatar reads, and such a PhysBone parameter is cleared: neither the name nor the name with an
    //   ending (_ProximitySpeed, _IsGrabbed...) is read by an animator, the menu or native face tracking (ParameterCleaner.Readers), is an expression
    //   parameter or stands in a component that sends none itself. VRChat still sends them over OSC, expression parameter or not, so Keep Parameters
    //   for OSC Apps keeps them. What a known app reads stays without it (OscApps).
    // - Empty entries and colliders on never-active objects leave PhysBone collider lists: VRChat skips both. A repeated entry stays: every entry
    //   pushes once, and one push seldom frees the bone completely.
    // - Is Animated is turned off when nothing but the PhysBone itself moves any transform of its chain (root included): no animation, humanoid
    //   mapping, constraint, physics body, Head Chop or other PhysBone. The pose it would blend with never changes.
    // Nothing changes when the avatar's animation cannot be read. Constraints are left alone: what Unity and VRChat constraints do with no weighted
    // source is not proven here.
    internal static class PhysicsCleaner
    {
        internal sealed class Result { public int Receivers, Unread, Parameters, Colliders, NotAnimated, MergedColliders; }

        // read: names something on the avatar reads; null keeps every contact and PhysBone that has a parameter.
        internal static Result Run(AvatarAnalysis analysis, HashSet<string> read)
        {
            var result = new Result();
            if (!analysis.Complete) return result;
            var root = analysis.Root;
            var components = root.GetComponentsInChildren<Component>(true).Where(c => c && !(c is Transform)).ToList();

            result.MergedColliders = MergeIdenticalColliders(components, analysis);
            if (result.MergedColliders > 0) components = components.Where(c => c).ToList();

            if (read != null && ParameterCleaner.Declared(root) is List<string> declared) read.UnionWith(declared); else read = null;
            // What sends values reads none, so two sending the same name do not keep each other.
            if (read != null) foreach (var component in components.Where(c => ParameterCleaner.WrittenPrefix(c) == null)) ParameterCleaner.Strings(component, read);
            bool Unread(string name)
            {
                bool Names(string n) => n != null && n.StartsWith(name, StringComparison.Ordinal) && (n.Length == name.Length || n[name.Length] == '_');
                return read != null && !OscApps.Reads(name) && !read.Any(Names);
            }

            foreach (var physBone in analysis.PhysBones.All.Where(c => !Exclusions.Excluded(c)))
                using (var serialized = new SerializedObject(physBone))
                {
                    var parameter = serialized.FindProperty("parameter");
                    if (!string.IsNullOrEmpty(parameter?.stringValue) && Unread(parameter.stringValue)) { parameter.stringValue = ""; result.Parameters++; }

                    var colliders = serialized.FindProperty("colliders");
                    // Clips name entries by number: where one does, none may go.
                    if (colliders != null && colliders.isArray && !analysis.IsAnimated(physBone, p => p.StartsWith("colliders.", StringComparison.Ordinal)))
                    {
                        for (int i = 0; i < colliders.arraySize; i++)
                        {
                            var entry = colliders.GetArrayElementAtIndex(i);
                            if (entry.propertyType != SerializedPropertyType.ObjectReference) break;
                            // A collider on a never-active object never registers, so it pushes nothing; once its entry goes, the object sweep can
                            // remove it and the hidden objects above it.
                            bool inert = entry.objectReferenceValue is Component listed && listed && !analysis.CanBeActive(listed.gameObject);
                            if (!inert && entry.objectReferenceValue) continue;
                            entry.objectReferenceValue = null; // Unity keeps the element when a set reference is cleared once.
                            colliders.DeleteArrayElementAtIndex(i--);
                            result.Colliders++;
                        }
                    }

                    var isAnimated = serialized.FindProperty("isAnimated");
                    if (isAnimated != null && isAnimated.boolValue && !analysis.IsAnimated(physBone, p => p == "isAnimated") &&
                        !analysis.PhysBones.Chain(physBone).Any(t => analysis.MovesLocallyBesides(t, physBone)) &&
                        !AncestorScaleChanges(physBone, root.transform, analysis))
                    {
                        isAnimated.boolValue = false;
                        result.NotAnimated++;
                    }
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }

            foreach (var receiver in components.Where(c => c.GetType().Name == "VRCContactReceiver" && !Exclusions.Excluded(c)))
            {
                string name; bool drivesMaterials;
                using (var serialized = new SerializedObject(receiver))
                {
                    name = serialized.FindProperty("parameter")?.stringValue;
                    // Drives its targets' materials directly.
                    var writes = serialized.FindProperty("writeToMaterials");
                    drivesMaterials = writes != null && writes.propertyType == SerializedPropertyType.Boolean && writes.boolValue;
                }
                if (drivesMaterials || name == null || analysis.ReferencesTo(receiver).Any(c => c != receiver) || analysis.IsAnimated(receiver)) continue;
                bool empty = string.IsNullOrWhiteSpace(name);
                if (!empty && !Unread(name)) continue;
                Object.DestroyImmediate(receiver);
                if (empty) result.Receivers++; else result.Unread++;
            }
            return result;
        }

        // PhysBone colliders with the same settings on the same effective root (shape, size, offset, inside/bounds flags and enabled state, compared
        // field by field) collide identically: list entries for the second name the first, and the second goes. Only colliders no animation touches,
        // nothing but PhysBones references, whose objects are active and can never be switched off (they collide only while active), no PhysBone
        // under an Exclude Objects list names (its list stays), and with Global Collision off: with it on, each also pushes PhysBones that never list
        // it.
        private static int MergeIdenticalColliders(List<Component> components, AvatarAnalysis analysis)
        {
            var physBones = analysis.PhysBones.All.ToList();
            var listedByExcluded = new HashSet<Object>(physBones.Where(Exclusions.Excluded).SelectMany(analysis.ReferencesFrom));
            var colliders = components.Where(c => c.GetType().Name == "VRCPhysBoneCollider" && !Exclusions.Excluded(c) && !analysis.IsAnimated(c) &&
                analysis.StartsActive(c.gameObject) && !analysis.ActivenessAnimated(c.gameObject) && !listedByExcluded.Contains(c) && !UnusedObjectRemover.GlobalCollision(c, analysis) &&
                analysis.ReferencesTo(c).All(r => r == c || PhysBones.Is(r))).ToList();
            var replace = new Dictionary<Object, Component>();
            foreach (var group in colliders.GroupBy(Signature).Where(g => g.Count() > 1))
                foreach (var duplicate in group.Skip(1)) replace[duplicate] = group.First();
            if (replace.Count == 0) return 0;
            foreach (var physBone in physBones.Where(p => !Exclusions.Excluded(p)))
                using (var serialized = new SerializedObject(physBone))
                {
                    var list = serialized.FindProperty("colliders");
                    for (int i = 0; list != null && list.isArray && i < list.arraySize; i++)
                    {
                        var entry = list.GetArrayElementAtIndex(i);
                        if (entry.propertyType == SerializedPropertyType.ObjectReference && entry.objectReferenceValue && replace.TryGetValue(entry.objectReferenceValue, out var kept))
                            entry.objectReferenceValue = kept;
                    }
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
            foreach (var duplicate in replace.Keys) Object.DestroyImmediate(duplicate);
            return replace.Count;
        }

        // Every serialized value, with the root resolved (an empty Root Transform means its own object).
        internal static string Signature(Component collider)
        {
            var text = new System.Text.StringBuilder();
            using (var serialized = new SerializedObject(collider))
            {
                var rootProperty = serialized.FindProperty("rootTransform");
                var effectiveRoot = rootProperty?.objectReferenceValue is Transform t && t ? t : collider.transform;
                text.Append(collider.GetType().FullName).Append('|').Append(effectiveRoot.GetInstanceID());
                var it = serialized.GetIterator();
                bool enter = true;
                while (it.Next(enter))
                {
                    enter = true;
                    string path = it.propertyPath;
                    if (path == "m_GameObject" || path == "rootTransform" || path == "m_ObjectHideFlags" || path == "m_CorrespondingSourceObject" ||
                        path == "m_PrefabInstance" || path == "m_PrefabAsset") { enter = false; continue; }
                    if (it.hasChildren) continue;
                    text.Append('|').Append(path).Append('=');
                    switch (it.propertyType)
                    {
                        case SerializedPropertyType.Float: text.Append(it.doubleValue.ToString("R", System.Globalization.CultureInfo.InvariantCulture)); break;
                        case SerializedPropertyType.Integer: case SerializedPropertyType.LayerMask: text.Append(it.longValue); break;
                        case SerializedPropertyType.Boolean: text.Append(it.boolValue); break;
                        case SerializedPropertyType.Enum: text.Append(it.enumValueIndex); break;
                        case SerializedPropertyType.String: text.Append(it.stringValue.Length).Append(':').Append(it.stringValue); break;
                        case SerializedPropertyType.ObjectReference: text.Append(it.objectReferenceInstanceIDValue); break;
                        case SerializedPropertyType.ArraySize: case SerializedPropertyType.Character: text.Append(it.intValue); break;
                        case SerializedPropertyType.Color: { var c = it.colorValue; text.Append(c.r.ToString("R")).Append(',').Append(c.g.ToString("R")).Append(',').Append(c.b.ToString("R")).Append(',').Append(c.a.ToString("R")); break; }
                        default: return Guid.NewGuid().ToString(); // A field this comparison does not read: never equal.
                    }
                }
            }
            return text.ToString();
        }

        // VRChat freezes some PhysBone values when enabled at scale 0 and the scale later grows (the bug Avatar Optimizer guards against); Is
        // Animated stays on when any ancestor's scale can change: scale animation, scale constraint, or Head Chop. Checked from the chain's root and
        // the PhysBone's own object (they differ when Root Transform points elsewhere).
        private static bool AncestorScaleChanges(Component physBone, Transform root, AvatarAnalysis analysis)
        {
            var scaled = new HashSet<Transform>(root.GetComponentsInChildren<Component>(true).Where(Constraints.Scales).SelectMany(analysis.Targets));
            foreach (var start in analysis.PhysBones.Roots(physBone).Append(physBone.transform))
                for (var t = start; t; t = t == root ? null : t.parent)
                    if (scaled.Contains(t) || analysis.ScaleChanges(t) ||
                        analysis.IsAnimated(t, p => p.IndexOf("Scale", StringComparison.OrdinalIgnoreCase) >= 0)) return true;
            return false;
        }
    }
}
